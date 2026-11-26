using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// "Cook with what I have", on its own.
///
/// This mode is a promise rather than a sort order: every result needs nothing bought. It is worth testing
/// by itself because the way it fails is silent -- a customer starts cooking and finds out halfway through
/// -- and because the thing that broke it is not in this mode's own code at all. An ingredient line PLATE
/// cannot read is dropped before the available-or-missing split, so it counted as neither, and a recipe
/// with one unreadable line looked complete.
///
/// Store-cupboard staples -- salt, pepper, water, oil -- are the one exception, assumed present, and the
/// notice beside the results says so.
/// </summary>
public sealed class CookWithWhatIHaveTests
{
    private static readonly IngredientInput[] Kitchen =
    [
        new("beef brisket", "1 kg"),
        new("onion", "2"),
        new("potato", "4"),
    ];

    [Fact]
    public void A_recipe_needing_nothing_bought_is_returned()
    {
        var results = Rank(
            [
                Recipe("Brisket and Potatoes", "1 kg beef brisket", "2 onions", "4 potatoes", "1 tsp salt"),
            ]);

        Assert.Equal("Brisket and Potatoes", Assert.Single(results).Title);
    }

    [Fact]
    public void A_recipe_missing_an_ingredient_is_not_returned()
    {
        var results = Rank(
            [
                Recipe("Brisket and Potatoes", "1 kg beef brisket", "2 onions", "4 potatoes"),
                Recipe("Brisket with Carrots", "1 kg beef brisket", "3 carrots"),
            ]);

        Assert.Equal("Brisket and Potatoes", Assert.Single(results).Title);
    }

    [Fact]
    public void A_recipe_with_a_line_nobody_could_read_is_not_returned_either()
    {
        // The silent failure. "2 large, finely chopped" names no food, so it leaves no concept to compare
        // against the kitchen -- it was counted as neither available nor missing, and the recipe was
        // handed over as complete. What is in that line might be anything.
        //
        // Both recipes here are otherwise fully covered by the kitchen. Only the legible one may be shown.
        var results = Rank(
            [
                Recipe("Brisket and Potatoes", "1 kg beef brisket", "2 onions", "4 potatoes"),
                Recipe("Mystery Brisket", "1 kg beef brisket", "2 onions", "2 large, finely chopped"),
            ]);

        Assert.Equal("Brisket and Potatoes", Assert.Single(results).Title);
    }

    [Fact]
    public void A_staple_the_kitchen_was_never_asked_about_does_not_disqualify_a_recipe()
    {
        // Salt, pepper, oil and water are assumed in. Requiring them to be scanned would empty this mode
        // on almost every recipe, and nobody scans the salt.
        var results = Rank(
            [
                Recipe(
                    "Brisket and Potatoes",
                    "1 kg beef brisket",
                    "4 potatoes",
                    "2 tbsp olive oil",
                    "1 tsp salt",
                    "black pepper to taste",
                    "250 ml water"),
            ]);

        Assert.Single(results);
    }

    [Fact]
    public void Nothing_qualifying_returns_nothing_rather_than_the_closest_thing()
    {
        var results = Rank([Recipe("Brisket with Carrots", "1 kg beef brisket", "3 carrots")]);

        Assert.Empty(results);
    }

    private static IReadOnlyList<RecipeSuggestion> Rank(RecipeSuggestion[] recipes) =>
        new RecipeRankingService(new IngredientNormalizer())
            .Rank(
                recipes,
                Kitchen,
                recentlyShownRecipeIds: null,
                onlyUseAvailableIngredients: true,
                mainIngredient: "beef brisket");

    private static RecipeSuggestion Recipe(string title, params string[] lines) => new(
        Guid.NewGuid(),
        title,
        "Published by a.test.",
        60,
        "Medium",
        "Not stated",
        4,
        IngredientMatch: 0,
        Tags: [],
        // Through the same extraction the live path uses, so an unreadable line is unreadable here too.
        Ingredients: Extraction.Names(lines),
        Steps: [],
        Accent: "coral");
}
