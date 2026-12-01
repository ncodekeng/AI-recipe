using Recipe.Api.Models;

namespace Recipe.Api.Services;

public sealed class RecipeSafetyValidator(ILogger<RecipeSafetyValidator> logger)
{
    public RecipeGenerationResponse Validate(
        RecipeGenerationResponse response,
        GenerateRecipesRequest request)
    {
        var accepted = new List<RecipeSuggestion>();
        var blockedCount = 0;

        foreach (var recipe in response.Recipes)
        {
            // Which of the five it was. "No sourced online recipe passed the selected safety checks" was
            // true of a batch dropped for an unverified source and read as a dietary conflict, which sent
            // an investigation to the wrong place.
            var structuralFault =
                string.IsNullOrWhiteSpace(recipe.Title) ? "no title"
                : recipe.Ingredients.Count == 0 ? "no ingredients extracted"
                : !recipe.SourceVerified ? "source not verified"
                : !Uri.TryCreate(recipe.SourceUrl, UriKind.Absolute, out _) ? "source url unusable"
                : !recipe.SourceUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "source not https"
                : null;
            if (structuralFault is not null)
            {
                blockedCount++;
                logger.LogInformation(
                    "SAFETY BLOCKED reason={Reason} url={Url} {Title}",
                    structuralFault,
                    recipe.SourceUrl,
                    recipe.Title);
                continue;
            }

            var conflicts = FoodSafetyRules.FindConflicts(
                recipe.Ingredients
                    .SelectMany(item => new[] { item.Name, item.OriginalText ?? string.Empty })
                    .Concat(recipe.Steps),
                request.Allergens,
                request.DietaryPreference,
                request.AvoidIngredients);

            if (conflicts.Count > 0)
            {
                blockedCount++;
                logger.LogInformation(
                    "SAFETY BLOCKED reason=restriction conflicts={Conflicts} {Title}",
                    string.Join(", ", conflicts),
                    recipe.Title);
                continue;
            }

            accepted.Add(recipe);
        }

        // An empty batch is not a safety failure, and must not be turned into one here.
        //
        // GoogleRecipeSearchClient returns an empty batch on purpose for "cook with what I have": its own
        // comment says an error there "would replace a useful screen with a red box", and the app shows the
        // empty answer beside the offer of an unfiltered search. This validator then threw on it, which
        // defeated that design and produced a 422 reading "No sourced online recipe passed the selected
        // safety checks" for a basket with no diet and no allergens set -- nothing had been checked at all.
        //
        // Nothing is relaxed by passing it through: there are no recipes to validate, and every search that
        // fails for its own reason still raises its own specific message before reaching here.
        if (response.Recipes.Count == 0)
        {
            return response;
        }

        if (accepted.Count == 0)
        {
            // Recipes did arrive and every one was blocked. That is a real safety outcome.
            throw new RecipeSafetyException(
                "No sourced online recipe passed the selected safety checks. Review the restrictions "
                + "or try different ingredients.");
        }

        const string safetyNote =
            "No known conflicts were found from the listed ingredients. Always verify product labels, substitutions, and cross-contamination warnings.";
        var notice = response.Notice;
        if (blockedCount > 0)
        {
            var validationNotice = blockedCount == 1
                ? "One recipe was hidden because it did not pass the selected restrictions."
                : $"{blockedCount} recipes were hidden because they did not pass the selected restrictions.";
            notice = string.IsNullOrWhiteSpace(notice)
                ? validationNotice
                : $"{notice} {validationNotice}";
        }

        return response with
        {
            Recipes = accepted,
            SafetyNote = safetyNote,
            Notice = notice
        };
    }
}

public sealed class RecipeSafetyException(string message) : Exception(message);
