using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The cooking time limit had no enforcement on the live path at all. GoogleRecipeSearchClient never read
/// MaxCookingMinutes; the only checks lived in the Azure and Edamam clients, neither of which is in use. So
/// the limit's whole effect was the planner appending "under N minutes" to the search text, and only for
/// limits of an hour or less -- "Under 2 hours" and "Under 4 hours" did nothing whatsoever.
///
/// These fix the rule itself. The limit is a constraint: a page that cannot be shown to fit is turned down,
/// including one that simply does not say how long it takes.
/// </summary>
public sealed class CookingTimeRulesTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(240)]
    public void A_recipe_exactly_on_the_limit_is_accepted(int limit)
    {
        var assessment = CookingTimeRules.Assess(limit, totalMinutes: limit, prepMinutes: null, cookMinutes: null);

        Assert.Equal(CookingTimeRules.TimeVerdict.WithinLimit, assessment.Verdict);
        Assert.True(assessment.Accepted);
        Assert.Equal(limit, assessment.TotalMinutes);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(240)]
    public void A_recipe_one_minute_over_the_limit_is_rejected(int limit)
    {
        var assessment = CookingTimeRules.Assess(limit, totalMinutes: limit + 1, prepMinutes: null, cookMinutes: null);

        Assert.Equal(CookingTimeRules.TimeVerdict.OverLimit, assessment.Verdict);
        Assert.False(assessment.Accepted);
        Assert.Contains("over", assessment.Reason);
    }

    [Fact]
    public void A_page_that_states_no_time_is_rejected_under_a_finite_limit()
    {
        var assessment = CookingTimeRules.Assess(30, totalMinutes: null, prepMinutes: null, cookMinutes: null);

        Assert.Equal(CookingTimeRules.TimeVerdict.Unknown, assessment.Verdict);
        Assert.False(assessment.Accepted);
        Assert.Null(assessment.TotalMinutes);
    }

    [Fact]
    public void A_cook_time_on_its_own_is_not_a_total()
    {
        // "Bake 40 minutes" says nothing about the two hours of proving before it, so a page offering only
        // half the arithmetic is treated as stating no duration rather than as a 40 minute recipe.
        var assessment = CookingTimeRules.Assess(60, totalMinutes: null, prepMinutes: null, cookMinutes: 40);

        Assert.Equal(CookingTimeRules.TimeVerdict.Unknown, assessment.Verdict);
        Assert.False(assessment.Accepted);
    }

    [Fact]
    public void A_prep_time_on_its_own_is_not_a_total_either()
    {
        var assessment = CookingTimeRules.Assess(60, totalMinutes: null, prepMinutes: 20, cookMinutes: null);

        Assert.Equal(CookingTimeRules.TimeVerdict.Unknown, assessment.Verdict);
        Assert.False(assessment.Accepted);
    }

    [Fact]
    public void Prep_plus_cook_stands_in_when_both_are_stated()
    {
        var assessment = CookingTimeRules.Assess(60, totalMinutes: null, prepMinutes: 15, cookMinutes: 30);

        Assert.Equal(CookingTimeRules.TimeVerdict.WithinLimit, assessment.Verdict);
        Assert.Equal(45, assessment.TotalMinutes);
    }

    [Fact]
    public void Prep_plus_cook_over_the_limit_is_rejected_even_when_cook_alone_would_fit()
    {
        // The case the old "cook time" reading got wrong: 25 minutes in the oven, 40 minutes of work.
        var assessment = CookingTimeRules.Assess(30, totalMinutes: null, prepMinutes: 40, cookMinutes: 25);

        Assert.Equal(CookingTimeRules.TimeVerdict.OverLimit, assessment.Verdict);
        Assert.Equal(65, assessment.TotalMinutes);
    }

    [Fact]
    public void The_publishers_own_total_wins_over_prep_plus_cook()
    {
        // Publishers often state a total that includes resting or marinating time the two parts omit.
        var assessment = CookingTimeRules.Assess(60, totalMinutes: 90, prepMinutes: 10, cookMinutes: 20);

        Assert.Equal(CookingTimeRules.TimeVerdict.OverLimit, assessment.Verdict);
        Assert.Equal(90, assessment.TotalMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Any_time_accepts_a_recipe_with_no_stated_duration(int limit)
    {
        var assessment = CookingTimeRules.Assess(limit, totalMinutes: null, prepMinutes: null, cookMinutes: null);

        Assert.Equal(CookingTimeRules.TimeVerdict.Unlimited, assessment.Verdict);
        Assert.True(assessment.Accepted);
    }

    [Fact]
    public void Any_time_accepts_a_very_long_recipe()
    {
        var assessment = CookingTimeRules.Assess(0, totalMinutes: 720, prepMinutes: null, cookMinutes: null);

        Assert.True(assessment.Accepted);
        Assert.Equal(720, assessment.TotalMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(2_000)]
    public void An_implausible_duration_is_treated_as_unstated(int minutes)
    {
        Assert.Null(CookingTimeRules.ResolveTotalMinutes(minutes, null, null));
    }

    [Fact]
    public void Prep_and_cook_that_together_exceed_a_day_are_treated_as_unstated()
    {
        Assert.Null(CookingTimeRules.ResolveTotalMinutes(null, 1_400, 100));
    }

    [Fact]
    public void A_built_suggestion_with_zero_minutes_counts_as_unknown_not_instant()
    {
        // Zero is this codebase's "unknown" -- it is what the app renders as "See publisher for time".
        var recipe = Sample() with { CookingMinutes = 0, PrepMinutes = null, CookMinutes = null };

        var assessment = CookingTimeRules.Assess(30, recipe);

        Assert.Equal(CookingTimeRules.TimeVerdict.Unknown, assessment.Verdict);
        Assert.False(assessment.Accepted);
    }

    [Fact]
    public void A_built_suggestion_within_the_limit_is_accepted()
    {
        var recipe = Sample() with { CookingMinutes = 25 };

        Assert.True(CookingTimeRules.Assess(30, recipe).Accepted);
    }

    [Theory]
    [InlineData(15, "under 15 minutes")]
    [InlineData(30, "under 30 minutes")]
    [InlineData(60, "under 1 hour")]
    [InlineData(120, "under 2 hours")]
    [InlineData(240, "under 4 hours")]
    [InlineData(0, "any cooking time")]
    public void The_limit_is_described_the_way_the_selector_words_it(int minutes, string expected)
    {
        Assert.Equal(expected, CookingTimeRules.Describe(minutes));
    }

    private static RecipeSuggestion Sample() => new(
        Guid.NewGuid(),
        "Test recipe",
        "For the rules, not the search.",
        30,
        "Medium",
        "Not stated",
        4,
        IngredientMatch: 0,
        Tags: [],
        Ingredients: [],
        Steps: [],
        Accent: "coral");
}
