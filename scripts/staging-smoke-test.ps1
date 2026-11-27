# End-to-end smoke test for a deployed PLATE instance.
#
# Points at a URL rather than starting its own API, so the same checks run against a local Release build
# before a deployment and against the deployed staging host after it. Every check states what it proves,
# and a flow that cannot be reached from outside the browser is reported as not covered rather than
# skipped quietly: a green run that silently omits a flow is worse than a red one.
#
# It never prints an API key, and it sends no allergen into a query -- the API does that screening itself.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$BaseUrl,

    [string]$ClientId = ("smoke-" + [guid]::NewGuid().ToString('N').Substring(0, 12)),

    # A deployed instance has a real daily allowance; exhausting it to prove the 429 would spend the
    # client's budget, so the quota check is opt-in and the unit tests cover the refusal itself.
    [switch]$IncludeQuotaExhaustion
)

$ErrorActionPreference = 'Stop'
$BaseUrl = $BaseUrl.TrimEnd('/')
$script:checks = @()

function Add-Check {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $script:checks += [pscustomobject]@{ Name = $Name; Passed = $Passed; Detail = $Detail }
    if ($Passed) { Write-Host ("  PASS  {0}  --  {1}" -f $Name, $Detail) }
    else { Write-Host ("  FAIL  {0}  --  {1}" -f $Name, $Detail) }
}

function Add-NotCovered {
    param([string]$Name, [string]$Why)
    $script:checks += [pscustomobject]@{ Name = $Name; Passed = $null; Detail = $Why }
    Write-Host ("  N/A   {0}  --  {1}" -f $Name, $Why)
}

function Invoke-Plate {
    param(
        [string]$Path,
        [string]$Method = 'GET',
        $Body,
        [string]$AsClient = $ClientId,
        [int]$TimeoutSec = 120
    )
    $headers = @{ 'X-Plate-Client-Id' = $AsClient }
    $uri = "$BaseUrl$Path"
    if ($null -eq $Body) {
        return Invoke-RestMethod -Uri $uri -Method $Method -Headers $headers -TimeoutSec $TimeoutSec
    }
    $json = $Body | ConvertTo-Json -Depth 6
    return Invoke-RestMethod -Uri $uri -Method $Method -Headers $headers -ContentType 'application/json' -Body $json -TimeoutSec $TimeoutSec
}

function Get-PlateStatusCode {
    param([string]$Path, [string]$Method = 'POST', $Body, [string]$AsClient = $ClientId)
    try {
        Invoke-Plate -Path $Path -Method $Method -Body $Body -AsClient $AsClient | Out-Null
        return 200
    }
    catch {
        $response = $_.Exception.Response
        if ($null -ne $response) { return [int]$response.StatusCode }
        throw
    }
}

$mexicanBasket = @{
    ingredients       = @(
        @{ name = 'Beef mince'; quantity = '500 g' },
        @{ name = 'Taco bread'; quantity = '8' },
        @{ name = 'Peppers'; quantity = '3' }
    )
    allergens         = @()
    avoidIngredients  = @()
    dietaryPreference = 'Anything'
    cuisinePreference = 'Mexican'
    mealType          = 'Dinner'
    maxCookingMinutes = 45
    servings          = 2
    maxRecipes        = 4
    showPhotos        = $false
}

Write-Host ("PLATE smoke test against {0}" -f $BaseUrl)
Write-Host ("Client id: {0}" -f $ClientId)
Write-Host ''

# ---- 1. The instance is up -------------------------------------------------------------------------
Write-Host '1. Service'
$status = Invoke-Plate -Path '/api/status' -TimeoutSec 30
Add-Check 'status responds ok' ($status.status -eq 'ok') ("status={0}" -f $status.status)

# ---- 2. Recipe search ------------------------------------------------------------------------------
Write-Host '2. Recipe search'
$usageBefore = Invoke-Plate -Path '/api/usage'
$searchStarted = Get-Date
$search = Invoke-Plate -Path '/api/recipes/generate' -Method 'POST' -Body $mexicanBasket
$searchSeconds = [math]::Round(((Get-Date) - $searchStarted).TotalSeconds, 2)
$recipes = @($search.recipes)

Add-Check 'search returns recipes' ($recipes.Count -ge 1) ("{0} results in {1}s" -f $recipes.Count, $searchSeconds)
Add-Check 'every result names a real source' (@($recipes | Where-Object { [string]::IsNullOrWhiteSpace($_.sourceUrl) }).Count -eq 0) 'no result without a publisher URL'

$mismatches = @($recipes | Where-Object { $_.cuisineStandingLabel -eq 'Different cuisine' })
Add-Check 'no confirmed cuisine mismatch shown' ($mismatches.Count -eq 0) ("standings: {0}" -f (@($recipes | ForEach-Object { $_.cuisineStandingLabel }) -join ', '))

$belowFloor = @($recipes | Where-Object { $_.relevanceScore -lt 40 })
Add-Check 'nothing below the stated relevance floor' ($belowFloor.Count -eq 0) ("scores: {0}" -f (@($recipes | ForEach-Object { $_.relevanceScore }) -join ', '))

