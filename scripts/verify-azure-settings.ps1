# Checks that a deployed PLATE instance has the App Service settings it actually needs, before anyone
# tries the app and concludes the search is broken.
#
# The list below is the deployable truth, read off the options classes rather than off the old example
# file: appsettings.json ships with every key blank on purpose, so anything a running instance needs and
# cannot default is named here. Nothing in this script prints a secret -- a key is reported as set or not
# set, and never echoed.
#
# Requires `az login`. It changes nothing; it only reads.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$AppName,

    [Parameter(Mandatory)]
    [string]$ResourceGroup,

    [string]$Slot
)

$ErrorActionPreference = 'Stop'

if (-not (Get-Command az -ErrorAction SilentlyContinue)) { throw 'Azure CLI was not found.' }
& az account show --only-show-errors | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Azure CLI is not signed in. Run az login and retry.' }

$slotArgs = @()
if (-not [string]::IsNullOrWhiteSpace($Slot)) { $slotArgs = @('--slot', $Slot) }

$raw = & az webapp config appsettings list --name $AppName --resource-group $ResourceGroup @slotArgs --only-show-errors --output json
if ($LASTEXITCODE -ne 0) { throw "Could not read the settings of '$AppName'." }

$settings = @{}
foreach ($entry in ($raw | ConvertFrom-Json)) { $settings[$entry.name] = [string]$entry.value }

# name = what it must be. $null means "must be set to something", and the value is never shown.
$mustEqual = [ordered]@{
    'ASPNETCORE_ENVIRONMENT'                   = 'Production'
    'WEBSITE_RUN_FROM_PACKAGE'                 = '1'
    # The scan and the cooking guide both run on the model; left at its "Demo" default the deployed app
    # answers with demo text and nothing says why.
    'FoodAi__Provider'                         = 'AzureOpenAI'
    # appsettings.json already says GoogleSearch, but the old example settings file says AzureWebSearch,
    # and an App Service setting overrides the file -- so it is pinned here.
    'RecipeCatalog__Provider'                  = 'GoogleSearch'
    'RecipeCatalog__GoogleSearch__DiscoveryMode' = 'ImageSearch'
    'FoodAi__QueryPlanning__Mode'              = 'Deterministic'
}

$mustBeSet = @(
    'FoodAi__AzureOpenAI__Endpoint',
    'FoodAi__AzureOpenAI__ApiKey',
    'FoodAi__AzureOpenAI__Deployment',
    'RecipeCatalog__GoogleSearch__ApiKey'
)

$mustBeNumeric = @(
    'UsageControl__DailyRecipeLimit',
    'UsageControl__DailyCookingGuideLimit'
)

# Settings that must stay off: caching provider data is gated on a permission nobody has given yet, and
# the prompt admin screen is an editing surface, not something a staging instance should expose.
$mustBeFalse = @(
    'RecipeCatalog__Cache__ProviderPermissionConfirmed',
    'PromptAdmin__Enabled'
)

$problems = @()
$notes = @()

$slotLabel = ''
if (-not [string]::IsNullOrWhiteSpace($Slot)) { $slotLabel = "/$Slot" }
Write-Host ("Settings on {0}{1}: {2}" -f $AppName, $slotLabel, $settings.Count)
Write-Host ''

foreach ($name in $mustEqual.Keys) {
    $expected = $mustEqual[$name]
    if (-not $settings.ContainsKey($name)) {
        # A default in appsettings.json may already be right; say which ones are only defaults.
        $problems += "$name is not set (must be '$expected')"
    }
    elseif ($settings[$name] -ne $expected) {
        $problems += "$name is '$($settings[$name])', must be '$expected'"
    }
    else {
        Write-Host ("  OK       {0} = {1}" -f $name, $expected)
    }
}

foreach ($name in $mustBeSet) {
    if (-not $settings.ContainsKey($name) -or [string]::IsNullOrWhiteSpace($settings[$name])) {
        $problems += "$name is not set -- the feature that needs it will fail or fall back to demo output"
    }
    elseif ($settings[$name].StartsWith('<') -or $settings[$name] -match 'placeholder|changeme|your-') {
        $problems += "$name still holds a placeholder"
    }
    else {
        Write-Host ("  OK       {0} is set ({1} characters)" -f $name, $settings[$name].Length)
    }
}

foreach ($name in $mustBeNumeric) {
    if (-not $settings.ContainsKey($name)) {
        $notes += "$name is not set, so the compiled default applies"
    }
    elseif ($settings[$name] -notmatch '^\d+$') {
        $problems += "$name is '$($settings[$name])', which is not a number"
    }
    else {
        Write-Host ("  OK       {0} = {1}" -f $name, $settings[$name])
    }
}

foreach ($name in $mustBeFalse) {
    if ($settings.ContainsKey($name) -and $settings[$name] -ne 'false') {
        $problems += "$name is '$($settings[$name])' and must be false"
    }
    else {
        Write-Host ("  OK       {0} is off" -f $name)
    }
}

# A key with a VITE_ name is compiled into the browser bundle, so a secret must never carry one.
foreach ($name in $settings.Keys) {
    if ($name.StartsWith('VITE_') -and $name -match 'ApiKey|Secret|Password|Key$') {
        $problems += "$name is a browser-visible name holding something secret"
    }
}

if (-not $settings.ContainsKey('Cors__AllowedOrigins__0')) {
    $notes += 'Cors__AllowedOrigins__0 is not set: a UI served from this same host needs no CORS, but the Base44 and custom-domain front ends do.'
}

# Deployment slots, and therefore a swap-back rollback, need Standard or better.
$sku = & az appservice plan list --resource-group $ResourceGroup --query "[?contains(name, '$AppName') || true].{name:name, sku:sku.name}" --only-show-errors --output json 2>$null
if ($LASTEXITCODE -eq 0 -and $sku) {
    foreach ($plan in ($sku | ConvertFrom-Json)) {
        Write-Host ("  PLAN     {0} on SKU {1}" -f $plan.name, $plan.sku)
        if ($plan.sku -in @('F1', 'D1', 'B1', 'B2', 'B3')) {
            $notes += "plan $($plan.name) is SKU $($plan.sku), which has no deployment slots: rollback is a redeploy of the previous package, not a slot swap."
        }
    }
}

Write-Host ''
foreach ($note in $notes) { Write-Host ("  NOTE     {0}" -f $note) }

if ($problems.Count -gt 0) {
    Write-Host ''
    Write-Host 'SETTINGS NOT READY:'
    foreach ($problem in $problems) { Write-Host ("  {0}" -f $problem) }
    exit 1
}

Write-Host ''
Write-Host 'SETTINGS OK'
