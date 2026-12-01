using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// A basket holding "Butter" was told it was missing "unsalted butter", "salted butter" and "Butter".
/// Live, on the bread-and-cheese and eggs baskets, every croque monsieur and every scrambled egg was
/// turned down partly for a thing the kitchen already had.
///
/// The question these answer is where the qualifier is lost: in <see cref="IngredientNormalizer.Matches"/>
/// itself, or in the text the ranking service hands it.
/// </summary>
public sealed class QualifiedIngredientMatchTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly IngredientNormalizer Normalizer = new();

    [Theory]
    [InlineData("Butter", "butter")]
    [InlineData("Butter", "unsalted butter")]
    [InlineData("Butter", "salted butter")]
    [InlineData("Butter", "Butter")]
    [InlineData("Butter", "50 g unsalted butter, melted")]
    [InlineData("Eggs", "4 large eggs, beaten")]
    [InlineData("Potatoes", "2 medium Yukon gold potatoes")]
    public void A_qualified_form_of_a_basket_ingredient_matches_it(string basket, string recipeLine)
    {
        output.WriteLine(
            $"basket '{basket}' -> '{Normalizer.Normalize(basket)}' | " +
            $"line '{recipeLine}' -> '{Normalizer.Normalize(recipeLine)}'");

        Assert.True(
            Normalizer.Matches(basket, recipeLine),
            $"'{recipeLine}' should be satisfied by having '{basket}'");
    }

    [Theory]
    [InlineData("Butter", "peanut butter")]
    [InlineData("Beef", "beef stock")]
    [InlineData("Cheese", "cream cheese frosting")]
    public void A_different_ingredient_is_not_satisfied_by_a_similar_name(string basket, string recipeLine)
    {
        // The distinctions that must survive any fix: peanut butter is not butter, stock is not the meat,
        // and a cut is not interchangeable with mince.
        output.WriteLine(
            $"basket '{basket}' -> '{Normalizer.Normalize(basket)}' | " +
            $"line '{recipeLine}' -> '{Normalizer.Normalize(recipeLine)}'");

        Assert.False(
            Normalizer.Matches(basket, recipeLine),
            $"'{recipeLine}' must not be satisfied by having '{basket}'");
    }

    [Fact]
    public void Two_known_gaps_in_qualified_matching()
    {
        // Found by this probe and deliberately left standing, recorded rather than quietly fixed.
        //
        // A named cheese is not matched by a basket "cheese": "extra-mature cheddar cheese" normalises to
        // "cheddar", which shares no phrase with "cheese". Every named variety has the same problem, so the
        // repair belongs in the alias table rather than in the matching rule.
        Assert.False(Normalizer.Matches("Cheese", "extra-mature cheddar cheese"));

        // A cut is not distinguished from mince: both normalise to "beef", so a basket of brisket is
        // treated as satisfying a recipe wanting mince. Fixing it means teaching the normaliser cuts, which
        // reaches further than this task and risks the opposite error.
        Assert.True(Normalizer.Matches("Beef brisket", "beef mince"));
    }

    [Fact]
    public void The_ranking_service_counts_a_qualified_line_as_available()
    {
        // The path that actually produced the complaint: ranking decides what is missing, and it is what
        // the available-only rule reads.
        var match = new RecipeRankingService(Normalizer).CalculateMatch(
            [new IngredientInput("Butter", "20 g"), new IngredientInput("Eggs", "4")],
            [
                new RecipeIngredient("50 g", "unsalted butter", OriginalText: "50 g unsalted butter, melted"),
                new RecipeIngredient("4", "large eggs", OriginalText: "4 large eggs, beaten"),
            ],
            mainIngredient: "Eggs",
            publisherCategory: null,
            mealType: "",
            requestedCuisine: "",
            publisherCuisine: null,
            title: "Buttery Scrambled Eggs");

        output.WriteLine($"missing: {string.Join(", ", match.MissingIngredients.Select(item => item.Name))}");
        Assert.Empty(match.MissingIngredients);
    }
}
