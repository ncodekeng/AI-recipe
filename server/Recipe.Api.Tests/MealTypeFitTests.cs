using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The client picked French and Salad and PLATE returned "Next level steak frites" at 15%. Meal type was a
/// word appended to the search query and an input to the component penalty; nothing ever compared what came
/// back against what was asked for. Steak frites is French, is a whole dish, and used the basket's potatoes,
/// so every gate that existed passed it.
///
/// Salad, soup and sandwich are shapes of dish and are judged strictly here. Breakfast, lunch, dinner and
/// snack are occasions most publishers never state, so those reject only a stated contradiction.
/// </summary>
public sealed class MealTypeFitTests
{
    // ---- The reported fault -------------------------------------------------------------------------

    [Fact]
    public void Steak_frites_is_not_a_salad()
    {
        var verdict = MealTypeFit.Assess("Salad", "Main course", "Next level steak frites");

        Assert.Equal(MealTypeStanding.Unresolved, verdict.Standing);
        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void A_french_salad_the_publisher_names_is_accepted()
    {
        var verdict = MealTypeFit.Assess("Salad", "Salad", "Salade Nicoise");

        Assert.Equal(MealTypeStanding.Confirmed, verdict.Standing);
        Assert.True(verdict.Accepted);
    }

    [Fact]
    public void A_salad_the_publisher_files_as_a_main_course_is_still_a_salad()
    {
        // The case the client asked to keep eligible. A Main Course does not contradict Salad, and the two
        // are routinely listed together -- which is why extraction now keeps every category rather than the
        // first one it finds.
        var verdict = MealTypeFit.Assess("Salad", "Main Course; Salad", "Warm Puy Lentil and Goat Cheese");

        Assert.Equal(MealTypeStanding.Confirmed, verdict.Standing);
        Assert.True(verdict.Accepted);
    }

    [Fact]
    public void A_salad_dressing_is_not_a_salad()
    {
        var verdict = MealTypeFit.Assess("Salad", "Dressing", "Classic French Vinaigrette");

        Assert.Equal(MealTypeStanding.ConfirmedMismatch, verdict.Standing);
        Assert.Contains("component", verdict.Reason);
    }

    [Theory]
    [InlineData("Roast Chicken with a Green Salad")]
    [InlineData("Grilled Steak served with Salad")]
    [InlineData("Lamb Chops with a Tomato Salad")]
    public void A_main_course_served_with_a_side_salad_is_not_a_salad(string title)
    {
        var verdict = MealTypeFit.Assess("Salad", null, title);

        Assert.Equal(MealTypeStanding.ConfirmedMismatch, verdict.Standing);
        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void A_salad_dressing_named_only_in_the_title_is_still_not_a_salad()
    {
        var verdict = MealTypeFit.Assess("Salad", null, "Creamy Salad Dressing");

        Assert.Equal(MealTypeStanding.ConfirmedMismatch, verdict.Standing);
    }

    [Theory]
    [InlineData("Green Bean and Basil Salad with Balsamic")]
    [InlineData("French Potato Salad")]
    [InlineData("Chicken Avocado Salad")]
    public void A_dish_whose_title_names_it_a_salad_is_accepted_without_a_publisher_category(string title)
    {
        // Missing publisher metadata must not reject on its own when other evidence is available.
        var verdict = MealTypeFit.Assess("Salad", null, title);

        Assert.Equal(MealTypeStanding.Confirmed, verdict.Standing);
        Assert.True(verdict.Accepted);
    }

    // ---- The other two dish forms -------------------------------------------------------------------

    [Fact]
    public void A_soup_is_confirmed_and_a_stew_is_not()
    {
        Assert.True(MealTypeFit.Assess("Soup", "Soup", "French Onion Soup").Accepted);
        Assert.False(MealTypeFit.Assess("Soup", "Main course", "Beef Bourguignon").Accepted);
    }

    [Fact]
    public void A_sandwich_is_confirmed_and_a_roast_is_not()
    {
        Assert.True(MealTypeFit.Assess("Sandwich", null, "Croque Monsieur Sandwich").Accepted);
        Assert.False(MealTypeFit.Assess("Sandwich", "Main course", "Roast Pork Belly").Accepted);
    }

    [Fact]
    public void One_stated_form_contradicts_another()
    {
        var verdict = MealTypeFit.Assess("Salad", "Soup", "Chilled Cucumber Soup");

        Assert.Equal(MealTypeStanding.ConfirmedMismatch, verdict.Standing);
    }

    // ---- Occasions ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("Breakfast")]
    [InlineData("Lunch")]
    [InlineData("Dinner")]
    [InlineData("Snack")]
    public void An_occasion_accepts_a_dish_whose_publisher_states_nothing(string occasion)
    {
        // Most pages state no occasion at all. A suitable dish is suitable whether or not anyone wrote it
        // down, so these must not be judged the way a dish form is.
        var verdict = MealTypeFit.Assess(occasion, null, "Chicken and Leek Traybake");

        Assert.Equal(MealTypeStanding.Compatible, verdict.Standing);
        Assert.True(verdict.Accepted);
    }

    [Theory]
    [InlineData("Breakfast")]
    [InlineData("Lunch")]
    [InlineData("Dinner")]
    [InlineData("Snack")]
    public void An_occasion_rejects_another_course_outright(string occasion)
    {
        Assert.False(MealTypeFit.Assess(occasion, "Dessert", "Tarte Tatin").Accepted);
        Assert.False(MealTypeFit.Assess(occasion, "Cocktail", "Kir Royale").Accepted);
    }

    [Fact]
    public void An_occasion_the_publisher_states_is_confirmed()
    {
        var verdict = MealTypeFit.Assess("Breakfast", "Breakfast; Brunch", "Buckwheat Galettes");

        Assert.Equal(MealTypeStanding.Confirmed, verdict.Standing);
    }

    [Fact]
    public void A_component_is_rejected_for_an_occasion_too()
    {
        Assert.False(MealTypeFit.Assess("Dinner", "Sauce", "Beurre Blanc").Accepted);
    }

    // ---- Any ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Any")]
    [InlineData("")]
    [InlineData(null)]
    public void Any_judges_nothing(string? mealType)
    {
        foreach (var (category, title) in new[]
                 {
                     ("Main course", "Next level steak frites"),
                     ("Dessert", "Tarte Tatin"),
                     ("Dressing", "Classic French Vinaigrette"),
                     (null, "Something nobody classified"),
                 })
        {
            var verdict = MealTypeFit.Assess(mealType, category, title);
            Assert.Equal(MealTypeStanding.NotAsked, verdict.Standing);
            Assert.True(verdict.Accepted);
        }
    }

    // ---- Across cuisines, so nothing is tuned to French ----------------------------------------------

    [Theory]
    [InlineData("Salad", "Greek Salad", true)]
    [InlineData("Salad", "Thai Green Papaya Salad", true)]
    [InlineData("Salad", "Chicken Tikka Masala", false)]
    [InlineData("Soup", "Japanese Miso Soup", true)]
    [InlineData("Soup", "Beef Brisket Tacos", false)]
    [InlineData("Sandwich", "Vietnamese Banh Mi Sandwich", true)]
    [InlineData("Sandwich", "Mushroom Risotto", false)]
    public void The_rule_is_about_the_dish_not_the_kitchen(string mealType, string title, bool accepted)
    {
        Assert.Equal(accepted, MealTypeFit.Assess(mealType, null, title).Accepted);
    }

    // ---- A panini is a sandwich ---------------------------------------------------------------------

    [Theory]
    [InlineData("Caprese Panini with Mozzarella and Tomato")]
    [InlineData("Chicken Pesto Panini")]
    [InlineData("Grilled Panino with Prosciutto")]
    [InlineData("Cheese and Ham Toastie")]
    public void A_panini_is_a_sandwich(string title)
    {
        // Measured on 2 December 2026: the Italian sandwich basket -- ciabatta, mozzarella, tomatoes,
        // basil -- was the one strict-form request the improved query planner could not satisfy. It asked
        // for the dish that basket most obviously makes, and this gate answered that nothing established
        // the page was a sandwich, because nothing in the app knew what a panini is.
        var verdict = MealTypeFit.Assess("Sandwich", null, title);

        Assert.True(verdict.Accepted, verdict.Reason);
    }

    [Theory]
    [InlineData("Tomato and Basil Bruschetta")]
    [InlineData("Crostini with Ricotta and Honey")]
    [InlineData("Garlic Focaccia")]
    [InlineData("Cheese on Toast with a Side Salad")]
    public void Bread_under_a_topping_is_not_a_sandwich(string title)
    {
        // The other half of the same change, and the half that matters: the point was to recognise one
        // dish, not to make the filter easier to pass. Bruschetta and crostini are toppings on an open
        // slice, which is why a publisher files them under antipasti.
        Assert.False(MealTypeFit.Assess("Sandwich", null, title).Accepted);
    }

    [Fact]
    public void A_panini_is_not_a_salad()
    {
        // The knowledge has to cut both ways, or it is just a looser filter. The table records a panini as
        // a sandwich, so a Salad request must refuse one outright rather than merely fail to place it.
        var verdict = MealTypeFit.Assess("Salad", null, "Caprese Panini");

        Assert.Equal(MealTypeStanding.ConfirmedMismatch, verdict.Standing);
    }

    [Fact]
    public void The_sandwich_a_publisher_categorises_as_a_panini_is_a_sandwich()
    {
        var verdict = MealTypeFit.Assess("Sandwich", "Lunch; Panini", "Mozzarella and Tomato Ciabatta");

        Assert.Equal(MealTypeStanding.Confirmed, verdict.Standing);
    }

    [Fact]
    public void Strict_forms_and_occasions_are_told_apart()
    {
        Assert.True(MealTypeFit.IsStrictDishForm("Salad"));
        Assert.True(MealTypeFit.IsStrictDishForm("soup"));
        Assert.True(MealTypeFit.IsStrictDishForm("Sandwich"));
        Assert.False(MealTypeFit.IsStrictDishForm("Dinner"));
        Assert.False(MealTypeFit.IsStrictDishForm("Any"));

        Assert.True(MealTypeFit.IsOccasion("Dinner"));
        Assert.True(MealTypeFit.IsOccasion("Breakfast"));
        Assert.False(MealTypeFit.IsOccasion("Salad"));
    }
}
