using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Telling two write-ups of one dinner apart from two different dinners, where word overlap alone could not.
///
/// Every pair here came out of a measured search. On 26 November 2026 a Korean basket returned three
/// bibimbaps in four results, an Italian basket returned "Cheesy Lasagna" beside "Classic lasagne", and the
/// client's own Mexican basket returned "Ground Beef Fajitas" beside "Ground Beef Fajita Tacos". The pairs
/// that must stay apart are here for the same reason: the rule that catches the duplicates must not start
/// merging a brisket joint with brisket tacos.
/// </summary>
public sealed class SemanticDishDedupTests
{
    [Theory]
    // The client's report: a fajita is served in a tortilla, so naming the taco adds nothing.
    [InlineData("Ground Beef Fajitas", "Ground Beef Fajita Tacos")]
    [InlineData("Beef Fajitas", "Beef Fajita Wraps")]
    // Three bibimbaps in one batch. The words that differ are adjectives, not ingredients.
    [InlineData("Easy Bibimbap Bowl Recipe", "Bibimbap (Korean Mixed Rice Bowl)")]
    [InlineData("Easy Bibimbap Bowl Recipe", "Simple Veggie Bibimbap")]
    [InlineData("Bibimbap (Korean Mixed Rice Bowl)", "Simple Veggie Bibimbap")]
    // One dish, two spellings. No stemmer brings these together: they differ before any suffix.
    [InlineData("Cheesy Lasagna", "Classic lasagne")]
    // The method the dish is defined by, written out by one publisher and not the other.
    [InlineData("Shrimp Pad See Ew", "Pad See Ew (Thai Stir-Fried Soy Sauce Noodles)")]
    // A regional alias against the name the table uses.
    [InlineData("Russian Vinaigrette Salad", "Vinegret")]
    public void Two_write_ups_of_one_dinner(string first, string second)
    {
        Assert.True(RecipeDishConcept.IsSameDish(first, second),
            $"should be one dish: '{first}' and '{second}'");
        Assert.True(RecipeDishConcept.IsSameDish(second, first), "the test must be symmetric");
    }

    [Theory]
    // Different main ingredient. Both are tacos and they are not one dinner.
    [InlineData("Beef Tacos", "Chicken Tacos")]
    [InlineData("Pork Bibimbap", "Beef Bibimbap")]
    // A cut of meat is not a dish, so adding a carrier makes a different dinner. This is the pair the
    // form guard was written for, and the reason the carrier exception needs the table to agree first.
    [InlineData("Beef Brisket", "Beef Brisket Tacos")]
    [InlineData("Chicken Rice", "Chicken Rice Soup")]
    // A cooking method the dish does not imply still separates two titles.
    [InlineData("Grilled Chicken Tacos", "Fried Chicken Tacos")]
    [InlineData("Beef Brisket", "Barbecue Beef Brisket")]
    [InlineData("Beef Brisket", "Slow-Roast Beef Brisket")]
    public void Two_different_dinners(string first, string second)
    {
        Assert.False(RecipeDishConcept.IsSameDish(first, second),
            $"should be two dishes: '{first}' and '{second}'");
        Assert.False(RecipeDishConcept.IsSameDish(second, first), "the test must be symmetric");
    }

    [Fact]
    public void The_table_resolves_a_spelling_and_an_alias_to_one_dish()
    {
        Assert.Equal("lasagne", CuisineDishes.DishNameFrom("Classic Lasagna Bake"));
        Assert.Equal("lasagne", CuisineDishes.DishNameFrom("Cheesy Lasagne"));
        Assert.Equal("vinegret", CuisineDishes.DishNameFrom("Russian Vinaigrette Salad"));
        Assert.Null(CuisineDishes.DishNameFrom("Beef Brisket"));
        Assert.Null(CuisineDishes.DishNameFrom(""));
    }

    [Fact]
    public void A_dish_declares_the_forms_its_own_carrier_accounts_for()
    {
        // Derived from the dish's core ingredients, so it is not a list of Mexican dish names.
        Assert.Contains("taco", CuisineDishes.ImpliedForms("fajitas"));
        Assert.Contains("wrap", CuisineDishes.ImpliedForms("fajitas"));

        // A dish with no carrier among its core ingredients implies no form at all.
        Assert.Empty(CuisineDishes.ImpliedForms("bibimbap"));
        Assert.Empty(CuisineDishes.ImpliedForms("not a dish"));
    }

    [Fact]
    public void A_dish_declares_its_own_cooking_method()
    {
        Assert.Equal("fry", CuisineDishes.DeclaredMethod("pad see ew"));
        Assert.Equal("bake", CuisineDishes.DeclaredMethod("lasagne"));
        Assert.Null(CuisineDishes.DeclaredMethod("not a dish"));
    }
}
