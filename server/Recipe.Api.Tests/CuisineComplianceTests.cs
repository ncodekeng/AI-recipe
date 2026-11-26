using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Two things the client asked for after seeing the measured results: a recipe whose own publisher places
/// it in another kitchen is not a result for somebody who picked a cuisine, and the number on the card has
/// to mean what the card says it means.
///
/// The second one was reported as a 79% ingredient match on a recipe the customer had 18% of. Both figures
/// were real -- the recipe used the whole basket, and needed fourteen more things bought -- but only one of
/// them is an ingredient figure, and it was not the one displayed.
/// </summary>
public sealed class CuisineComplianceTests
{
    private readonly IngredientNormalizer _normalizer = new();

    [Fact]
    public void A_recipe_its_own_publisher_calls_another_cuisine_is_not_a_result()
    {
        var service = new RecipeRankingService(_normalizer);
        var mexican = Recipe("Beef Tacos", "Mexican", "beef", "tortilla");
        var indian = Recipe("Beef Madras", "Indian", "beef", "tortilla");

        var ranked = service.Rank(
            [indian, mexican],
            [new IngredientInput("beef", "500 g"), new IngredientInput("tortilla", "8")],
            requestedCuisine: "Mexican");

        Assert.Equal(mexican.Id, Assert.Single(ranked).Id);
    }

    [Fact]
    public void A_publisher_who_states_nothing_is_still_a_result()
    {
        // The commonest case on the web by a distance. Excluding it would empty most baskets, which is why
        // Unknown is kept apart from Mismatch rather than lumped in with it.
        var service = new RecipeRankingService(_normalizer);
        var silent = Recipe("Beef and Pepper Skillet", string.Empty, "beef", "bell pepper");

        var ranked = service.Rank(
            [silent],
            [new IngredientInput("beef", "500 g"), new IngredientInput("bell pepper", "2")],
            requestedCuisine: "Mexican");

        Assert.Equal(silent.Id, Assert.Single(ranked).Id);
        Assert.Equal("Cuisine not stated", ranked[0].CuisineStandingLabel);
    }

    [Fact]
    public void The_standing_each_result_earned_travels_with_it()
    {
        var service = new RecipeRankingService(_normalizer);
        var stated = Recipe("Beef Tacos", "Mexican", "beef", "tortilla");
        var dishOnly = Recipe("Beef Quesadillas", string.Empty, "beef", "tortilla");

        var ranked = service.Rank(
            [stated, dishOnly],
            [new IngredientInput("beef", "500 g"), new IngredientInput("tortilla", "8")],
            requestedCuisine: "Mexican");

        Assert.Equal(
            "Cuisine match",
            ranked.Single(recipe => recipe.Title == "Beef Tacos").CuisineStandingLabel);
        Assert.Equal(
            "In style",
            ranked.Single(recipe => recipe.Title == "Beef Quesadillas").CuisineStandingLabel);
    }

    [Fact]
    public void Nothing_is_excluded_when_every_candidate_is_a_mismatch()
    {
        // No recipes is a worse answer than a recipe from the wrong kitchen, and the search now looks for
        // replacements before it ever gets here.
        var service = new RecipeRankingService(_normalizer);
        var ranked = service.Rank(
            [Recipe("Beef Madras", "Indian", "beef", "tortilla")],
            [new IngredientInput("beef", "500 g"), new IngredientInput("tortilla", "8")],
            requestedCuisine: "Mexican");

        Assert.Single(ranked);
    }

    [Fact]
    public void Nothing_is_excluded_when_no_cuisine_was_chosen()
    {
        var service = new RecipeRankingService(_normalizer);
        var ranked = service.Rank(
            [
                Recipe("Beef Madras", "Indian", "beef", "tortilla"),
                Recipe("Beef Tacos", "Mexican", "beef", "tortilla"),
            ],
            [new IngredientInput("beef", "500 g"), new IngredientInput("tortilla", "8")]);

        Assert.Equal(2, ranked.Count);
        Assert.All(ranked, recipe => Assert.Empty(recipe.CuisineStandingLabel!));
    }

    [Fact]
    public void The_card_shows_what_the_customer_has_not_how_relevant_the_recipe_is()
    {
        // The client's own example: a recipe that uses the whole basket and needs a long shopping list.
        // Both facts are true, they are different numbers, and the one labelled "ingredient match" has to
        // be the ingredient one.
        var service = new RecipeRankingService(_normalizer);
        var longShoppingList = Recipe(
            "Beef Tacos",
            "Mexican",
            "beef", "tortilla", "bell pepper",
            "chorizo", "avocado", "feta cheese", "chipotle paste", "black beans", "sweetcorn",
            "spring onion", "sour cream", "cheddar", "jalapeno", "radish", "red cabbage", "coriander");

        var ranked = service.Rank(
            [longShoppingList],
            [
                new IngredientInput("beef", "500 g"),
                new IngredientInput("tortilla", "8"),
                new IngredientInput("bell pepper", "2"),
            ],
            requestedCuisine: "Mexican");

        var recipe = ranked[0];

        // The displayed figure is a share of this recipe's ingredients, by definition.
        Assert.Equal(
            (int)Math.Round(
                100d * recipe.AvailableIngredientCount / recipe.RequiredIngredientCount,
                MidpointRounding.AwayFromZero),
            recipe.IngredientMatch);

        // And it is nowhere near the relevance score, which is the point: one number cannot carry both.
        Assert.True(
            recipe.RelevanceScore - recipe.IngredientMatch > 40,
            $"relevance {recipe.RelevanceScore} and availability {recipe.IngredientMatch} should be far apart");

        // The recipe uses everything in the basket, which is why it is relevant at all.
        Assert.Equal(100, recipe.BasketUsePercentage);

        // The sentence under the recipe states both, and never the relevance score on its own.
        Assert.Contains($"You have {recipe.IngredientMatch}% of what this recipe needs", recipe.MatchReason);
        Assert.Contains("uses 100% of your ingredients", recipe.MatchReason);
        Assert.DoesNotContain($"{recipe.RelevanceScore}% match", recipe.MatchReason);
    }

    private static RecipeSuggestion Recipe(string title, string cuisine, params string[] ingredients) => new(
        Guid.NewGuid(),
        title,
        "A provider recipe.",
        30,
        "Easy",
        cuisine,
        2,
        0,
        ["Dinner"],
        ingredients.Select(name => new RecipeIngredient("as needed", name)).ToList(),
        [],
        "coral",
        SourceName: "Publisher",
        SourceUrl: "https://publisher.example.test/recipe");
}
