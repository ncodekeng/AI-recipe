using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// "Cook with what I have" found nothing for eggs, butter and salt. Discovery and rejection were both
/// working correctly -- the live log showed candidates genuinely needing milk, ham, bacon and potatoes --
/// but the first rejection was missing only **pepper**.
///
/// The staple list held five exact strings and was matched by equality, so "pepper", "sea salt" and
/// "vegetable oil" all counted as shopping. Near enough every egg recipe says "salt and pepper", so the
/// mode could almost never succeed.
///
/// The second half of this is the part that must not regress: a vegetable is not a staple. Treating the
/// list as phrase containment would make "red pepper" free and tell somebody a recipe needs nothing bought
/// when it needs a capsicum.
/// </summary>
public sealed class PantryStapleSpellingTests
{
    private static readonly IngredientNormalizer Normalizer = new();

    [Theory]
    [InlineData("black pepper")]
    [InlineData("freshly ground black pepper")]
    [InlineData("salt")]
    [InlineData("sea salt")]
    [InlineData("kosher salt")]
    [InlineData("water")]
    [InlineData("boiling water")]
    [InlineData("oil")]
    [InlineData("olive oil")]
    [InlineData("vegetable oil")]
    [InlineData("sunflower oil")]
    public void An_ordinary_spelling_of_a_staple_is_a_staple(string ingredient)
    {
        Assert.True(Normalizer.IsPantryStaple(ingredient), $"'{ingredient}' should not need buying");
    }

    [Fact]
    public void Bare_pepper_remains_the_vegetable()
    {
        // Recorded rather than fixed: "pepper" canonicalises to "bell pepper", which is right for a basket
        // and wrong for a recipe line meaning the seasoning. Resolving it needs a direction-aware
        // normaliser and is a product decision, not a defect to patch here.
        Assert.False(Normalizer.IsPantryStaple("pepper"));
    }

    [Theory]
    [InlineData("red pepper")]
    [InlineData("bell pepper")]
    [InlineData("peppers")]
    [InlineData("scotch bonnet pepper")]
    [InlineData("salted butter")]
    [InlineData("butter")]
    [InlineData("eggs")]
    [InlineData("oily fish")]
    public void A_real_ingredient_is_never_treated_as_a_staple(string ingredient)
    {
        // The guard against fixing this with phrase containment. Every one of these contains a staple word
        // and is something a customer has to actually have.
        Assert.False(Normalizer.IsPantryStaple(ingredient), $"'{ingredient}' must still count as needed");
    }
}
