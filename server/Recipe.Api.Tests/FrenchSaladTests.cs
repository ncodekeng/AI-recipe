using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// French plus Salad returned nothing, with an error reading "No sourced online recipe passed the selected
/// safety checks" -- for a search where no safety check had run.
///
/// The error message was a reporting defect and is fixed separately. The reason the batch was empty is
/// here: the French list held fifteen dishes and not one salad, so no French salad page matched a dish the
/// table knew. A salade nicoise write-up whose publisher states Mediterranean, American, or just "Salad"
/// therefore reached CuisineFit as "the publisher says another kitchen and the dish is not ours" -- a
/// confirmed mismatch -- and every candidate was dropped. The kitchen's own salads were missing from the
/// culinary knowledge base, which is a gap in what the app knows, not a rule judging wrongly.
///
/// The second half of these is the part that must hold: nothing here may loosen the exclusions. A main
/// course served with a salad is still not a salad, steak frites is still not one, and a page whose
/// publisher names a genuinely different kitchen is still refused.
///
/// Zero Serper credits: all of this is judgement on text, not search.
/// </summary>
public sealed class FrenchSaladTests
{
    [Fact]
    public void The_french_kitchen_offers_salads()
    {
        var salads = CuisineDishes.For("French", new HashSet<string>(), mealType: "Salad")
            .Where(dish => dish.MealTypes.Contains("Salad", StringComparer.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(salads);
        Assert.Contains(salads, dish => dish.Name.Contains("nicoise", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Salade Niçoise")]
    [InlineData("Salade Nicoise")]
    [InlineData("Classic Niçoise Salad")]
    [InlineData("Salade Lyonnaise")]
    [InlineData("Céleri Rémoulade")]
    public void A_french_salad_is_recognised_as_a_french_dish(string title)
    {
        Assert.Equal("French", CuisineDishes.FromDishName(title));
    }

    [Theory]
    [InlineData("Mediterranean")]
    [InlineData("American")]
    [InlineData("Salad")]
    [InlineData(null)]
    public void A_nicoise_survives_whatever_the_publisher_filed_it_under(string? publisherCuisine)
    {
        // The exact shape of the failure: the dish is French, so the publisher's own label cannot make it
        // a confirmed mismatch on its own.
        var verdict = CuisineFit.Assess("French", publisherCuisine, "Salade Niçoise");

        Assert.False(
            CuisineFit.IsConfirmedMismatch(verdict.Standing),
            $"publisher '{publisherCuisine}' made a nicoise a {CuisineFit.Label(verdict.Standing)}: {verdict.Reason}");
    }

    [Fact]
    public void A_nicoise_reads_as_a_salad()
    {
        var verdict = MealTypeFit.Assess("Salad", publisherCategory: "Salad", title: "Salade Niçoise");

        Assert.True(verdict.Accepted, $"{MealTypeFit.Label(verdict.Standing)} -- {verdict.Reason}");
    }

    [Fact]
    public void An_accented_dish_name_still_finds_its_kitchen()
    {
        // The table is written without accents and publishers write with them. Folding them is what lets
        // the two meet, and it is not specific to salads.
        Assert.Equal("French", CuisineDishes.FromDishName("Pissaladière"));
        Assert.Equal("French", CuisineDishes.FromDishName("Bœuf Bourguignon".Replace("œ", "oe")));
    }

    [Theory]
    [InlineData("Steak Frites", "the dish the client saw returned under Salad")]
    [InlineData("Roast Chicken with a Green Salad", "a main course served with one")]
    [InlineData("Coq au Vin", "a French dish that is not a salad")]
    public void A_non_salad_is_still_not_a_salad(string title, string why)
    {
        var verdict = MealTypeFit.Assess("Salad", publisherCategory: null, title: title);

        // The search client admits a page on verdict.Accepted, so an unresolved salad is refused too --
        // which is what "strict" means for a dish form and is the rule the client asked for.
        Assert.False(
            verdict.Accepted,
            $"{title} passed as a salad ({why}): {MealTypeFit.Label(verdict.Standing)} -- {verdict.Reason}");
    }

    [Theory]
    [InlineData("Thai Beef Salad", "Thai")]
    [InlineData("Caprese Salad", "Italian")]
    public void A_salad_from_another_kitchen_is_still_refused(string title, string publisherCuisine)
    {
        var verdict = CuisineFit.Assess("French", publisherCuisine, title);

        Assert.True(
            CuisineFit.IsConfirmedMismatch(verdict.Standing),
            $"{title} passed as French: {CuisineFit.Label(verdict.Standing)} -- {verdict.Reason}");
    }
}
