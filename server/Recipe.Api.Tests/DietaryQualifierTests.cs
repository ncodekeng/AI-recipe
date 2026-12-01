using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Two faults the basket suite and the live run turned up, from opposite directions.
///
/// A recipe calling for gluten-free pasta was judged a gluten conflict and the whole batch was dropped --
/// for the one person who most needed the filter to work. "pasta" belongs in the gluten list, so the repair
/// is to read the qualifier rather than to remove the term.
///
/// And a live vegetarian search returned "Steak, courgette &amp; summer bean salad", whose ingredients read
/// "250g sirloin or rump steaks". The meat list named animals and never cuts, so no word in it appeared.
///
/// These go through RecipeSafetyValidator, the component the pipeline actually uses, rather than the
/// internal rules directly.
/// </summary>
public sealed class DietaryQualifierTests
{
    [Fact]
    public void Gluten_free_pasta_is_not_a_gluten_conflict()
    {
        var response = Batch(Dish("Tomato Pasta", "Gluten-free pasta", "Tomatoes", "Garlic"));

        var validated = new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(allergens: ["Gluten"]));

        Assert.Single(validated.Recipes);
    }

    [Fact]
    public void Ordinary_pasta_is_still_a_gluten_conflict()
    {
        // The repair must not open the door: removing "pasta" from the list would have let this through.
        var response = Batch(Dish("Tomato Pasta", "Pasta", "Tomatoes", "Garlic"));

        Assert.Throws<RecipeSafetyException>(() =>
            new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(allergens: ["Gluten"])));
    }

    [Fact]
    public void A_qualifier_on_one_line_does_not_excuse_another()
    {
        // Contradictory evidence: the gluten-free pasta is fine, the plain flour is not, and the recipe
        // conflicts because of the flour.
        var response = Batch(Dish("Pasta with a Roux", "Gluten-free pasta", "Plain flour", "Butter"));

        Assert.Throws<RecipeSafetyException>(() =>
            new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(allergens: ["Gluten"])));
    }

    [Fact]
    public void A_line_that_says_it_is_not_gluten_free_still_conflicts()
    {
        var response = Batch(Dish("Pasta Bake", "Pasta (not gluten free)", "Tomatoes"));

        Assert.Throws<RecipeSafetyException>(() =>
            new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(allergens: ["Gluten"])));
    }

    [Fact]
    public void A_nut_free_claim_does_not_excuse_peanuts()
    {
        // Deliberately narrow: peanuts answer to "peanut" alone, so a broad "nut free" badge cannot
        // wave them through.
        var response = Batch(Dish("Satay Noodles", "Nut free chocolate", "Peanuts", "Rice noodles"));

        Assert.Throws<RecipeSafetyException>(() =>
            new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(allergens: ["Peanuts"])));
    }

    [Theory]
    [InlineData("250g sirloin or rump steaks")]
    [InlineData("500 g beef mince")]
    [InlineData("2 ribeye steaks")]
    [InlineData("100 g chorizo, sliced")]
    [InlineData("4 slices of pastrami")]
    [InlineData("1 kg venison shoulder")]
    public void A_cut_of_meat_is_meat_for_a_vegetarian(string line)
    {
        var response = Batch(Dish("Summer Bean Salad", line, "Green beans", "Courgettes"));

        Assert.Throws<RecipeSafetyException>(() =>
            new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(diet: "Vegetarian")));
    }

    [Fact]
    public void Meat_free_mince_is_not_meat()
    {
        var response = Batch(Dish("Vegetarian Bolognese", "Meat-free mince", "Tomatoes", "Onion"));

        var validated = new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(diet: "Vegetarian"));

        Assert.Single(validated.Recipes);
    }

    [Fact]
    public void A_vegetable_dish_is_still_fine_for_a_vegetarian()
    {
        var response = Batch(Dish("Lentil Dal", "Red lentils", "Tomatoes", "Onion", "Garam masala"));

        var validated = new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, Request(diet: "Vegetarian"));

        Assert.Single(validated.Recipes);
    }

    private static GenerateRecipesRequest Request(List<string>? allergens = null, string diet = "Anything") => new()
    {
        Ingredients = [new IngredientInput("tomatoes", "4")],
        Allergens = allergens ?? [],
        DietaryPreference = diet,
        MainIngredient = "tomatoes",
        Servings = 4,
        MaxRecipes = 4,
    };

    private static RecipeGenerationResponse Batch(RecipeSuggestion recipe) =>
        new([recipe], "Google Search", "Safety");

    private static RecipeSuggestion Dish(string title, params string[] ingredientLines) => new(
        Guid.NewGuid(),
        title,
        "Published by a.test.",
        30,
        "Medium",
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
