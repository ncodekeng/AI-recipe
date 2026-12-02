using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Whether a batch of four is four different dinners.
///
/// Deduplication already answers a narrower question -- are these two pages the same recipe -- and answers
/// it conservatively, because a barbecue brisket and a slow-roast brisket are genuinely two dinners. That
/// left the client's own basket passing every check and still reading as a repeat:
///
///   Ground Beef Quesadillas 86, Spiced BBQ Beef Quesadillas Rapidas 83,
///   Sheet Pan Steak Fajitas 81, Beef Fajitas 79
///
/// Four distinct recipes, two dinners. One title says BBQ and the other does not; one says sheet pan and
/// the other does not. The client's instruction was that a cooking method alone must not buy a slot, and
/// these tests hold that line without merging dishes that really do differ.
/// </summary>
public sealed class DishFamilyTests
{
    [Theory]
    // The two gaps the last round reported as named limitations, closed in the table rather than by
    // loosening the rule. See CuisineDishes.Dish.Form.
    //
    // "Vinaigrette Beet Potato Salad" beside "Vinegret Beet Salad" was one Eastern European dinner under
    // two spellings, counted as two. A bare "vinaigrette" alias would have called a French mustard
    // dressing an Eastern European dish, so the aliases are two words and the dish declares that its kind
    // of dinner is a salad.
    [InlineData("Vinegret Beet Salad", "Vinaigrette Beet Potato Salad")]
    [InlineData("Russian Beet Salad", "Vinaigrette Beetroot Salad")]
    // Swedish meatballs beside meatballs nobody attributes to a country. The first resolved to the dish
    // and the second to the bare form word, so the two never met.
    [InlineData("Swedish Meatballs with Cream Gravy", "Pork Meatballs in Cream Sauce")]
    [InlineData("Köttbullar", "Easy Beef Meatballs")]
    [InlineData("Svenska Köttbullar", "Spanish Albondigas")]
    // And a Lancashire hotpot is the stew the table already reads a bare "hotpot" as.
    [InlineData("Lancashire Hotpot", "Lighter Lamb Hotpot")]
    [InlineData("Lancashire Hot Pot (Using Leftover Lamb)", "Slow Cooked Beef Casserole")]
    public void Two_spellings_of_one_dinner_are_one_dinner(string first, string second)
    {
        Assert.Equal(1, DishFamily.DistinctFamilies([first, second]));
        Assert.True(DishFamily.AlreadyRepresented(second, [first]));
    }

    [Theory]
    // Two curries are two dinners. Deriving the family from any form word in a dish's own name -- which
    // would have fixed the meatballs in one line -- makes a green curry, a massaman and a korma one
    // dinner, and that is worse than the problem being fixed. So the form is declared dish by dish.
    [InlineData("Thai Green Curry", "Chicken Korma")]
    [InlineData("Beef Massaman Curry", "Thai Green Curry")]
    [InlineData("Swedish Meatballs", "Beef Stroganoff")]
    [InlineData("Potato Gratin", "Ratatouille")]
    public void Dishes_that_really_differ_stay_apart(string first, string second)
    {
        Assert.Equal(2, DishFamily.DistinctFamilies([first, second]));
    }

    [Theory]
    // The narrowness of the new aliases, tested where it actually matters: the cuisine they imply.
    //
    // A dish alias is evidence about which kitchen a page came from, so a loose one mislabels recipes. A
    // bare "vinaigrette" alias would have called every French mustard dressing Eastern European. These
    // need the two words adjacent and in order, so a beet salad dressed with a vinaigrette does not
    // match -- it is still grouped with other salads for diversity, by the salad form, which claims
    // nothing about where it came from.
    [InlineData("Vinaigrette Beet Potato Salad", "Eastern European")]
    [InlineData("Vinaigrette Beetroot Salad", "Eastern European")]
    [InlineData("Köttbullar", "Swedish")]
    [InlineData("Svenska Köttbullar with Lingonberry", "Swedish")]
    [InlineData("Roasted Beet Salad with Mustard Vinaigrette", null)]
    [InlineData("Simple Green Salad with Vinaigrette", null)]
    public void A_new_alias_only_claims_a_kitchen_when_it_names_the_dish(string title, string? expected)
    {
        Assert.Equal(expected, CuisineDishes.FromDishName(title));
    }

    [Fact]
    public void A_quality_floor_swap_may_replace_a_dinner_with_the_same_kind_of_dinner()
    {
        // Swapping a weak gratin for a strong one changes nothing about how many dinners the batch holds,
        // and refusing it would block the improvement the floor exists to make.
        string[] batch = ["Potato Gratin", "Beef Bourguignon", "Coq au Vin", "Ratatouille"];

        Assert.True(DishFamily.KeepsBatchAsDiverse(batch, 0, "Dauphinoise Gratin"));
    }

