using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Whether a recipe is the kitchen the customer chose, which ranking did not ask until now.
///
/// The client's Mexican test put "Indian Spiced Beef and Pepper Tacos" second, and a measured run on
/// 26 November 2026 put a page the publisher called American above one the publisher called Mexican.
/// Neither was a bug in the arithmetic: there was no cuisine term in it at all.
///
/// The standings were then reported back to the client as "Authentic" for 62 of 68 results, which claimed
/// more than the evidence supported: most of those were pages that stated no cuisine at all and merely
/// named a dish the table recognises. A publisher stating the cuisine and a dish name implying it are two
/// different strengths of evidence, and a page that says nothing identifying is a third thing again.
/// </summary>
public sealed class CuisineFitTests
{
    [Fact]
    public void The_clients_fusion_result_is_recognised_as_a_twist()
    {
        var verdict = CuisineFit.Assess("Mexican", "Mexican", "Indian Spiced Beef and Pepper Tacos");

        Assert.Equal(CuisineStanding.Fusion, verdict.Standing);
        Assert.Contains("Indian", verdict.Reason);
    }

    [Fact]
    public void A_confirmed_cuisine_outscores_the_twist_on_the_same_dish()
    {
        var confirmed = CuisineFit.Assess("Mexican", "Mexican", "Ground Beef Fajita Tacos");
        var fusion = CuisineFit.Assess("Mexican", "Mexican", "Indian Spiced Beef and Pepper Tacos");

        Assert.Equal(CuisineStanding.CuisineMatch, confirmed.Standing);
        Assert.True(confirmed.Score > fusion.Score);

        // The gap has to be worth enough of the formula to settle two recipes a couple of points apart on
        // ingredients, which is the case the client reported: 81% fusion above 79% authentic.
        Assert.True((confirmed.Score - fusion.Score) * 0.15d * 100d >= 5d);
    }

    [Fact]
    public void A_publisher_naming_another_kitchen_is_a_mismatch()
    {
        var verdict = CuisineFit.Assess("Mexican", "American", "Taco Beef with Bell Peppers");

        Assert.Equal(CuisineStanding.Mismatch, verdict.Standing);
        Assert.Contains("American", verdict.Reason);
    }

    [Fact]
    public void Only_a_stated_cuisine_counts_as_a_mismatch()
    {
        // What may be excluded from the results, and what may not. Unknown is the commonest standing on
        // the web; treating it as a mismatch would empty most baskets.
        Assert.True(CuisineFit.IsConfirmedMismatch(CuisineStanding.Mismatch));
        Assert.False(CuisineFit.IsConfirmedMismatch(CuisineStanding.Unknown));
        Assert.False(CuisineFit.IsConfirmedMismatch(CuisineStanding.InStyle));
        Assert.False(CuisineFit.IsConfirmedMismatch(CuisineStanding.CuisineMatch));
        Assert.False(CuisineFit.IsConfirmedMismatch(CuisineStanding.Fusion));
        Assert.False(CuisineFit.IsConfirmedMismatch(CuisineStanding.NotAsked));
    }

    [Fact]
    public void Silence_is_not_a_miss_but_it_is_not_a_style_either()
    {
        // Most publishers leave recipeCuisine empty. Counting that as a mismatch would bury most of the
        // web -- and counting it as a style claims a kitchen nobody checked, which is what the old
        // "InStyle" verdict did for every silent page.
        foreach (var silent in new[] { null, "", "   ", "Not stated", "Gluten Free", "Cheese Cuisine" })
        {
            var verdict = CuisineFit.Assess("Mexican", silent, "Beef and Pepper Skillet");

            Assert.Equal(CuisineStanding.Unknown, verdict.Standing);
            Assert.True(verdict.Score > CuisineFit.Assess("Mexican", "American", "Beef Stew").Score);
            Assert.True(verdict.Score < CuisineFit.Assess("Mexican", "Mexican", "Beef Tacos").Score);
        }
    }

    [Fact]
    public void The_three_standings_rank_in_order_of_their_evidence()
    {
        var stated = CuisineFit.Assess("Mexican", "Mexican", "Beef Quesadillas").Score;
        var dishOnly = CuisineFit.Assess("Mexican", null, "Beef Quesadillas").Score;
        var nothing = CuisineFit.Assess("Mexican", null, "Beef and Pepper Skillet").Score;

        Assert.True(stated > dishOnly);
        Assert.True(dishOnly > nothing);
    }

    [Fact]
    public void A_broader_label_from_the_publisher_still_counts()
    {
        Assert.Equal(CuisineStanding.CuisineMatch, CuisineFit.Assess("Korean", "Asian", "Bibimbap").Standing);
        Assert.Equal(CuisineStanding.CuisineMatch, CuisineFit.Assess("Ghanaian", "African", "Jollof Rice").Standing);
        Assert.Equal(CuisineStanding.CuisineMatch, CuisineFit.Assess("Italian", "European", "Lasagne").Standing);
    }

    [Fact]
    public void The_dish_itself_is_evidence_but_it_is_not_the_publishers_word()
    {
        // A page called "Vinegret" is an Eastern European dish whether or not it says so. What nobody has
        // done is confirm it, so it is in that style rather than a stated match -- which is the
        // distinction the client asked for, and the reason "Authentic" was the wrong word for it.
        var verdict = CuisineFit.Assess("Eastern European", null, "Russian Vinegret Salad");

        Assert.Equal(CuisineStanding.InStyle, verdict.Standing);
        Assert.True(verdict.Score < 1d);
        Assert.Contains("not stated", verdict.Reason);
    }

    [Fact]
    public void Asking_for_no_cuisine_judges_nothing()
    {
        foreach (var nothing in new[] { null, "", "Surprise Me" })
        {
            var verdict = CuisineFit.Assess(nothing, "Italian", "Cheesy Lasagna");

            Assert.Equal(CuisineStanding.NotAsked, verdict.Standing);
            Assert.Equal(1d, verdict.Score);
            Assert.Empty(verdict.Reason);
        }
    }

    [Fact]
    public void A_dish_from_another_kitchen_is_a_mismatch_even_with_a_silent_publisher()
    {
        var verdict = CuisineFit.Assess("Mexican", null, "Chicken Katsu Curry");

        Assert.Equal(CuisineStanding.Mismatch, verdict.Standing);
    }

    [Fact]
    public void Every_standing_has_a_word_the_customer_can_read()
    {
        Assert.Equal("Cuisine match", CuisineFit.Label(CuisineStanding.CuisineMatch));
        Assert.Equal("In style", CuisineFit.Label(CuisineStanding.InStyle));
        Assert.Equal("Cuisine not stated", CuisineFit.Label(CuisineStanding.Unknown));
        Assert.Equal("Fusion", CuisineFit.Label(CuisineStanding.Fusion));
        Assert.Equal("Different cuisine", CuisineFit.Label(CuisineStanding.Mismatch));

        // Nothing was asked, so there is nothing to say on the card.
        Assert.Empty(CuisineFit.Label(CuisineStanding.NotAsked));
    }
}