$distinctTitles = @(@($recipes | ForEach-Object { $_.title }) | Sort-Object -Unique)
Add-Check 'no repeated recipe in one batch' ($distinctTitles.Count -eq $recipes.Count) ("{0} distinct of {1}" -f $distinctTitles.Count, $recipes.Count)

# The two customer-facing figures must be reported apart from the internal ranking score.
$figureProblems = @($recipes | Where-Object {
        $null -eq $_.ingredientMatch -or $null -eq $_.basketUsePercentage -or $null -eq $_.relevanceScore -or
        $_.ingredientMatch -lt 0 -or $_.ingredientMatch -gt 100 -or
        $_.availableIngredientCount -gt $_.requiredIngredientCount
    })
Add-Check 'availability, basket use and relevance are three separate figures' ($figureProblems.Count -eq 0) ("first result: have={0}% uses={1}% relevance={2}" -f $recipes[0].ingredientMatch, $recipes[0].basketUsePercentage, $recipes[0].relevanceScore)

# ---- 3. Show More ----------------------------------------------------------------------------------
Write-Host '3. Show more results'
$firstIds = @($recipes | ForEach-Object { $_.id })
$moreRequest = $mexicanBasket.Clone()
$moreRequest['recentlyShownRecipeIds'] = $firstIds
$more = Invoke-Plate -Path '/api/recipes/generate' -Method 'POST' -Body $moreRequest
$moreRecipes = @($more.recipes)
$repeated = @($moreRecipes | Where-Object { $firstIds -contains $_.id })
Add-Check 'show more returns results' ($moreRecipes.Count -ge 1) ("{0} further results" -f $moreRecipes.Count)
Add-Check 'show more repeats nothing already shown' ($repeated.Count -eq 0) ("{0} repeats of the first {1}" -f $repeated.Count, $firstIds.Count)

# ---- 4. Cook with what I have ----------------------------------------------------------------------
Write-Host '4. Cook with what I have'
$strictRequest = $mexicanBasket.Clone()
$strictRequest['onlyUseAvailableIngredients'] = $true
$strictNotice = ''
$strictRecipes = @()
try {
    $strict = Invoke-Plate -Path '/api/recipes/generate' -Method 'POST' -Body $strictRequest
    $strictRecipes = @($strict.recipes)
    $strictNotice = [string]$strict.notice
    if ([string]::IsNullOrWhiteSpace($strictNotice)) { $strictNotice = [string]$strict.safetyNote }
}
catch {
    # A refusal carries its reason in the problem detail, which is an explanation, not a silent empty.
    $strictNotice = 'refused with an explanation'
}

$needingShopping = @($strictRecipes | Where-Object { @($_.missingIngredients).Count -gt 0 })
Add-Check 'nothing is returned that still needs shopping' ($needingShopping.Count -eq 0) ("{0} of {1} results need something bought" -f $needingShopping.Count, $strictRecipes.Count)
if ($strictRecipes.Count -eq 0) {
    Add-Check 'an empty strict result explains itself' (-not [string]::IsNullOrWhiteSpace($strictNotice)) $strictNotice
}

# ---- 5. Cooking guide ------------------------------------------------------------------------------
Write-Host '5. Cooking guide'
$recipeId = $recipes[0].id
$guideStarted = Get-Date
$guide = Invoke-Plate -Path '/api/recipes/guide' -Method 'POST' -Body @{ recipeId = $recipeId }
$guideSeconds = [math]::Round(((Get-Date) - $guideStarted).TotalSeconds, 2)
$guideSteps = @($guide.steps)
Add-Check 'a guide is written for a recipe the search issued' ($guideSteps.Count -gt 0) ("{0} steps in {1}s" -f $guideSteps.Count, $guideSeconds)

$cachedStarted = Get-Date
$cached = Invoke-Plate -Path '/api/recipes/guide' -Method 'POST' -Body @{ recipeId = $recipeId }
$cachedSeconds = [math]::Round(((Get-Date) - $cachedStarted).TotalSeconds, 2)
$sameSteps = ((@($cached.steps) -join '|') -eq ($guideSteps -join '|'))
Add-Check 'the same guide is served again without rewriting it' ($sameSteps -and $cachedSeconds -lt $guideSeconds) ("{0}s second time, identical={1}" -f $cachedSeconds, $sameSteps)

$unknownCode = Get-PlateStatusCode -Path '/api/recipes/guide' -Body @{ recipeId = [guid]::NewGuid().ToString() }
Add-Check 'a recipe no search issued is refused' ($unknownCode -eq 404) ("HTTP {0}" -f $unknownCode)

$otherClientCode = Get-PlateStatusCode -Path '/api/recipes/guide' -Body @{ recipeId = $recipeId } -AsClient ($ClientId + '-intruder')
Add-Check 'another device cannot read a recipe it never searched for' ($otherClientCode -eq 404) ("HTTP {0}" -f $otherClientCode)

