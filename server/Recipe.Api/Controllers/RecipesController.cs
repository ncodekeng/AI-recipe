using Microsoft.AspNetCore.Mvc;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Controllers;

[ApiController]
[Route("api/recipes")]
public sealed class RecipesController(
    IRecipeCatalogService recipeCatalog,
    CommercialRecipeImageClient commercialImages,
    PublisherRecipePageClient publisherPages,
    CookingGuideWriter cookingGuides,
    CookingGuideStore guideStore,
    IngredientNormalizer ingredientNormalizer,
    AdminSessionService adminSessions,
    AiUsageGuard usageGuard) : ControllerBase
{
    [HttpPost("generate")]
    public async Task<ActionResult<RecipeGenerationResponse>> Generate(
        [FromBody] GenerateRecipesRequest request,
        CancellationToken cancellationToken)
    {
        // Inspire Me deliberately sends no ingredients -- its screen says "No scanning needed" -- and the
        // preferences drive the search instead. Everywhere else an empty basket means a scan that found
        // nothing, which is worth saying plainly. The model cannot express this because it needs both
        // fields at once, which is why Ingredients no longer carries [MinLength(1)].
        var hasIngredients = request.Ingredients.Any(item => !string.IsNullOrWhiteSpace(item.Name));
        if (!hasIngredients && !request.DiscoverByPreference)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Add at least one ingredient.",
                Detail = "Review the detected food or enter an ingredient manually."
            });
        }

        if (request.Ingredients.Count > GenerateRecipesRequest.MaxIngredientCount ||
            request.Ingredients.Any(item => item.Name.Length > 100 || item.Quantity.Length > 80) ||
            request.Allergens.Count > 20 ||
            request.AvoidIngredients.Count > 20 ||
            request.RecipePreferences.Count > 10 ||
            request.RecentlyShownRecipeIds.Count > 30 ||
            request.AvoidIngredients.Any(item => item.Length > 100) ||
            request.RecipePreferences.Any(item => item.Length > 60))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "The recipe request is too large.",
                Detail = $"Use up to {GenerateRecipesRequest.MaxIngredientCount} ingredients and 20 dietary restrictions."
            });
        }
        if (!string.IsNullOrWhiteSpace(request.MainIngredient) &&
            !request.Ingredients.Any(item =>
                ingredientNormalizer.Matches(item.Name, request.MainIngredient)))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Choose a main ingredient from Kitchen Memory.",
                Detail = "The selected main ingredient must match one of the submitted ingredients."
            });
        }

        var clientKey = ClientIdentity.Resolve(HttpContext);
        var admission = usageGuard.TryAcquire(
            clientKey,
            AiOperation.RecipeGeneration,
            adminSessions.IsAuthenticated(HttpContext));
        if (!admission.Allowed)
        {
            return StatusCode(admission.Rejection!.StatusCode, new ProblemDetails
            {
                Status = admission.Rejection.StatusCode,
                Title = admission.Rejection.Title,
                Detail = admission.Rejection.Detail
            });
        }

        using var usageLease = admission.Lease!;
        Response.Headers["X-Plate-Recipes-Remaining"] = admission.Status.RecipesRemaining.ToString();
        try
        {
            var response = await recipeCatalog.FindRecipesAsync(request, cancellationToken);

            // What this client may now ask for a cooking guide about, and the restrictions those guides
            // will be screened against. Recorded here rather than in the catalog service because this is
            // where the client is known, and it covers a result served from the cache as well as a fresh
            // one. See CookingGuideStore.
            guideStore.Issue(clientKey, request, response.Recipes);
            return Ok(response);
        }
        catch (RecipeSafetyException exception)
        {
            return UnprocessableEntity(new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "No suitable recipes were found.",
                Detail = exception.Message
            });
        }
        catch (RecipeCatalogException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Recipe search is unavailable.",
                Detail = exception.Message
            });
        }
    }

    /// <summary>
    /// PLATE's own cooking guide for one recipe, written when the customer opens it.
    ///
    /// A search used to write four guides in one model call, which measured about nine seconds of a
    /// 12.8-second search on 26 November 2026 -- and the customer looking at the results screen can read
    /// none of them. They open one. So the guide is written here instead, for the one dish they asked
    /// about, and the three they did not open are never written at all.
    ///
    /// The allergen and dietary screening is not skipped by moving the guide: it runs here over the
    /// ingredient lines before anything is written, and again over the steps that come back, which the
    /// batch path never did -- there the guide was added after the last validation pass.
    ///
    /// The recipe is named by id and nothing else. The id has to be one this client's own search returned,
    /// and every fact the guide is written from -- the title, the ingredients, the servings, and the
    /// restrictions it is screened against -- comes from what that search recorded. As first written this
    /// endpoint took the title and the ingredients from the request body, which made it a model anybody
    /// could post any dish to, and let a caller drop the restrictions the guide is checked against. See
    /// CookingGuideStore.
    /// </summary>
    [HttpPost("guide")]
    public async Task<ActionResult<CookingGuideResponse>> Guide(
        [FromBody] CookingGuideRequest request,
        CancellationToken cancellationToken)
    {
        var clientKey = ClientIdentity.Resolve(HttpContext);
        var subject = guideStore.Find(clientKey, request.RecipeId);
        if (subject is null)
        {
            // Never issued, expired, or somebody else's. One answer for all three: for this caller there
            // is no such recipe, and saying which of the three it is would say whose it is.
            return NotFound(new ProblemDetails
            {
                Status = StatusCodes.Status404NotFound,
                Title = "That recipe is not available for a cooking guide.",
                Detail = "Search again and open the recipe from the new results."
            });
        }

        // The customer's own restrictions, as the search ran under them, against the ingredient lines,
        // before a word is written. A recipe that reaches this point has already passed the same screening
        // twice during the search; this is here so that a guide can never be written for something the
        // screening would reject.
        var conflicts = FoodSafetyRules.FindConflicts(
            subject.Ingredients.SelectMany(item =>
                new[] { item.Name ?? string.Empty, item.OriginalText ?? string.Empty }),
            subject.Allergens,
            subject.DietaryPreference,
            subject.AvoidIngredients);
        if (conflicts.Count > 0)
        {
            return UnprocessableEntity(new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "No cooking guide was written for this recipe.",
                Detail = "Its ingredients conflict with the restrictions you selected."
            });
        }

        if (!cookingGuides.IsConfigured)
        {
            // Honest rather than invented: the recipe's own facts are real and the app shows the
            // publisher's link beside them.
            return Ok(new CookingGuideResponse(
                subject.RecipeId,
                [],
                RecipeDirectionsKinds.Unavailable,
                "No cooking guide is available. Follow the publisher's own method on their page."));
        }

        // Already written, for this recipe and these restrictions. Served without a model call, without
        // the usage allowance, and without the one-request lock -- there is nothing to pay for.
        if (guideStore.TryGetGuide(subject, out var cachedSteps))
        {
            return Ok(Written(subject.RecipeId, cachedSteps));
        }

        // Takes the one-request-at-a-time lock, charges the global budget and counts against the client's
        // own daily guide allowance, which is deliberately separate from the recipe allowance: the search
        // that found this recipe was already counted. See AiOperation.CookingGuide.
        var admission = usageGuard.TryAcquire(
            clientKey,
            AiOperation.CookingGuide,
            adminSessions.IsAuthenticated(HttpContext));
        if (!admission.Allowed)
        {
            return StatusCode(admission.Rejection!.StatusCode, new ProblemDetails
            {
                Status = admission.Rejection.StatusCode,
                Title = admission.Rejection.Title,
                Detail = admission.Rejection.Detail
            });
        }

        using var guideLease = admission.Lease!;
        var recipe = new RecipeSuggestion(
            subject.RecipeId,
            subject.Title,
            string.Empty,
            subject.CookingMinutes,
            "Medium",
            subject.Cuisine,
            subject.Servings,
            IngredientMatch: 0,
            Tags: [],
            Ingredients: subject.Ingredients,
            Steps: [],
            Accent: string.Empty);

        // One model call per guide however many requests arrive for it: the second waits and is served
        // the first one's answer.
        //
        // The screening of what came back happens inside this, before the guide can be stored. The guide
        // is new text about an already-validated dish, and the batch path never checked it at all because
        // the guide was added after the last validation pass. Doing it here rather than on the way out is
        // what keeps a guide that mentions something the customer avoids from being cached and then
        // served to the next request without a check.
        var suppressed = false;
        var steps = await guideStore.WriteOnceAsync(
            subject,
            async token =>
            {
                var written = await cookingGuides.WriteGuideAsync(recipe, token);
                if (written.Count > 0 &&
                    FoodSafetyRules.FindConflicts(
                        written,
                        subject.Allergens,
                        subject.DietaryPreference,
                        subject.AvoidIngredients).Count > 0)
                {
                    suppressed = true;
                    return [];
                }

                return written;
            },
            cancellationToken);

        if (suppressed)
        {
            return Ok(new CookingGuideResponse(
                subject.RecipeId,
                [],
                RecipeDirectionsKinds.Unavailable,
                "No cooking guide is shown for this recipe: the one written mentioned something you asked to avoid."));
        }

        return Ok(Written(subject.RecipeId, steps));
    }

    private static CookingGuideResponse Written(Guid recipeId, IReadOnlyList<string> steps) =>
        new(
            recipeId,
            steps,
            steps.Count > 0 ? RecipeDirectionsKinds.AiGenerated : RecipeDirectionsKinds.Unavailable,
            steps.Count > 0
                ? "This cooking guide is PLATE's own writing, not the publisher's method. Check the source page before cooking."
                : "No cooking guide is available. Follow the publisher's own method on their page.");

    [HttpPost("photos")]
    public async Task<ActionResult<IReadOnlyList<RecipePhotoLookupResult>>> FindPhotos(
        [FromBody] RecipePhotoLookupRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Recipes.Count == 0 ||
            request.Recipes.Count > 6 ||
            request.Recipes.Any(item => item.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 160 ||
                (!string.IsNullOrWhiteSpace(item.SourceUrl) &&
                 (item.SourceUrl.Length > 2_048 ||
                  !Uri.TryCreate(item.SourceUrl, UriKind.Absolute, out var sourceUri) ||
                  !SafePublisherHttpMessageHandler.IsSafeHttpsUri(sourceUri)))))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "The recipe photo request is invalid.",
                Detail = "Send one to six recipe IDs with titles no longer than 160 characters."
            });
        }

        var results = await Task.WhenAll(request.Recipes.Select(async recipe =>
        {
            var searchedImage = commercialImages.IsEnabled
                ? await commercialImages.FindAsync(recipe.Title, cancellationToken)
                : null;
            var publisherImage = recipe.PublisherPageVerified
                ? await publisherPages.FindUnverifiedPublisherImageForPrototypeAsync(
                      recipe.SourceUrl,
                      recipe.Title,
                      cancellationToken) ??
                  await publisherPages.FindUnverifiedPublisherImageForTestingAsync(
                      recipe.SourceUrl,
                      recipe.Title,
                      cancellationToken)
                : null;
            var image = searchedImage?.IsVerified == true
                ? searchedImage
                : publisherImage ?? searchedImage;
            return image is null
                ? new RecipePhotoLookupResult(
                    recipe.Id,
                    null,
                    null,
                    null,
                    null,
                    null,
                    RecipeImageRightsStatuses.Unavailable,
                    ImageVerified: false)
                : new RecipePhotoLookupResult(
                    recipe.Id,
                    image.ImageUrl,
                    image.SourceUrl,
                    image.LicenseType,
                    image.LicenseUrl,
                    image.AttributionRequirements,
                    image.IsVerified
                        ? RecipeImageRightsStatuses.VerifiedCommercial
                        : RecipeImageRightsStatuses.UnverifiedTestOnly,
                    image.Provider,
                    image.Creator,
                    image.CommercialUseAllowed,
                    image.AttributionRequired,
                    image.IsVerified);
        }));

        return Ok(results);
    }
}
