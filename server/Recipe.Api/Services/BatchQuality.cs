using Recipe.Api.Models;
using Recipe.Api.Options;

namespace Recipe.Api.Services;

/// <summary>
/// Whether a batch of results is weak enough to be worth searching again for.
///
/// The Hybrid planner tried to spot a hard basket before searching and could not: its triggers fired on 2
/// of 17 baskets on 25 November 2026, and neither was Eastern European or Swedish, the two the model
/// actually improved. Those baskets look entirely ordinary from the request. What predicted the model's
/// advantage was the quality of what came back, so this judges that instead.
///
/// Only what is knowable here. Basket utilisation is computed later, by RecipeRankingService against the
/// pantry, so it cannot be read at this point -- which is a real limit on how well a weak batch can be
/// spotted from inside the provider. What is available is how many recipes verified, and whether the
/// publishers' own stated cuisines match the one the customer asked for.
/// </summary>
public static class BatchQuality
{
    /// <param name="Weak">Whether to try again with a different plan.</param>
    /// <param name="Reason">Why, for the logs. Empty when the batch stands.</param>
    public sealed record Verdict(bool Weak, string Reason);

    private static readonly Verdict Fine = new(false, "");

    /// <param name="relevanceScores">
    /// What the batch scored, where the caller has already worked it out. Relevance is computed against
    /// the pantry, which this cannot see, so a caller that has not computed it passes nothing and the
    /// relevance test is simply not applied rather than guessed at.
    /// </param>
    public static Verdict Assess(
        IReadOnlyList<RecipeSuggestion> accepted,
        GenerateRecipesRequest request,
        int target,
        QueryPlanningOptions planning,
        IReadOnlyList<int>? relevanceScores = null)
    {
        if (target <= 0)
        {
            return Fine;
        }

        // Fewer recipes than asked for. The commonest kind of weak batch and the least ambiguous.
        var wanted = Math.Max(1, (int)Math.Ceiling(target * Math.Clamp(planning.FallbackVerifiedFraction, 0.1, 1.0)));
        if (accepted.Count < wanted)
        {
            return new Verdict(true, $"only {accepted.Count} of {target} verified");
        }

        // The same dinner twice. A full batch can still be a poor one, and this is the failure a customer
        // sees first -- two gratins reads as a broken search however well each one scored.
        var families = DishFamily.DistinctFamilies(accepted.Select(recipe => recipe.Title));
        var wantedFamilies = Math.Max(1, (int)Math.Ceiling(target * Math.Clamp(planning.FallbackFamilyFraction, 0.1, 1.0)));
        if (accepted.Count >= wanted && families < Math.Min(wantedFamilies, accepted.Count))
        {
            return new Verdict(true, $"{families} different dinners in {accepted.Count} results");
        }

        // A dish the customer asked for by name, absent from what came back. Only when they named one the
        // dish table recognises -- otherwise there is nothing to test against.
        var asked = CuisineDishes.DishNameFrom(request.CustomInstructions);
        if (!string.IsNullOrWhiteSpace(asked))
        {
            var askedFamily = CuisineDishes.FamilyOf(asked) ?? asked;
            var found = accepted.Any(recipe =>
                string.Equals(CuisineDishes.FamilyOf(CuisineDishes.DishNameFrom(recipe.Title)) ?? string.Empty,
                    askedFamily, StringComparison.OrdinalIgnoreCase));
            if (!found)
            {
                return new Verdict(true, $"nothing matched the {asked} that was asked for");
            }
        }

        // Nothing in the batch is a strong answer, however many there are.
        if (relevanceScores is { Count: > 0 } && planning.FallbackMinimumTopRelevance > 0 &&
            relevanceScores.Max() < planning.FallbackMinimumTopRelevance)
        {
            return new Verdict(true, $"best result scored {relevanceScores.Max()}");
        }

        // Results that are not the cuisine asked for. Judged only on what publishers actually stated: a
        // page that gave no cuisine is not evidence either way, and counting silence against a batch would
        // condemn every publisher who leaves the field empty.
        var cuisine = request.CuisinePreference?.Trim();
        if (string.IsNullOrEmpty(cuisine) ||
            cuisine.Equals("Surprise Me", StringComparison.OrdinalIgnoreCase))
        {
            return Fine;
        }

        var stated = accepted
            .Where(recipe => !string.IsNullOrWhiteSpace(recipe.Cuisine) &&
                             !recipe.Cuisine.Equals("Not stated", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (stated.Count == 0)
        {
            return Fine;
        }

        var matching = stated.Count(recipe =>
            recipe.Cuisine!.Contains(cuisine, StringComparison.OrdinalIgnoreCase) ||
            cuisine.Contains(recipe.Cuisine!, StringComparison.OrdinalIgnoreCase));
        var fraction = (double)matching / stated.Count;
        return fraction < Math.Clamp(planning.FallbackCuisineFraction, 0d, 1d)
            ? new Verdict(true, $"{matching} of {stated.Count} stated {cuisine}")
            : Fine;
    }
}
