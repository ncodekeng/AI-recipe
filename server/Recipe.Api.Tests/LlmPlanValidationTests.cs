using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// What the planner's validator accepts, after the two corrections of 2 December 2026.
///
/// Measured over 38 baskets, the old validator had the sign wrong on a strict dish form. It rejected a
/// plan whose four queries were all salads -- "two queries were the same dinner: salad, salad, salad" --
/// and accepted a Salad plan whose second and third queries were a roast and a stew, because a roast and
/// a stew are different families. Compliance was punished and violation rewarded: 14 of the existing
/// prompt's 38 plans were discarded, and both of the strict-form plans that survived broke the filter.
///
/// So two rules changed. A meal type is now a constraint on every query, judged by the same MealTypeFit
/// the pages face. And for a strict form, diversity is no longer about dish families: four searches are
/// different when the dish, the ingredients or the strategy differ, and the same search reworded is not.
///
/// Zero Serper credits and no model call: Validate is a pure function over a plan.
/// </summary>
public sealed class LlmPlanValidationTests
{
    private static readonly IngredientNormalizer Normalizer = new();

    private static GenerateRecipesRequest Request(
        string cuisine = "French",
        string mealType = "Salad",
        params string[] ingredients) => new()
    {
        Ingredients = (ingredients.Length > 0 ? ingredients : ["Potatoes", "Green beans", "Eggs"])
            .Select(name => new IngredientInput(name, "as available"))
            .ToList(),
        MainIngredient = ingredients.FirstOrDefault() ?? "Potatoes",
        CuisinePreference = cuisine,
        MealType = mealType,
        DietaryPreference = "Anything",
        Servings = 4,
        MaxRecipes = 4,
    };

    private static PlannedQuery Q(string query, string intent, string concept, string family) =>
        new(query, intent, concept, family);

    private static string? Validate(GenerateRecipesRequest request, params PlannedQuery[] queries) =>
        LlmQueryPlanner.Validate(queries, request, 4, Normalizer);

