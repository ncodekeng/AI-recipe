using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// "Cook with what I have" for eggs, butter and salt came back as a 422 reading "No sourced online recipe
/// passed the selected safety checks" -- for a basket with no dietary preference and no allergens, where no
/// safety check had run at all.
///
/// Confirmed on a build whose identity was verified first, because an earlier conclusion about this came
/// from a stale binary. GoogleRecipeSearchClient returns an empty batch on purpose in available-only mode
/// (its own comment: an error there "would replace a useful screen with a red box"), and this validator
/// threw on it, converting a deliberate graceful answer into an error and misnaming the cause.
///
/// The distinction these pin: nothing arrived (not a safety outcome) against everything that arrived was
/// blocked (a safety outcome, and still an error).
/// </summary>
public sealed class AvailableOnlyEmptyBatchTests
{
    private static RecipeSafetyValidator Validator() => new(NullLogger<RecipeSafetyValidator>.Instance);

    [Fact]
    public void An_empty_batch_passes_through_rather_than_raising_a_safety_error()
    {
        var notice = "No recipes found using only what you have.";
        var response = new RecipeGenerationResponse([], "Google Search", "Safety", notice);

        var validated = Validator().Validate(response, Request());

        Assert.Empty(validated.Recipes);
        Assert.Equal(notice, validated.Notice);
    }

    [Fact]
    public void A_recipe_using_only_available_ingredients_survives()
    {
        var response = Batch(Dish("Buttery Scrambled Eggs", "Eggs", "Butter", "Salt"));

        var validated = Validator().Validate(response, Request());

        Assert.Single(validated.Recipes);
    }

    [Fact]
    public void A_recipe_needing_something_unavailable_is_still_the_search_clients_business()
    {
        // The validator is not the available-only gate and must not become one: it judges safety and
        // source, and a recipe wanting cream is perfectly safe. The search client enforces the mode while
        // it still has candidates left, which is what lets it look for another page.
        var response = Batch(Dish("Creamy Scrambled Eggs", "Eggs", "Butter", "Double cream"));

        var validated = Validator().Validate(response, Request());

        Assert.Single(validated.Recipes);
    }

    [Fact]
    public void A_batch_that_arrived_and_was_wholly_blocked_is_still_an_error()
    {
        // The case the throw exists for, and the one the fix must not swallow: recipes came in, every one
        // failed a structural check, and that is a real failure with an accurate message.
        var unverified = Dish("Scrambled Eggs", "Eggs", "Butter") with { SourceVerified = false };
        var response = new RecipeGenerationResponse([unverified], "Google Search", "Safety");

        var failure = Assert.Throws<RecipeSafetyException>(() => Validator().Validate(response, Request()));

        Assert.Contains("safety checks", failure.Message);
    }

    [Fact]
    public void A_batch_blocked_by_a_restriction_still_names_the_restriction_case()
    {
        var response = Batch(Dish("Bacon and Eggs", "Eggs", "Smoked bacon"));

        Assert.Throws<RecipeSafetyException>(() =>
            Validator().Validate(response, Request(diet: "Vegetarian")));
    }

    [Theory]
    [InlineData(0, 0, "No recipe was found that needs nothing bought.",
        "No recipe was found that needs nothing bought.")]
    [InlineData(0, 3, "Showing 3 of 4.",
        "Showing 3 of 4. No recipes found using only what you have.")]
    [InlineData(0, 0, "", "No recipes found using only what you have.")]
    [InlineData(2, 2, "", "These need nothing bought beyond store-cupboard staples (salt, pepper, oil, water).")]
    public void The_notice_explains_an_empty_result_once(int kept, int arrived, string incoming, string expected)
    {
        // Live, the customer read: "No recipe was found that needs nothing bought. Showing every practical
        // match instead is one tap away. No recipes found using only what you have." Two layers each
        // explaining the same empty batch. Nothing arrived and the search client already said so: its
        // sentence stands alone. Recipes arrived and this filter emptied them: say so, because nothing
        // upstream has.
        Assert.Equal(expected, RecipeCatalogService.AvailableOnlyNotice(incoming, kept, arrived));
    }

    private static GenerateRecipesRequest Request(string diet = "Anything") => new()
    {
        Ingredients = [new IngredientInput("eggs", "4"), new IngredientInput("butter", "20 g")],
        Allergens = [],
        DietaryPreference = diet,
        MainIngredient = "eggs",
        Servings = 4,
        MaxRecipes = 4,
        OnlyUseAvailableIngredients = true,
    };

    private static RecipeGenerationResponse Batch(RecipeSuggestion recipe) =>
        new([recipe], "Google Search", "Safety");

    private static RecipeSuggestion Dish(string title, params string[] ingredientLines) => new(
        Guid.NewGuid(),
        title,
        "Published by a.test.",
        10,
        "Easy",
        "Not stated",
        4,
        IngredientMatch: 0,
        Tags: [],
        Ingredients: ingredientLines
            .Select(line => new RecipeIngredient("as stated", line, OriginalText: line))
            .ToList(),
        Steps: ["Cook it."],
        Accent: "coral")
    {
        SourceVerified = true,
        SourceUrl = "https://a.test/recipe",
    };
}
