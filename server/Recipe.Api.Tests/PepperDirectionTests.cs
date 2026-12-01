using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The same word on each side of the comparison means different things.
///
/// "Pepper" in a basket is a capsicum -- that is what somebody picked off a shelf -- and the alias table
/// maps it that way, which is right and is deliberately unchanged. "Pepper" in a publisher's ingredient
/// line is the seasoning, and reading it as a vegetable made almost every egg recipe need shopping:
/// "salt and pepper" appears in nearly all of them, so "cook with what I have" could rarely succeed.
///
/// Anything still ambiguous stays a required ingredient. That is the conservative direction, because the
/// promise the mode makes is that nothing needs buying.
/// </summary>
public sealed class PepperDirectionTests
{
    private static readonly IngredientNormalizer Normalizer = new();

    [Theory]
    [InlineData("pepper")]
    [InlineData("salt and pepper")]
    [InlineData("salt and pepper to taste")]
    [InlineData("freshly ground pepper")]
    [InlineData("ground pepper")]
    [InlineData("cracked pepper")]
    [InlineData("pepper, to taste")]
    public void A_recipe_line_that_reads_as_seasoning_is_a_staple(string line)
    {
        Assert.True(
            Normalizer.IsPantryStapleInRecipeLine(line),
            $"'{line}' reads as seasoning and should not need buying");
    }

    [Theory]
    [InlineData("1 pepper, chopped")]
    [InlineData("2 peppers")]
    [InlineData("red pepper")]
    [InlineData("red bell pepper")]
    [InlineData("bell pepper")]
    [InlineData("1 green pepper, deseeded")]
    [InlineData("capsicum")]
    [InlineData("scotch bonnet pepper")]
    [InlineData("jalapeno pepper")]
    [InlineData("sliced peppers")]
    public void A_recipe_line_that_reads_as_a_vegetable_still_needs_buying(string line)
    {
        Assert.False(
            Normalizer.IsPantryStapleInRecipeLine(line),
            $"'{line}' is a vegetable and must still count as required");
    }

    [Fact]
    public void The_basket_side_is_unchanged()
    {
        // Not a global remap: a basket "pepper" is still the vegetable, so picking peppers off a shelf and
        // matching them against a recipe that wants peppers still works.
        Assert.False(Normalizer.IsPantryStaple("pepper"));
        Assert.Equal(Normalizer.Normalize("bell pepper"), Normalizer.Normalize("pepper"));
    }

    [Theory]
    [InlineData("sea salt")]
    [InlineData("salted butter")]
    public void Salt_words_are_read_as_before(string line)
    {
        // "sea salt" is salt; "salted butter" is butter and must not be waved through as salt.
        Assert.Equal(line == "sea salt", Normalizer.IsPantryStapleInRecipeLine(line));
    }
}