    [Fact]
    public void Four_different_salads_are_a_valid_salad_plan()
    {
        // The plan the old rule threw away. Every query is a salad, which is what being asked for a salad
        // means, and the four searches are genuinely different: different dishes, different ingredients.
        var failure = Validate(
            Request(),
            Q("French salad with potatoes green beans and eggs", "basket", "french salad", "salad"),
            Q("Salade nicoise with potatoes green beans and eggs", "cuisine_dish", "salade nicoise", "salad"),
            Q("Salade lyonnaise with bacon and poached egg", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.Null(failure);
    }

    [Theory]
    [InlineData("Herb crusted rack of lamb", "rack of lamb", "roast")]
    [InlineData("Potato and green bean gratin with Dijon mustard", "potato gratin", "gratin")]
    [InlineData("French potato leek soup", "potato soup", "soup")]
    [InlineData("Rack of lamb served with a green salad", "rack of lamb", "roast")]
    [InlineData("Classic French vinaigrette dressing", "vinaigrette", "dressing")]
    public void A_query_that_is_not_the_asked_for_form_rejects_the_plan(string query, string concept, string family)
    {
        // Each of these was produced by a model for a Salad request and passed validation before. The
        // dressing is the case the fixtures call negative-salad-not-dressing: a part of a dish is not one.
        var failure = Validate(
            Request(),
            Q("French salad with potatoes green beans and eggs", "basket", "french salad", "salad"),
            Q("Salade nicoise with potatoes and green beans", "cuisine_dish", "salade nicoise", "salad"),
            Q(query, "alternative_dish", concept, family),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.NotNull(failure);
        Assert.Contains("did not target Salad", failure);
    }

    [Fact]
    public void A_declared_family_does_not_excuse_the_query_text()
    {
        // The model's own label is not evidence. This one calls itself a salad and searches for a roast.
        var failure = Validate(
            Request(),
            Q("French salad with potatoes green beans and eggs", "basket", "french salad", "salad"),
            Q("Roast rack of lamb with potatoes", "cuisine_dish", "roast lamb", "salad"),
            Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.NotNull(failure);
        Assert.Contains("did not target Salad", failure);
    }

    [Fact]
    public void A_dish_concept_that_contradicts_the_form_rejects_the_plan()
    {
        // The reverse direction: innocent-looking query text, and a concept that gives it away.
        var failure = Validate(
            Request(),
            Q("French potatoes green beans eggs", "basket", "potato gratin", "gratin"),
            Q("Salade nicoise with potatoes", "cuisine_dish", "salade nicoise", "salad"),
            Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.NotNull(failure);
        Assert.Contains("did not target Salad", failure);
    }

    [Fact]
    public void The_same_search_reworded_is_still_one_search()
    {
        var failure = Validate(
            Request(),
            Q("French potato salad with green beans and eggs", "basket", "potato salad", "salad"),
            Q("French potato salad with green beans and egg", "cuisine_dish", "potato salad", "salad"),
            Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.NotNull(failure);
        Assert.Contains("same words", failure);
    }

    [Fact]
    public void Listing_the_basket_and_naming_the_dish_are_two_searches()
    {
        // Found by the experiment, not by reasoning: these two share nine words in ten and are not the
        // same search. One asks for whatever matches the ingredients, the other asks for a nicoise.
        var failure = Validate(
            Request(),
            Q("French potato green bean tomato egg salad", "basket", "potato salad", "salad"),
            Q("French nicoise salad with potatoes green beans eggs tomatoes", "cuisine_dish", "salade nicoise", "salad"),
            Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));

        Assert.Null(failure);
    }

    [Fact]
    public void One_dish_reached_two_different_ways_is_allowed()
    {
        // Niçoise twice, deliberately: once as the whole basket typed out, once by its name. Different
        // strategies and different ingredient words, so these are two searches and will return different
        // pages. The brief asks for this to be eligible.
        var failure = Validate(
            Request(),
            Q("French salad potatoes green beans eggs tomatoes olives", "basket", "nicoise salad", "salad"),
            Q("Salade nicoise", "cuisine_dish", "salade nicoise", "salad"),
            Q("Salade lyonnaise with bacon and poached egg", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple green bean and tomato salad", "simple", "green bean salad", "salad"));

        Assert.Null(failure);
    }

    [Fact]
    public void An_occasion_is_still_judged_loosely()
    {
        // Dinner is an occasion, not a shape of dish. A publisher almost never states it, so a stew and a
        // traybake are perfectly good answers and the plan must survive.
        var failure = Validate(
            Request(cuisine: "French", mealType: "Dinner", ingredients: ["Chicken", "Onions", "Carrots"]),
            Q("French chicken with onions and carrots", "basket", "chicken casserole", "casserole"),
            Q("Coq au vin with chicken and onions", "cuisine_dish", "coq au vin", "braise"),
            Q("French chicken gratin with carrots", "alternative_dish", "chicken gratin", "gratin"),
            Q("Simple French roast chicken", "simple", "roast chicken", "roast"));

        Assert.Null(failure);
    }

    [Fact]
    public void An_unrestricted_meal_type_restricts_nothing()
    {
        var failure = Validate(
            Request(cuisine: "Italian", mealType: "", ingredients: ["Pasta", "Tomatoes", "Basil"]),
            Q("Italian pasta with tomatoes and basil", "basket", "pasta pomodoro", "pasta"),
            Q("Pasta alla norma with aubergine", "cuisine_dish", "pasta alla norma", "pasta bake"),
            Q("Minestrone soup with tomatoes", "alternative_dish", "minestrone", "soup"),
            Q("Simple tomato bruschetta", "simple", "bruschetta", "antipasto"));

        Assert.Null(failure);
    }

    [Fact]
    public void A_non_strict_plan_still_needs_different_dinners()
    {
        // Unchanged behaviour where no shape of dish was asked for: two queries for one family is one
        // dinner under two names, and still a rejection.
        var failure = Validate(
            Request(cuisine: "Mexican", mealType: "Dinner", ingredients: ["Beef", "Taco bread", "Peppers"]),
            Q("Mexican beef with tortillas and peppers", "basket", "beef tacos", "tacos"),
            Q("Beef tacos with peppers", "cuisine_dish", "tacos", "tacos"),
            Q("Ground beef tacos with tortillas", "alternative_dish", "tacos", "tacos"),
            Q("Simple beef quesadillas", "simple", "quesadillas", "quesadillas"));

        Assert.NotNull(failure);
        Assert.Contains("same dinner", failure);
    }

    [Fact]
    public void A_label_that_names_no_dish_is_not_a_dish_family()
    {
        // The plan the family rule threw away. Four different breakfasts -- eggs scrambled, a frittata, a
        // shakshuka, boiled eggs on toast -- all labelled "breakfast", because the model was asked for the
        // kind of dinner this is and answered with the occasion it had been given. Measured on 2 December
        // 2026, that one collision accounted for 13 of 31 rejections on the ordinary baskets.
        var failure = Validate(
            Request(cuisine: "Mediterranean", mealType: "Breakfast", ingredients: ["Eggs", "Spinach", "Feta"]),
            Q("Mediterranean breakfast with eggs spinach and feta", "basket", "scrambled eggs", "breakfast"),
            Q("Spinach and feta frittata", "cuisine_dish", "frittata", "breakfast"),
            Q("Shakshuka with eggs and feta", "alternative_dish", "shakshuka", "breakfast"),
            Q("Simple feta scrambled eggs", "simple", "scrambled eggs", "egg dish"));

        Assert.Null(failure);
    }

    [Theory]
    [InlineData("main course")]
    [InlineData("egg dish")]
    [InlineData("dinner")]
    [InlineData("dish")]
    public void A_generic_label_does_not_excuse_two_queries_for_one_dish(string label)
    {
        // The other direction, and the one that keeps the rule a rule. The label says nothing, so the
        // dish is read from the query and the concept -- and both of these are tacos.
        var failure = Validate(
            Request(cuisine: "Mexican", mealType: "Dinner", ingredients: ["Beef", "Taco bread", "Peppers"]),
            Q("Mexican beef with tortillas and peppers", "basket", "beef tacos", label),
            Q("Beef tacos with peppers and tortillas", "cuisine_dish", "tacos", label),
            Q("Mexican soft beef tacos", "alternative_dish", "soft tacos", label),
            Q("Simple Mexican beef and pepper burritos", "simple", "burritos", label));

        Assert.NotNull(failure);
        Assert.Contains("same dinner", failure);
    }

    [Fact]
    public void Where_nothing_names_a_dish_the_queries_must_still_be_different_searches()
    {
        // Neither the label nor the text names a dish the app knows, so there is no family to compare and
        // the pair falls through to the question that can still be answered: is this a second search?
        // Same dish words, same ingredients, same intent, so it is not.
        var failure = Validate(
            Request(cuisine: "", mealType: "Dinner", ingredients: ["Samphire", "Nopales", "Plantain"]),
            Q("Samphire nopales and plantain dinner", "basket", "samphire plate", "dinner"),
            Q("Nopales samphire and plantain supper", "alternative_dish", "samphire plate", "dinner"),
            Q("Samphire plantain and nopales dinner plate", "alternative_dish", "samphire plate", "dish"),
            Q("Simple grilled plantain", "simple", "grilled plantain", "dish"));

        Assert.NotNull(failure);
        Assert.Contains("same search", failure);
    }

    [Fact]
    public void The_checks_that_were_already_there_still_hold()
    {
        var request = Request(cuisine: "French", mealType: "Salad");

        // A different kitchen, named in a query.
        var intruder = Validate(
            request,
            Q("French salad with potatoes and green beans", "basket", "french salad", "salad"),
            Q("Thai green bean salad with peanuts", "cuisine_dish", "thai salad", "salad"),
            Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
            Q("Simple French green bean salad", "simple", "green bean salad", "salad"));
        Assert.Contains("Thai", intruder);

        // The wrong number of queries.
        Assert.Contains(
            "wanted 4",
            LlmQueryPlanner.Validate(
                [Q("French salad with potatoes", "basket", "french salad", "salad")],
                request,
                4,
                Normalizer));

        // A query with no dish named.
        Assert.Contains(
            "named no dish",
            Validate(
                request,
                Q("French salad with potatoes green beans and eggs", "basket", "french salad", "salad"),
                Q("Salade nicoise with potatoes", "cuisine_dish", string.Empty, "salad"),
                Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
                Q("Simple French green bean salad", "simple", "green bean salad", "salad")));

        // The same query text twice.
        Assert.Contains(
            "the same",
            Validate(
                request,
                Q("French salad with potatoes green beans and eggs", "basket", "french salad", "salad"),
                Q("Salade nicoise with potatoes", "cuisine_dish", "salade nicoise", "salad"),
                Q("Salade nicoise with potatoes", "alternative_dish", "salade nicoise", "salad"),
                Q("Simple French green bean salad", "simple", "green bean salad", "salad")));

        // A query too short to be a search.
        Assert.Contains(
            "empty or too long",
            Validate(
                request,
                Q("salad", "basket", "french salad", "salad"),
                Q("Salade nicoise with potatoes", "cuisine_dish", "salade nicoise", "salad"),
                Q("Salade lyonnaise with bacon", "alternative_dish", "salade lyonnaise", "salad"),
                Q("Simple French green bean salad", "simple", "green bean salad", "salad")));
    }
}
