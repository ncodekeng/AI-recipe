using Recipe.Api.Models;

namespace Recipe.Api.Services;

/// <summary>
/// The cooking time limit the customer chose, enforced in one place for every provider.
///
/// It had no enforcement at all on the live path. GoogleRecipeSearchClient never read MaxCookingMinutes --
/// the only checks lived in the Azure and Edamam clients, neither of which is in use -- so the limit's whole
/// effect was RecipeSearchPlanner appending "under N minutes" to the search text, and only for limits of an
/// hour or less. "Under 2 hours" and "Under 4 hours" did nothing whatsoever. A comment in the planner even
/// promised the limit "is enforced after extraction", which was true of no code on this path.
///
/// The limit is a constraint, not a preference: a recipe that cannot be shown to fit is turned down rather
/// than shown with a shrug. That is deliberately stricter than the batch tolerates elsewhere, and it is why
/// a search can come back short -- which the response says, rather than quietly widening the limit.
/// </summary>
public static class CookingTimeRules
{
    /// <summary>Longest total time treated as a real reading rather than a parsing accident: 24 hours.</summary>
    public const int MaximumPlausibleMinutes = 1_440;

    public enum TimeVerdict
    {
        /// <summary>No limit was chosen, so duration does not bear on the decision.</summary>
        Unlimited,

        /// <summary>A total time was established and is within the limit.</summary>
        WithinLimit,

        /// <summary>A total time was established and exceeds the limit.</summary>
        OverLimit,

        /// <summary>No total time could be established, so the limit cannot be honoured for this page.</summary>
        Unknown,
    }

    public readonly record struct TimeAssessment(TimeVerdict Verdict, int? TotalMinutes, string Reason)
    {
        public bool Accepted => Verdict is TimeVerdict.Unlimited or TimeVerdict.WithinLimit;
    }

    /// <summary>
    /// The publisher's own total where they state one; otherwise prep plus cook, but only when both are
    /// present. A cook time on its own is not a total -- "bake 40 minutes" says nothing about the two hours
    /// of proving before it -- so a page offering only one half is treated as not stating a duration.
    /// </summary>
    public static int? ResolveTotalMinutes(int? totalMinutes, int? prepMinutes, int? cookMinutes)
    {
        if (IsPlausible(totalMinutes))
        {
            return totalMinutes;
        }

        if (IsPlausible(prepMinutes) && IsPlausible(cookMinutes))
        {
            var combined = prepMinutes!.Value + cookMinutes!.Value;
            return combined <= MaximumPlausibleMinutes ? combined : null;
        }

        return null;
    }

    /// <summary>
    /// Judges one candidate against the chosen limit. <paramref name="maxCookingMinutes"/> of zero or less
    /// is "Any time".
    /// </summary>
    public static TimeAssessment Assess(int maxCookingMinutes, int? totalMinutes, int? prepMinutes, int? cookMinutes)
    {
        var resolved = ResolveTotalMinutes(totalMinutes, prepMinutes, cookMinutes);

        if (maxCookingMinutes <= 0)
        {
            return new TimeAssessment(TimeVerdict.Unlimited, resolved, "no limit chosen");
        }

        if (resolved is null)
        {
            return new TimeAssessment(
                TimeVerdict.Unknown,
                null,
                "publisher states no total time, and prep plus cook is incomplete");
        }

        // The boundary belongs to the customer: "under 30 minutes" accepts a recipe the publisher says
        // takes exactly 30.
        return resolved.Value <= maxCookingMinutes
            ? new TimeAssessment(TimeVerdict.WithinLimit, resolved, $"{resolved.Value} min within {maxCookingMinutes} min")
            : new TimeAssessment(TimeVerdict.OverLimit, resolved, $"{resolved.Value} min over {maxCookingMinutes} min");
    }

    /// <summary>
    /// The same judgement for a suggestion that has already been built, so the batch can be checked a
    /// second time wherever it is assembled from somewhere other than a fresh page read -- a cache hit,
    /// most of all. CookingMinutes of zero is this codebase's "unknown", not "instant".
    /// </summary>
    public static TimeAssessment Assess(int maxCookingMinutes, RecipeSuggestion recipe) =>
        Assess(
            maxCookingMinutes,
            recipe.CookingMinutes > 0 ? recipe.CookingMinutes : null,
            recipe.PrepMinutes,
            recipe.CookMinutes);

    /// <summary>The limit in the words the selector uses, for a message the customer can act on.</summary>
    public static string Describe(int maxCookingMinutes) => maxCookingMinutes switch
    {
        <= 0 => "any cooking time",
        < 60 => $"under {maxCookingMinutes} minutes",
        60 => "under 1 hour",
        _ when maxCookingMinutes % 60 == 0 => $"under {maxCookingMinutes / 60} hours",
        _ => $"under {maxCookingMinutes} minutes",
    };

    private static bool IsPlausible(int? minutes) => minutes is > 0 and <= MaximumPlausibleMinutes;
}