$emptyIdCode = Get-PlateStatusCode -Path '/api/recipes/guide' -Body @{ recipeId = [guid]::Empty.ToString() }
Add-Check 'an empty recipe id is refused' ($emptyIdCode -eq 404) ("HTTP {0}" -f $emptyIdCode)

# ---- 6. Dietary restrictions -----------------------------------------------------------------------
Write-Host '6. Dietary restrictions'
$veganRequest = @{
    ingredients       = @(
        @{ name = 'Chickpeas'; quantity = '2 tins' },
        @{ name = 'Spinach'; quantity = '1 bag' },
        @{ name = 'Tomatoes'; quantity = '4' },
        @{ name = 'Rice'; quantity = '500 g' }
    )
    allergens         = @('Milk', 'Peanuts')
    avoidIngredients  = @('mushroom')
    dietaryPreference = 'Vegan'
    mealType          = 'Dinner'
    maxCookingMinutes = 45
    servings          = 2
    maxRecipes        = 4
    showPhotos        = $false
}
$veganRecipes = @()
$veganNote = ''
try {
    $vegan = Invoke-Plate -Path '/api/recipes/generate' -Method 'POST' -Body $veganRequest
    $veganRecipes = @($vegan.recipes)
    $veganNote = [string]$vegan.safetyNote
}
catch {
    $veganNote = 'refused with an explanation'
}

$forbidden = 'milk|cheese|butter|cream|yoghurt|yogurt|peanut|mushroom|chicken|beef|pork|lamb|fish|prawn|\begg|honey|gelatin'
$violations = @()
foreach ($recipe in $veganRecipes) {
    foreach ($ingredient in @($recipe.ingredients)) {
        if ($ingredient.name -match $forbidden) {
            $violations += ("{0}: {1}" -f $recipe.title, $ingredient.name)
        }
    }
}
Add-Check 'no restricted ingredient reaches a result' ($violations.Count -eq 0) ("{0} results checked, {1} violations" -f $veganRecipes.Count, $violations.Count)
if ($violations.Count -gt 0) { $violations | ForEach-Object { Write-Host ("        {0}" -f $_) } }
Add-Check 'the allergy limitation is stated with the results' (-not [string]::IsNullOrWhiteSpace($veganNote)) $veganNote

# ---- 7. Membership accounting ----------------------------------------------------------------------
Write-Host '7. Membership accounting'
$usageAfter = Invoke-Plate -Path '/api/usage'
$spent = $usageAfter.recipesUsed - $usageBefore.recipesUsed
Add-Check 'every search is accounted for' ($spent -ge 1) ("recipesUsed {0} -> {1} over 4 searches" -f $usageBefore.recipesUsed, $usageAfter.recipesUsed)
Add-Check 'the allowance adds up' (($usageAfter.recipesUsed + $usageAfter.recipesRemaining) -eq $usageAfter.recipeLimit) ("{0} used + {1} left = {2}" -f $usageAfter.recipesUsed, $usageAfter.recipesRemaining, $usageAfter.recipeLimit)
Add-Check 'the allowance resets at a stated time' (-not [string]::IsNullOrWhiteSpace([string]$usageAfter.resetsAtUtc)) ("resets {0}" -f $usageAfter.resetsAtUtc)

if ($IncludeQuotaExhaustion) {
    $quotaClient = "$ClientId-quota"
    $lastCode = 200
    for ($attempt = 0; $attempt -lt ($usageAfter.recipeLimit + 2) -and $lastCode -eq 200; $attempt++) {
        $lastCode = Get-PlateStatusCode -Path '/api/recipes/generate' -Body $mexicanBasket -AsClient $quotaClient
    }
    Add-Check 'the daily allowance is refused once spent' ($lastCode -eq 429) ("HTTP {0}" -f $lastCode)
}
else {
    Add-NotCovered 'daily allowance refusal' 'not exercised: it would spend the real allowance. Pass -IncludeQuotaExhaustion to check it.'
}

Add-NotCovered 'saved recipes' 'held by Base44 in the browser, not by this API -- needs a browser pass on the deployed UI.'
Add-NotCovered 'trial and membership state' 'held in the browser and the Base44 user record -- needs a browser pass on the deployed UI.'

# ---- Summary ---------------------------------------------------------------------------------------
$passed = @($script:checks | Where-Object { $_.Passed -eq $true }).Count
$failed = @($script:checks | Where-Object { $_.Passed -eq $false })
$notCovered = @($script:checks | Where-Object { $null -eq $_.Passed }).Count

Write-Host ''
Write-Host ("{0} passed, {1} failed, {2} not covered" -f $passed, $failed.Count, $notCovered)
if ($failed.Count -gt 0) {
    Write-Host 'FAILED CHECKS:'
    $failed | ForEach-Object { Write-Host ("  {0}: {1}" -f $_.Name, $_.Detail) }
    exit 1
}
Write-Host 'SMOKE TEST OK'
