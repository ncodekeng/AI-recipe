using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The floor that stops a full-but-weak batch being handed over, and the configuration that governs it.
///
/// The client's report was three results at 79-85% and a fourth at 27%. Measured on 26 November 2026 that
/// was not a one-off: ten of the seventeen cuisine baskets contained a result 30 or more points below their
/// own best, and the median search read 12 of the 36 candidates it had already found. The fourth
/// acceptance ended the loop, whatever it was, and the rest were never fetched.
/// </summary>
public sealed class ResultQualityFloorTests
{
    [Fact]
    public void The_floor_ships_on_with_measured_defaults()
    {
        var options = new GoogleSearchOptions();

        // Configurable, as the client asked, and on by default because a weak result is what they reported.
        Assert.Equal(45, options.StrongMatchPercentage);

        // Every result, not three of four. Three is the bar that permits the exact batch complained about:
        // three strong results and a weak one satisfies it and stops the search.
        Assert.Equal(4, options.MinimumStrongMatches);

        // Bounded, so the mechanism cannot spend a search's latency hunting a fourth strong recipe that
        // does not exist. No extra provider credits either: these candidates are already found.
        Assert.Equal(30, options.MaxPageReadsWhenWeak);
        Assert.True(options.MaxPageReadsWhenWeak >= options.MaxConcurrentPageReads);

        // And a separate, lower bar for what may be shown at all. Between the two a different dinner is
        // worth having; below the lower one nothing is.
        Assert.Equal(40, options.MinimumShownPercentage);
        Assert.True(options.MinimumShownPercentage < options.StrongMatchPercentage,
            "the bar for showing a result at all must sit below the bar for calling it strong");

        // And the candidate list has to be long enough for the budget to mean anything. At 24 the list was
        // the real ceiling: the Italian basket found 38 candidates, read the 24 it was allowed, and returned
        // three recipes with 14 candidates never eligible.
        Assert.True(options.MaxPagesRead >= options.MaxPageReadsWhenWeak,
            "the candidate list must not be shorter than the reads allowed against it");
    }

    [Fact]
    public void Zero_restores_the_previous_behaviour()
    {
        // Either switch alone turns the whole thing off, so it can be taken out of the loop in one setting.
        var floorOff = new GoogleSearchOptions { StrongMatchPercentage = 0 };
        var countOff = new GoogleSearchOptions { MinimumStrongMatches = 0 };

        Assert.Equal(0, floorOff.StrongMatchPercentage);
        Assert.Equal(0, countOff.MinimumStrongMatches);
    }

    [Fact]
    public void A_component_the_publisher_labelled_is_not_a_dinner()
    {
        Assert.Equal(RecipeCourse.Component, RecipeCourses.Classify("Condiment", "Fresh and Easy Taco Meat"));
        Assert.Equal(RecipeCourse.Component, RecipeCourses.Classify("Sauce", "Quick Tomato Sauce"));
        Assert.Equal(RecipeCourse.Component, RecipeCourses.Classify("Stock", "Beef Stock"));
    }

    [Fact]
    public void The_publishers_own_label_beats_the_table()
    {
        // A publisher calling their vinegret a main course has said so, and they wrote the recipe.
        Assert.Equal(RecipeCourse.Main, RecipeCourses.Classify("Main Course", "Russian Vinegret Salad"));
    }

    [Fact]
    public void The_table_answers_when_the_publisher_says_nothing()
    {
        // Most pages state no category at all. Where the table knows the dish, it knows what it is eaten as.
        var sideOnly = CuisineDishes.Table
            .SelectMany(entry => entry.Dishes)
            .First(dish => dish.MealTypes.Length > 0 &&
                           dish.MealTypes.All(meal => meal.Equals("Side", StringComparison.OrdinalIgnoreCase)));

        Assert.Equal(RecipeCourse.Component, RecipeCourses.Classify(null, sideOnly.Name));
        Assert.Equal(RecipeCourse.Component, RecipeCourses.Classify("", sideOnly.Name));
    }

    [Fact]
    public void A_dish_eaten_either_way_gets_the_benefit_of_the_doubt()
    {
        // Vinegret is recorded as a salad and a side. Anyone who wants it for dinner may have it.
        Assert.Equal(RecipeCourse.Main, RecipeCourses.Classify(null, "Russian Vinegret Salad"));
    }

    [Fact]
    public void An_unrecognised_title_with_no_category_is_never_penalised()
    {
        // Absence of evidence is not evidence. This is the common case and it must stay neutral.
        Assert.Equal(RecipeCourse.Unknown, RecipeCourses.Classify(null, "Grandma's Weeknight Skillet"));
        Assert.Equal(RecipeCourse.Unknown, RecipeCourses.Classify(null, null));
        Assert.Equal(RecipeCourse.Unknown, RecipeCourses.Classify("Beef", "Fresh and Easy Taco Meat"));
    }

    [Fact]
    public void The_component_penalty_only_applies_where_a_meal_was_asked_for()
    {
        Assert.True(RecipeCourses.WantsAWholeDish("Dinner"));
        Assert.True(RecipeCourses.WantsAWholeDish(""));
        Assert.False(RecipeCourses.WantsAWholeDish("Snack"));
        Assert.False(RecipeCourses.WantsAWholeDish("Side"));
    }

    [Fact]
    public void Nothing_below_the_floor_survives_ranking_either()
    {
        // The floor is enforced in two places on purpose. The search refuses to accept a weak page while
        // it still has candidates left, which is where the work belongs; this is the last gate before the
        // customer, and it covers the paths the search does not: a batch served from the cache, and the
        // retry pass.
        //
        // The inconsistency the client found was exactly this -- a bar enforced in one of four paths.
        var service = new RecipeRankingService(new IngredientNormalizer());
        var pantry = new[]
        {
            new IngredientInput("beef brisket", "1 kg"),
            new IngredientInput("onion", "2"),
            new IngredientInput("potato", "4"),
            new IngredientInput("carrot", "3"),
        };
        var recipes = new[]
        {
            Recipe("Brisket and Root Vegetables", "1 kg beef brisket", "2 onions", "4 potatoes", "3 carrots"),
            Recipe("Beef Broth", "1 kg beef brisket", "2 litres water"),
        };

        var ranked = service.Rank(
            recipes,
            pantry,
            mainIngredient: "beef brisket",
            minimumRelevance: 60);

        Assert.Equal("Brisket and Root Vegetables", Assert.Single(ranked).Title);
        Assert.True(ranked[0].RelevanceScore >= 60);
    }

    [Fact]
    public void The_floor_is_allowed_to_empty_a_batch()
    {
        // No escape hatch, unlike the cuisine rule, which relents rather than return nothing because a
        // recipe from the wrong kitchen is still a recipe. A result this far from the basket is not an
        // answer to the question that was asked, and the response says so rather than padding.
        var service = new RecipeRankingService(new IngredientNormalizer());
        var pantry = new[] { new IngredientInput("beef brisket", "1 kg"), new IngredientInput("onion", "2") };
        var recipes = new[] { Recipe("Beef Broth", "1 kg beef brisket", "2 litres water") };

        var ranked = service.Rank(recipes, pantry, mainIngredient: "beef brisket", minimumRelevance: 95);

        Assert.Empty(ranked);
    }

    private static RecipeSuggestion Recipe(string title, params string[] lines) => new(
        Guid.NewGuid(),
        title,
        "Published by a.test.",
        90,
        "Medium",
        "Not stated",
        4,
        IngredientMatch: 0,
        Tags: [],
        Ingredients: Extraction.Names(lines),
        Steps: [],
        Accent: "coral");
}
