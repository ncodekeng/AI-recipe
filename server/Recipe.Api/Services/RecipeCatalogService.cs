using Microsoft.Extensions.Options;
using Recipe.Api.Models;
using Recipe.Api.Options;

namespace Recipe.Api.Services;

public sealed class RecipeCatalogService(
    AzureGroundedRecipeClient azureWebSearch,
    GoogleRecipeSearchClient googleSearch,
    EdamamRecipeClient edamam,
    PublisherRecipePageClient publisherPages,
    CommercialRecipeImageClient commercialImages,
    CookingGuideWriter cookingGuides,
    RecipeSafetyValidator safetyValidator,
    RecipeRankingService ranking,
    IngredientNormalizer normalizer,
    RecipeSearchCache cache,
    IOptions<RecipeCatalogOptions> options,
    ILogger<RecipeCatalogService> logger) : IRecipeCatalogService
{
    private readonly RecipeCatalogOptions _options = options.Value;

    public async Task<RecipeGenerationResponse> FindRecipesAsync(
        GenerateRecipesRequest request,
        CancellationToken cancellationToken)
    {
        var (effectiveRequest, _) = ApplyDietaryRestrictions(request);
        var provider = _options.Provider.Trim();
        var useAzureWebSearch = provider.Equals("AzureWebSearch", StringComparison.OrdinalIgnoreCase);
        var useGoogleSearch = provider.Equals("GoogleSearch", StringComparison.OrdinalIgnoreCase);
        var useEdamam = provider.Equals("Edamam", StringComparison.OrdinalIgnoreCase);

        if (!useAzureWebSearch && !useGoogleSearch && !useEdamam)
        {
            throw new RecipeCatalogException(
                $"Unknown recipe provider '{provider}'. Use AzureWebSearch, GoogleSearch or Edamam.");
        }

        if (useAzureWebSearch && !azureWebSearch.IsConfigured)
        {
            throw new RecipeCatalogException(
                "Azure web-grounded recipe search requires an Azure OpenAI endpoint, API key, and deployment. PLATE will not invent a replacement recipe.");
        }

        if (useGoogleSearch && !googleSearch.IsConfigured)
        {
            throw new RecipeCatalogException(
                "Google recipe discovery requires a Serper API key. PLATE will not invent a replacement recipe.");
        }

        if (useEdamam && !_options.Edamam.IsConfigured)
        {
            throw new RecipeCatalogException(
                "Real recipe search requires Edamam credentials. PLATE will not invent a replacement recipe.");
        }

        if (cache.TryGet(effectiveRequest, out var cachedResponse) && cachedResponse is not null)
        {
            var cachedWithPhotos = await ApplyCommercialImagesAsync(
                cachedResponse,
                effectiveRequest.ShowPhotos,
                cancellationToken);
            // Entries stored before these constraints were enforced are still in here, and the key alone
            // cannot vouch for them.
            return EnforceMealType(
                EnforceCookingTime(cachedWithPhotos, effectiveRequest),
                effectiveRequest);
        }

        try
        {
            // Stage timings, because a 122-second search has to be attributed before it can be fixed.
            // One line per request so a benchmark run can be read straight out of the log, and cheap
            // enough to leave on: a handful of Stopwatch reads against calls measured in seconds.
            var total = System.Diagnostics.Stopwatch.StartNew();
            var stage = System.Diagnostics.Stopwatch.StartNew();

            // GoogleSearch has already read every page it returns, so it needs no enrichment pass below:
            // the publisher data is where its recipes came from in the first place, and asking for it
            // again would fetch all of those pages a second time.
            var response = useAzureWebSearch
                ? await azureWebSearch.FindRecipesAsync(effectiveRequest, cancellationToken)
                : useGoogleSearch
                    ? await googleSearch.FindRecipesAsync(effectiveRequest, cancellationToken)
                    : await edamam.FindRecipesAsync(effectiveRequest, cancellationToken);
            var discoveryMs = stage.ElapsedMilliseconds;

            stage.Restart();
            var safeResponse = safetyValidator.Validate(response, effectiveRequest);
            var safetyMs = stage.ElapsedMilliseconds;

            stage.Restart();
            var enrichedResponse = useAzureWebSearch
                ? await publisherPages.EnrichAsync(safeResponse, effectiveRequest, cancellationToken)
                : safeResponse;
            var enrichmentMs = stage.ElapsedMilliseconds;

            stage.Restart();
            var verifiedResponse = safetyValidator.Validate(enrichedResponse, effectiveRequest);
            var rankedResponse = RankAndLimit(verifiedResponse, effectiveRequest);
            var validateAndRankMs = stage.ElapsedMilliseconds;

            stage.Restart();
            // After ranking, so nothing is paid for a recipe the customer never sees, and before the cache
            // is stored, so a cached search is never served back without a method.
            //
            // Normally skipped entirely: the guides are now written one at a time when a recipe is opened,
            // because this one call was about three quarters of a search and the customer on the results
            // screen can read none of its output. See CookingGuideOptions.DeferUntilRecipeOpened. Safety
            // validation is above and unaffected -- it has already run twice over the publisher's
            // ingredient data, and a recipe that fails it is never returned at all.
            var guidedResponse = cookingGuides.WritesDuringSearch
                ? await cookingGuides.AddCookingGuidesAsync(rankedResponse, cancellationToken)
                : rankedResponse;
            cache.Store(effectiveRequest, guidedResponse);
            var guidesMs = stage.ElapsedMilliseconds;

            stage.Restart();
            var result = await ApplyCommercialImagesAsync(
                guidedResponse,
                effectiveRequest.ShowPhotos,
                cancellationToken);
            var imagesMs = stage.ElapsedMilliseconds;

            logger.LogInformation(
                "SEARCH TIMING total={TotalMs}ms discovery={DiscoveryMs}ms safety={SafetyMs}ms "
                + "enrichment={EnrichmentMs}ms validateRank={ValidateRankMs}ms guides={GuidesMs}ms images={ImagesMs}ms "
                + "recipes={RecipeCount} photos={ShowPhotos}",
                total.ElapsedMilliseconds,
                discoveryMs,
                safetyMs,
                enrichmentMs,
                validateAndRankMs,
                guidesMs,
                imagesMs,
                result.Recipes.Count,
                effectiveRequest.ShowPhotos);
            return result;
        }
        catch (RecipeSafetyException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "{Provider} recipe search failed.", provider);
            throw new RecipeCatalogException(
                "Real recipe search is temporarily unavailable. No replacement recipe was invented; please try again shortly.",
                exception);
        }
    }

    private (GenerateRecipesRequest Request, IReadOnlyList<string> IgnoredIngredients)
        ApplyDietaryRestrictions(GenerateRecipesRequest request)
    {
        var allowedIngredients = new List<IngredientInput>();
        var ignoredIngredients = new List<string>();

        foreach (var ingredient in request.Ingredients.Where(item =>
                     !string.IsNullOrWhiteSpace(item.Name)))
        {
            var conflicts = FoodSafetyRules.FindConflicts(
                [ingredient.Name],
                request.Allergens,
                request.DietaryPreference,
                request.AvoidIngredients);
            if (conflicts.Count == 0)
            {
                allowedIngredients.Add(ingredient);
            }
            else
            {
                ignoredIngredients.Add(ingredient.Name.Trim());
            }
        }

        // An empty basket is only a problem when the search was supposed to have one. Inspire Me sends
        // none on purpose, so there is nothing for the restrictions to conflict with and nothing to
        // report; the preferences drive the search instead.
        if (allowedIngredients.Count == 0 && !request.DiscoverByPreference)
        {
            throw new RecipeSafetyException(
                "Every submitted ingredient conflicts with the selected dietary restrictions. Update the restrictions or add a compatible ingredient.");
        }

        var effectiveMainIngredient = request.MainIngredient.Trim();
        if (effectiveMainIngredient.Length > 0 &&
            !allowedIngredients.Any(item => normalizer.Matches(item.Name, effectiveMainIngredient)))
        {
            effectiveMainIngredient = string.Empty;
        }

        // Only the two fields this method actually changes. Everything else copies itself.
        //
        // This was written out property by property, and two were missed: CuisinePreference and
        // RecipePreferences never made it across, so AzureGroundedRecipeClient read them as empty and a
        // chosen cuisine or preference chip changed nothing about the search. Nothing failed; the
        // selection was simply discarded on the way past.
        var effectiveRequest = request with
        {
            Ingredients = allowedIngredients,
            MainIngredient = effectiveMainIngredient,
        };

        return (
            effectiveRequest,
            ignoredIngredients
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    private RecipeGenerationResponse RankAndLimit(
        RecipeGenerationResponse response,
        GenerateRecipesRequest request)
    {
        // Before ranking, so a recipe that cannot fit the chosen time never competes for a slot and never
        // displaces one that does.
        response = EnforceCookingTime(response, request);
        response = EnforceMealType(response, request);

        var ranked = ranking
            .Rank(
                response.Recipes,
                request.Ingredients,
                request.RecentlyShownRecipeIds,
                request.OnlyUseAvailableIngredients,
                request.MainIngredient,
                request.MealType,
                request.CuisinePreference,
                Math.Clamp(request.MaxRecipes, 3, 5),
                // The same floor the Google search applies while it reads pages, applied again here so
                // it also covers a cached batch and the retry pass. Only for that provider: the number
                // was measured against its scoring and the other two have never been held to it.
                _options.Provider.Trim().Equals("GoogleSearch", StringComparison.OrdinalIgnoreCase)
                    ? _options.GoogleSearch.MinimumShownPercentage
                    : 0)
            .ToList();
        var recipes = ranked
            .Take(Math.Clamp(request.MaxRecipes, 3, 5))
            .ToList();

        // The arithmetic behind each number the customer is about to see. Four parts, each weighted, and
        // nothing else: a result that looks wrong in the app can be accounted for from this line alone
        // rather than reasoned about from the title.
        foreach (var recipe in recipes)
        {
            var parts = ranking.CalculateMatch(
                request.Ingredients,
                recipe.Ingredients,
                request.MainIngredient,
                recipe.PublisherCategory,
                request.MealType,
                request.CuisinePreference,
                recipe.Cuisine,
                recipe.Title);
            logger.LogInformation(
                "RANKED relevance={Match}% = util {Util:F2}x0.40 + avail {Avail:F2}x0.25 "
                + "+ suit {Suit:F2}x0.20 + cuisine {Cuisine:F2}x0.15 [{Standing}] "
                + "shown: have={Have}% uses={Uses}% family={Family} missing={Missing} {Title}",
                parts.MatchPercentage,
                parts.BasketUtilisation,
                parts.Availability,
                parts.DishSuitability,
                parts.CuisineFitScore,
                parts.CuisineStanding,
                parts.AvailabilityPercentage,
                parts.BasketUsePercentage,
                DishFamily.Of(recipe.Title) ?? "unknown",
                parts.MissingIngredients.Count,
                recipe.Title);
        }

        // The batch as a whole, on one line: how many different dinners it holds, and how the cuisine
        // evidence fell. These are the two figures the client asked to see reported separately, and a
        // measurement run reads them straight out of the log.
        if (recipes.Count > 0)
        {
            logger.LogInformation(
                "BATCH SHOWN recipes={Count} families={Families} cuisine={Cuisine} standings={Standings}",
                recipes.Count,
                DishFamily.DistinctFamilies(recipes.Select(recipe => recipe.Title)),
                string.IsNullOrWhiteSpace(request.CuisinePreference) ? "any" : request.CuisinePreference,
                string.Join(", ", recipes.Select(recipe =>
                    string.IsNullOrWhiteSpace(recipe.CuisineStandingLabel)
                        ? "not asked"
                        : recipe.CuisineStandingLabel)));
        }

        // Ranking drops a recipe whose main ingredient it cannot find in the ingredient list, and the
        // customer simply gets three results instead of four with nothing to explain it. Named here so a
        // short batch is attributable to a concept the normalizer does not know rather than to the search.
        if (ranked.Count < response.Recipes.Count)
        {
            logger.LogInformation(
                "RANKING DROPPED kept={Kept} of={Of} main={Main} dropped={Dropped}",
                ranked.Count,
                response.Recipes.Count,
                request.MainIngredient,
                string.Join(" | ", response.Recipes
                    .Where(recipe => ranked.All(item => item.Id != recipe.Id))
                    .Select(recipe => $"{recipe.Title} [{string.Join(", ", recipe.Ingredients.Take(8).Select(ingredient => ingredient.Name))}]")));
        }

        if (request.OnlyUseAvailableIngredients)
        {
            // What this mode promises, in the words of the promise. A recipe here needs nothing bought
            // except the store-cupboard staples -- salt, pepper, water, oil -- which are assumed to be in
            // the kitchen and are the only exception. Said plainly because the alternative is a customer
            // who starts cooking and finds out mid-recipe.
            logger.LogInformation(
                "AVAILABLE ONLY recipes={Count} of={Of} basket={Basket}",
                recipes.Count,
                response.Recipes.Count,
                request.Ingredients.Count);

            return response with
            {
                Recipes = recipes,
                Notice = AvailableOnlyNotice(response.Notice, recipes.Count, response.Recipes.Count)
            };
        }

        return response with { Recipes = recipes };
    }

    private async Task<RecipeGenerationResponse> ApplyCommercialImagesAsync(
        RecipeGenerationResponse response,
        bool showPhotos,
        CancellationToken cancellationToken)
    {
        var tasks = response.Recipes.Select(async recipe =>
        {
            if (!showPhotos)
            {
                return ClearImage(recipe);
            }

            var searchedImage = commercialImages.IsEnabled
                ? await commercialImages.FindAsync(recipe.Title, cancellationToken)
                : null;
            var publisherImage =
                publisherPages.CreateUnverifiedPublisherImageForPrototype(recipe) ??
                publisherPages.CreateUnverifiedPublisherImageForTesting(recipe);
            var image = searchedImage?.IsVerified == true
                ? searchedImage
                : publisherImage ?? searchedImage;
            return image is null
                ? ClearImage(recipe)
                : recipe with
                {
                    ImageUrl = image.ImageUrl,
                    ImageSourceUrl = image.SourceUrl,
                    ImageLicenseType = image.LicenseType,
                    ImageLicenseUrl = image.LicenseUrl,
                    ImageAttributionRequirements = image.AttributionRequirements,
                    ImageProvider = image.Provider,
                    ImageCreator = image.Creator,
                    ImageCommercialUseAllowed = image.CommercialUseAllowed,
                    ImageAttributionRequired = image.AttributionRequired,
                    ImageVerified = image.IsVerified,
                    ImageRightsStatus = image.IsVerified
                        ? RecipeImageRightsStatuses.VerifiedCommercial
                        : RecipeImageRightsStatuses.UnverifiedTestOnly
                };
        });

        return response with { Recipes = await Task.WhenAll(tasks) };
    }

    private static RecipeSuggestion ClearImage(RecipeSuggestion recipe) => recipe with
    {
        ImageUrl = null,
        ImageSourceUrl = null,
        ImageLicenseType = null,
        ImageLicenseUrl = null,
        ImageAttributionRequirements = null,
        ImageProvider = null,
        ImageCreator = null,
        ImageCommercialUseAllowed = false,
        ImageAttributionRequired = false,
        ImageVerified = false,
        ImageRightsStatus = RecipeImageRightsStatuses.Unavailable
    };

    /// <summary>
    /// The chosen cooking time, applied to a finished batch. GoogleRecipeSearchClient already turns these
    /// down while it still has candidates left, which is what lets it look for a replacement; this is the
    /// backstop that covers every other way a batch can reach the customer -- another provider, the retry
    /// pass, and above all a cache hit, including entries stored before the limit was enforced at all.
    ///
    /// A short batch is the honest answer. The limit is never widened to fill it, so the notice says what
    /// happened rather than leaving the customer to wonder why there are two results.
    /// </summary>
    /// <summary>
    /// The chosen meal type, applied to a finished batch. GoogleRecipeSearchClient turns these down while
    /// it still has candidates left, which is what lets it look for a replacement; this covers every other
    /// route to the customer -- another provider, the retry pass, and a cache hit, including entries stored
    /// before meal type was enforced at all.
    /// </summary>
    private RecipeGenerationResponse EnforceMealType(
        RecipeGenerationResponse response,
        GenerateRecipesRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MealType) || response.Recipes.Count == 0)
        {
            return response;
        }

        var kept = new List<RecipeSuggestion>();
        var dropped = new List<string>();
        foreach (var recipe in response.Recipes)
        {
            var fit = MealTypeFit.Assess(request.MealType, recipe.PublisherCategory, recipe.Title);
            if (fit.Accepted)
            {
                kept.Add(recipe);
            }
            else
            {
                dropped.Add($"{recipe.Title} [{MealTypeFit.Label(fit.Standing)}: {fit.Reason}]");
            }
        }

        if (dropped.Count == 0)
        {
            return response;
        }

        logger.LogInformation(
            "MEAL TYPE asked={Asked} kept={Kept} of={Of} dropped={Dropped}",
            request.MealType,
            kept.Count,
            response.Recipes.Count,
            string.Join(" | ", dropped));

        var asked = request.MealType.Trim().ToLowerInvariant();
        return response with
        {
            Recipes = kept,
            Notice = AppendNotice(
                response.Notice,
                kept.Count == 0
                    ? $"Nothing found could be confirmed as a {asked}. Try a different meal type, or Any."
                    : $"Only dishes that are a {asked} are shown, so there are fewer of them."),
        };
    }

    private RecipeGenerationResponse EnforceCookingTime(
        RecipeGenerationResponse response,
        GenerateRecipesRequest request)
    {
        if (request.MaxCookingMinutes <= 0 || response.Recipes.Count == 0)
        {
            return response;
        }

        var kept = new List<RecipeSuggestion>();
        var dropped = new List<string>();
        foreach (var recipe in response.Recipes)
        {
            var timing = CookingTimeRules.Assess(request.MaxCookingMinutes, recipe);
            if (timing.Accepted)
            {
                kept.Add(recipe);
            }
            else
            {
                dropped.Add($"{recipe.Title} [prep={recipe.PrepMinutes} cook={recipe.CookMinutes} "
                    + $"total={timing.TotalMinutes} {timing.Verdict}: {timing.Reason}]");
            }
        }

        if (dropped.Count == 0)
        {
            return response;
        }

        logger.LogInformation(
            "TIME LIMIT limit={Limit} kept={Kept} of={Of} dropped={Dropped}",
            request.MaxCookingMinutes,
            kept.Count,
            response.Recipes.Count,
            string.Join(" | ", dropped));

        var limit = CookingTimeRules.Describe(request.MaxCookingMinutes);
        return response with
        {
            Recipes = kept,
            Notice = AppendNotice(
                response.Notice,
                kept.Count == 0
                    ? $"No recipes could be confirmed to take {limit}. Try a longer time."
                    : $"Only recipes the publisher confirms take {limit} are shown, so there are fewer of them."),
        };
    }

    /// <summary>
    /// What the customer reads after a "cook with what I have" search.
    ///
    /// Said once. The search client already explains an empty batch in this mode -- "No recipe was found
    /// that needs nothing bought. Showing every practical match instead is one tap away." -- and this
    /// layer appended its own sentence to it, so a live search ended with the same fact twice in one
    /// notice. The second sentence is still needed when the batch arrived with recipes in it and this
    /// filter is what emptied it, because then nothing upstream has said anything at all.
    /// </summary>
    public static string AvailableOnlyNotice(string? incoming, int kept, int arrived)
    {
        if (kept > 0)
        {
            return AppendNotice(
                incoming,
                "These need nothing bought beyond store-cupboard staples (salt, pepper, oil, water).");
        }

        return arrived == 0 && !string.IsNullOrWhiteSpace(incoming)
            ? incoming!
            : AppendNotice(incoming, "No recipes found using only what you have.");
    }

    private static string AppendNotice(string? current, string message) =>
        string.IsNullOrWhiteSpace(current) ? message : $"{current} {message}";

}

public sealed class RecipeCatalogException(string message, Exception? innerException = null)
    : Exception(message, innerException);