    [Fact]
    public void A_quality_floor_swap_may_not_put_a_second_helping_of_one_dinner_in_the_batch()
    {
        // The bug the client found: a French basket came back with two gratins after the diversity rule
        // was in place, because the replacement excused the candidate's family whenever the result being
        // displaced was something else. Here the gratin would displace the ratatouille, leaving two
        // gratins and three dinners where there were four.
        string[] batch = ["Potato Gratin", "Beef Bourguignon", "Coq au Vin", "Ratatouille"];

        Assert.False(DishFamily.KeepsBatchAsDiverse(batch, 3, "Dauphinoise Gratin"));
    }

    [Fact]
    public void The_clients_batch_holds_two_dinners_not_four()
    {
        string[] batch =
        [
            "Ground Beef Quesadillas",
            "Spiced BBQ Beef Quesadillas Rapidas",
            "Sheet Pan Steak Fajitas with Chuck Roast",
            "Beef Fajitas",
        ];

        Assert.Equal(2, DishFamily.DistinctFamilies(batch));
    }

    [Fact]
    public void A_cooking_method_does_not_make_a_second_family()
    {
        // The exact pair the client objected to. Both are quesadillas; one publisher mentions a barbecue.
        Assert.Equal(
            DishFamily.Of("Ground Beef Quesadillas"),
            DishFamily.Of("Spiced BBQ Beef Quesadillas Rapidas"));

        Assert.True(DishFamily.AlreadyRepresented(
            "Spiced BBQ Beef Quesadillas Rapidas",
            ["Ground Beef Quesadillas"]));
    }

