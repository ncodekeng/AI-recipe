using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// "Fajitas, not tacos" returned tacos, because the customer's words reached the search only as text
/// appended to the query and Google is not bound by them.
///
/// The line drawn here matters as much as the fix: a phrase is enforced only when the thing it rules out
/// names a dish this codebase already recognises. Everything else stays a search hint, which is what it
/// always was. These tests pin both halves, so nobody later reads the feature as "custom instructions are
/// honoured" in general -- they are not, and cannot be without a model.
/// </summary>
public sealed class CustomInstructionRulesTests
{
    [Theory]
    [InlineData("Fajitas, not tacos", "Crispy Beef Tacos")]
    [InlineData("fajitas instead of tacos", "Crispy Beef Tacos")]
    [InlineData("I want fajitas rather than tacos", "Crispy Beef Tacos")]
    [InlineData("no soup please", "Hearty Tomato Soup")]
    [InlineData("avoid curry", "Chicken Katsu Curry")]
    public void An_unambiguous_exclusion_is_enforced(string instructions, string ruledOutDish)
    {
        // Asserted through the behaviour rather than the family label, because the label comes from the
        // culinary table for a dish it knows and from the form word otherwise -- "tacos" and "taco" are
        // the same family under two spellings, and a test should not care which one it got.
        var excluded = CustomInstructionRules.ExcludedDishFamilies(instructions);

        Assert.NotEmpty(excluded);
        Assert.True(
            CustomInstructionRules.IsExcluded(ruledOutDish, excluded),
            $"'{instructions}' should rule out '{ruledOutDish}', excluded: {string.Join(", ", excluded)}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("something warming for a cold night")]
    [InlineData("not too spicy")]
    [InlineData("nothing fancy")]
    [InlineData("no faff")]
    [InlineData("make it quick")]
    public void A_preference_is_not_turned_into_a_constraint(string instructions)
    {
        // These name no dish, so there is nothing to enforce. Pretending otherwise would start silently
        // emptying batches over words like "nothing".
        Assert.Empty(CustomInstructionRules.ExcludedDishFamilies(instructions));
    }

    [Fact]
    public void A_marker_inside_a_word_is_not_a_marker()
    {
        Assert.Empty(CustomInstructionRules.ExcludedDishFamilies("notable tacos"));
        Assert.Empty(CustomInstructionRules.ExcludedDishFamilies("nothing"));
    }

    [Fact]
    public void A_ruled_out_dish_is_recognised_whatever_the_publisher_called_it()
    {
        var excluded = CustomInstructionRules.ExcludedDishFamilies("Fajitas, not tacos");

        Assert.True(CustomInstructionRules.IsExcluded("The Only Weeknight Beef Tacos You Need", excluded));
        Assert.True(CustomInstructionRules.IsExcluded("Crispy Chicken Tacos", excluded));
    }

    [Fact]
    public void The_dish_the_customer_asked_for_is_not_excluded()
    {
        var excluded = CustomInstructionRules.ExcludedDishFamilies("Fajitas, not tacos");

        Assert.False(CustomInstructionRules.IsExcluded("Sizzling Beef Fajitas", excluded));
    }

    [Fact]
    public void A_dish_that_merely_tastes_of_the_excluded_one_is_not_excluded()
    {
        // "Taco Stuffed Peppers" is stuffed peppers. Ruling out tacos should not rule out a pepper.
        var excluded = CustomInstructionRules.ExcludedDishFamilies("not tacos");

        Assert.False(CustomInstructionRules.IsExcluded("Taco Stuffed Peppers", excluded));
    }

    [Fact]
    public void Nothing_is_excluded_when_nothing_was_said()
    {
        Assert.False(CustomInstructionRules.IsExcluded("Beef Tacos", []));
    }
}