    [Fact]
    public void Different_dishes_from_one_kitchen_stay_different_families()
    {
        // The rule has to leave real variety alone, or a Mexican basket can only ever return one result.
        var families = new[]
        {
            DishFamily.Of("Ground Beef Quesadillas"),
            DishFamily.Of("Beef Fajitas"),
            DishFamily.Of("Slow Cooker Beef Tacos"),
            DishFamily.Of("Cheesy Beef Enchiladas"),
        };

        Assert.Equal(4, families.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(4, DishFamily.DistinctFamilies(new[]
        {
            "Ground Beef Quesadillas", "Beef Fajitas", "Slow Cooker Beef Tacos", "Cheesy Beef Enchiladas",
        }));
    }

    [Fact]
    public void Two_spellings_of_one_dinner_are_one_family()
    {
        // No stemmer brings these together: they differ before any suffix. A measured Italian basket
        // returned both.
        Assert.Equal(DishFamily.Of("Cheesy Lasagna"), DishFamily.Of("Classic lasagne"));
        Assert.Equal(1, DishFamily.DistinctFamilies(new[] { "Cheesy Lasagna", "Classic lasagne" }));
    }

    [Fact]
    public void A_title_the_table_does_not_know_still_has_a_family_when_it_names_one()
    {
        // The table holds no "beef and ale stew", but the title says plainly what kind of dinner it is.
        Assert.Equal("stew", DishFamily.Of("Grandma's Beef and Ale Stew"));
        Assert.Equal("soup", DishFamily.Of("Hearty Beef Broth"));
        Assert.Equal("soup", DishFamily.Of("Spiced Carrot Soup"));
    }

    [Fact]
    public void Two_puttanescas_are_one_dinner_however_long_the_second_title_is()
    {
        // From the measured Italian basket on 26 November 2026: "Roasted Tomato Puttanesca" came back
        // beside "Pasta Puttanesca Bake with Plant-Based Mozzarella and Garlic Ciabatta". One of them is
        // worth a slot.
        Assert.Equal(
            DishFamily.Of("Roasted Tomato Puttanesca"),
            DishFamily.Of("Pasta Puttanesca Bake with Plant-Based Mozzarella and Garlic Ciabatta"));
        Assert.True(DishFamily.AlreadyRepresented(
            "Pasta Puttanesca Bake with Plant-Based Mozzarella and Garlic Ciabatta",
            ["Roasted Tomato Puttanesca"]));
    }

    [Fact]
    public void Two_dals_in_one_batch_are_one_dinner()
    {
        // From the measured Indian basket on 26 November 2026, which returned four write-ups of dal.
        Assert.Equal("dal", DishFamily.Of("Red Lentil Dal"));
        Assert.Equal("dal", DishFamily.Of("Tomato Garlic Dal"));
        Assert.True(DishFamily.AlreadyRepresented("Tomato Garlic Dal", ["Red Lentil Dal"]));
    }

    [Fact]
    public void Every_spelling_of_one_dinner_is_one_family()
    {
        // Measured on 26 November 2026: an Indian basket returned three write-ups of dal in four results,
        // because two of them spelled it "dahl" and the table did not know that spelling. The diversity
        // rule can only be as good as the table's idea of what one dish is.
        Assert.Equal("dal", DishFamily.Of("Quick and Easy Tomato Dal"));
        Assert.Equal("dal", DishFamily.Of("The Best Red Lentil Dahl"));
        Assert.Equal("dal", DishFamily.Of("Creamy Dhal with Spinach"));
        Assert.Equal(1, DishFamily.DistinctFamilies(new[]
        {
            "Quick and Easy Tomato Dal", "The Best Red Lentil Dahl", "Creamy Dhal with Spinach",
        }));
    }

    [Fact]
    public void A_title_that_names_nothing_is_never_constrained()
    {
        // Absence of evidence is not evidence. Guessing here would cost real variety to remove imagined
        // duplication, which is the failure the client's earlier brief warned against.
        Assert.Null(DishFamily.Of("Grandma's Weeknight Skillet"));
        Assert.Null(DishFamily.Of("Beef Brisket"));
        Assert.Null(DishFamily.Of(null));
        Assert.False(DishFamily.AlreadyRepresented(
            "Grandma's Weeknight Skillet",
            ["Another Weeknight Skillet"]));
    }

    [Fact]
    public void Unknown_families_each_count_as_their_own_dinner()
    {
        // Two titles that say nothing identifying are not evidence of one dinner, so neither is folded
        // into the other.
        Assert.Equal(2, DishFamily.DistinctFamilies(new[] { "Beef Brisket", "Grandma's Skillet Supper" }));
    }

    /// <summary>
    /// Every batch the seventeen benchmark baskets returned on 26 November 2026, as titles. Kept because
    /// the client's objection was not about one basket: it was that four results are described as four
    /// dinners when they are not, and this is the evidence for how often that happened.
    /// </summary>
    private static readonly string[][] BatchesOn26November =
    [
        ["Ground Beef Quesadillas", "Sheet Pan Steak Fajitas with Chuck Roast",
         "Spiced BBQ Beef Quesadillas Rapidas", "Sheet Pan Steak Fajitas"],
        ["Tomato-Basil Pasta with Fresh Mozzarella", "Chicken Rice with Tomato, Basil and Mozzarella",
         "Classic lasagne", "Pasta Puttanesca Bake with Plant-Based Mozzarella"],
        ["Masoor Dal (Spiced Red Lentils)", "Red Lentil Dahl",
         "Dahl with Roasted Tomatoes", "Tomato Garlic Dal"],
        ["Shrimp Pad See Ew", "Easy Pad Thai", "Thai Coconut Curry Shrimp", "Thai Basil Shrimp"],
        ["Simple Veggie Bibimbap", "Authentic Japchae Recipe: Korean Glass Noodles",
         "Bulgogi Beef Bibimbap and Fried Egg", "Spiced spinach eggs"],
        ["Sanshoku-don (Three-Color Rice Bowls)", "Build Your Own: Crispy Chicken Katsu Donburi",
         "Express Teriyaki Chicken Donburi Bowl", "Oyako Don"],
        ["Pork Fried Rice", "Pepper Fried Rice", "Easy Char Siu (Chinese BBQ Pork)",
         "Dad's Sweet and Sour Pork"],
        ["Tartiflette Recipe", "Steak Frites Recipe", "Double Potato Gratin with Apples and Onion",
         "Creamy Beef-and-Potato Gratin with Alfredo"],
        ["Traditional Lancashire Hotpot with Lamb", "Lighter lamb hotpot",
         "Tender Lamb Shepherd's Pie", "Lancashire Hot Pot (Using Leftover Lamb)"],
        ["Easy Lamb and Aubergine Tagine", "Moussaka", "Imam bayildi - Turkish stuffed aubergines",
         "Imam Bayildi, Turkish stuffed eggplant"],
        ["Roasted Garlic Hummus Recipe", "Balilah (Warm Chickpeas With Lemon and Olive Oil)",
         "Falafel Salad with Lemon Garlic Dressing", "Lemon Garlic Hummus"],
        ["One Pot Jamaican Jerk Chicken, Rice and Beans", "Simple Chicken Pelau",
         "Mexican Chicken and Rice with Black Beans", "Chicken with rice & peas"],
        ["Jollof Inspired Rice and Chicken Breast", "Jollof Rice and Chicken (One Pot)",
         "One-Pan Spicy Tomato Rice and Chicken", "Chicken Stew (African-Style)"],
        ["Vinaigrette Beet Potato Salad Recipe", "Vinegret Beet Salad",
         "Ukrainian borscht with caraway dumplings", "Borscht Recipe"],
        ["Pytt i Panna - Swedish Hash", "Pork Meatballs in Creamy Sauce",
         "Swedish Meatballs (Kottbullar)", "Raggmunk med flask - Potato Pancakes"],
        ["The Simplest Puttanesca Sauce", "Jammy Roasted Tomato Puttanesca",
         "Classic Beef Ragu Sauce", "One Pot Lasagna"],
        ["Nopales", "Easy High-Protein Peanut Gochujang Noodles",
         "Red-red stew with spiced plantain", "Skillet Fried Plantains"],
    ];

    [Fact]
    public void The_batches_the_client_was_shown_repeated_a_dinner_more_often_than_not()
    {
        // Eleven of the seventeen, by this rule's own reckoning. Two quesadillas and two fajitas was the
        // batch the client happened to look at; two Lancashire hotpots, two borschts, two fried rices,
        // two hummus, two imam bayildis, two puttanescas, two bibimbaps and four dals were in the same
        // run.
        //
        // It counted nine when this rule was first written, and the two it has since gained are the two
        // gaps that round reported and this one closed: the British basket's "lighter lamb hotpot" beside
        // a Lancashire hotpot, which the table used to key to two different dishes, and the Swedish
        // basket's pork meatballs beside Swedish meatballs. Both were repeats a diner would name as
        // repeats, and the fix was in the table rather than in the rule -- see CuisineDishes.Dish.Form.
        //
        // One known gap is left, and it is the same shape: "Vinaigrette Beet Potato Salad" beside
        // "Vinegret Beet Salad" is now caught by the salad form, but a dish the table does not hold at
        // all and whose title names no kind of dinner still has no family and is never constrained.
        var repeating = BatchesOn26November
            .Count(batch => DishFamily.DistinctFamilies(batch) < batch.Length);

        Assert.Equal(11, repeating);
    }

    [Fact]
    public void Ranking_puts_a_different_dinner_ahead_of_a_second_helping_of_the_same_one()
    {
        var service = new RecipeRankingService(new IngredientNormalizer());
        var pantry = new[]
        {
            new IngredientInput("beef", "500 g"),
            new IngredientInput("tortilla", "8"),
            new IngredientInput("bell pepper", "2"),
        };

        // Two quesadillas and one fajita, with the quesadillas scoring highest on ingredients. Nothing is
        // dropped; the fajita simply comes before the second quesadilla.
        var recipes = new[]
        {
            Recipe("Ground Beef Quesadillas", "beef", "tortilla", "bell pepper"),
            Recipe("Spiced BBQ Beef Quesadillas", "beef", "tortilla", "bell pepper"),
            Recipe("Beef Fajitas", "beef", "tortilla", "bell pepper", "lime"),
        };

        var ranked = service.Rank(recipes, pantry, wantedCount: 3);

        Assert.Equal(3, ranked.Count);
        Assert.Equal(2, DishFamily.DistinctFamilies(ranked.Take(2).Select(recipe => recipe.Title)));
        Assert.Equal("Beef Fajitas", ranked[1].Title);
    }

    [Fact]
    public void Nothing_is_dropped_when_every_result_is_the_same_dinner()
    {
        // Three dinners is a worse answer to the customer than two quesadillas, so the constraint
        // relaxes rather than shortening the batch.
        var service = new RecipeRankingService(new IngredientNormalizer());
        var recipes = new[]
        {
            Recipe("Ground Beef Quesadillas", "beef", "tortilla"),
            Recipe("Spiced BBQ Beef Quesadillas", "beef", "tortilla"),
            Recipe("Cheesy Beef Quesadillas", "beef", "tortilla"),
            Recipe("Easy Beef Quesadillas", "beef", "tortilla"),
        };

        var ranked = service.Rank(
            recipes,
            [new IngredientInput("beef", "500 g"), new IngredientInput("tortilla", "8")],
            wantedCount: 4);

        Assert.Equal(4, ranked.Count);
    }

    private static RecipeSuggestion Recipe(string title, params string[] ingredients) => new(
        Guid.NewGuid(),
        title,
        "A provider recipe.",
        30,
        "Easy",
        "Mexican",
        2,
        0,
        ["Dinner"],
        ingredients.Select(name => new RecipeIngredient("as needed", name)).ToList(),
        [],
        "coral",
        SourceName: "Publisher",
        SourceUrl: "https://publisher.example.test/recipe");

    [Fact]
    public void A_panini_and_a_sandwich_are_one_dinner()
    {
        // Same batch, same dinner: a chicken panini beside a chicken sandwich is one thing to eat twice.
        Assert.Equal("sandwich", DishFamily.Of("Caprese Panini with Mozzarella"));
        Assert.Equal("sandwich", DishFamily.Of("Grilled Chicken Sandwich"));
        Assert.True(DishFamily.AlreadyRepresented("Chicken Panini", ["Grilled Chicken Sandwich"]));

        // And bruschetta is not, so the batch can still hold both.
        Assert.False(DishFamily.AlreadyRepresented("Tomato Bruschetta", ["Grilled Chicken Sandwich"]));
    }
}
