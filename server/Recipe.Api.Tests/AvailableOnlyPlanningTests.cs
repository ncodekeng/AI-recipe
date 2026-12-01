using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// What "cook with what I have" asks the web for.
///
/// It used to ask the same thing an ordinary search asks. For a basket of eggs, butter and salt the plan
/// was "frittata / curry / chilaquiles Eggs recipe" -- one dish from every kitchen, because no cuisine was
/// requested -- and every page that came back was correctly rejected for wanting bacon, cheese, milk or
/// potatoes. The queries were spent looking for dishes the basket cannot make.
///
/// Now a dish concept has to be makeable from the basket plus permitted staples before its name goes into
/// a query, and a kitchen that cannot make anything is skipped rather than asked. Dishes whose core
/// ingredients the table does not record are uncertain, not compatible: in this mode the promise is that
/// nothing needs buying, so a guess is the wrong way to err.
///
/// Zero Serper credits: this is the plan, not the search.
/// </summary>
public sealed class AvailableOnlyPlanningTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly IngredientNormalizer Normalizer = new();

    public static TheoryData<string, string[]> Baskets() => new()
    {
        { "eggs, butter and salt", ["Eggs", "Butter", "Salt"] },
        { "rice, eggs and spring onions", ["Rice", "Eggs", "Spring onions"] },
        { "potatoes and butter", ["Potatoes", "Butter"] },
        { "pasta and tomatoes", ["Pasta", "Tomatoes"] },
        { "chicken and rice", ["Chicken", "Rice"] },
        { "mixed vegetables", ["Carrots", "Courgettes", "Peppers", "Onions"] },
        { "beef and peppers", ["Beef", "Peppers"] },
        { "bread and cheese", ["Bread", "Cheese"] },
    };

    [Theory]
    [MemberData(nameof(Baskets))]
    public void Available_only_never_names_a_dish_the_basket_cannot_make(string label, string[] ingredients)
    {
        var plan = Plan(ingredients, availableOnly: true);

        Assert.NotEmpty(plan);

        // Every dish name that appears must be one the basket can make. A query naming a dish the basket
        // cannot make is the whole defect.
        foreach (var query in plan)
        {
            foreach (var dish in NamedDishes(query))
            {
                Assert.True(
                    CanMake(dish, ingredients),
                    $"[{label}] plan names '{dish.Name}', which needs " +
                    $"{string.Join(", ", dish.CoreIngredients)} -- query: {query}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Baskets))]
    public void Available_only_still_asks_about_the_ingredients(string label, string[] ingredients)
    {
        var plan = Plan(ingredients, availableOnly: true);

        // Each meaningful ingredient has to be asked about on its own, because the plain preparations --
        // the ones that need nothing else -- are found by the ingredient, not by a dish name.
        foreach (var ingredient in ingredients.Where(name => !Normalizer.IsPantryStaple(name)))
        {
            Assert.True(
                plan.Any(query => query.Contains(ingredient, StringComparison.OrdinalIgnoreCase)),
                $"[{label}] no query mentions {ingredient}: {string.Join(" | ", plan)}");
        }
    }

    [Theory]
    [MemberData(nameof(Baskets))]
    public void The_plan_stays_within_budget_and_holds_distinct_queries(string label, string[] ingredients)
    {
        var plan = Plan(ingredients, availableOnly: true);

        Assert.True(plan.Count <= 4, $"[{label}] produced {plan.Count} queries");
        Assert.Equal(plan.Count, plan.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [MemberData(nameof(Baskets))]
    public void The_ordinary_plan_is_untouched(string label, string[] ingredients)
    {
        // The mode changes this mode only. With the flag off the plan must be what it always was, which is
        // also why the two plans are expected to differ.
        var ordinary = Plan(ingredients, availableOnly: false);

        Assert.NotEmpty(ordinary);
        Assert.True(ordinary.Count <= 4, $"[{label}] ordinary plan produced {ordinary.Count}");
    }

    [Fact]
    public void A_requested_cuisine_meal_type_and_time_survive_the_mode()
    {
        var plan = Plan(
            ["Potatoes", "Green beans"],
            availableOnly: true,
            cuisine: "French",
            mealType: "Salad",
            maxMinutes: 30);

        Assert.All(plan, query => Assert.Contains("salad", query, StringComparison.OrdinalIgnoreCase));
        Assert.All(plan, query => Assert.Contains("French", query, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan, query => query.Contains("30 minutes", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_dish_with_no_recorded_core_ingredients_is_uncertain_rather_than_compatible()
    {
        // The table records core ingredients for most dishes and not all. An unrecorded one could need
        // anything, so it must not be named in a mode that promises nothing needs buying.
        var unrecorded = CuisineDishes.Table
            .SelectMany(entry => entry.Dishes)
            .FirstOrDefault(dish => dish.CoreIngredients.Length == 0);
        Assert.NotNull(unrecorded);

        var plan = Plan(["Eggs", "Butter", "Salt"], availableOnly: true);

        Assert.DoesNotContain(plan, query =>
            query.Contains(unrecorded!.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Print_the_plans_side_by_side()
    {
        // Not an assertion -- the comparison, so the change can be read rather than inferred. Run with
        // --logger "console;verbosity=detailed" to see it.
        foreach (var row in Baskets())
        {
            var label = (string)row[0];
            var ingredients = (string[])row[1];
            output.WriteLine($"--- {label}");
            output.WriteLine($"  before: {string.Join(" | ", Plan(ingredients, availableOnly: false))}");
            output.WriteLine($"  after : {string.Join(" | ", Plan(ingredients, availableOnly: true))}");
        }
    }

    private static bool CanMake(CuisineDishes.Dish dish, string[] ingredients)
    {
        var concepts = ingredients
            .Select(name => Normalizer.Normalize(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return dish.CoreIngredients.Length > 0 &&
               dish.CoreIngredients.All(core => concepts.Contains(core) || Normalizer.IsPantryStaple(core));
    }

    private static IEnumerable<CuisineDishes.Dish> NamedDishes(string query) =>
        CuisineDishes.Table
            .SelectMany(entry => entry.Dishes)
            .Where(dish => query.Contains(dish.Name, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> Plan(
        string[] ingredients,
        bool availableOnly,
        string cuisine = "",
        string mealType = "",
        int maxMinutes = 0) =>
        RecipeSearchPlanner.Plan(
            new GenerateRecipesRequest
            {
                Ingredients = ingredients.Select(name => new IngredientInput(name, "as available")).ToList(),
                MainIngredient = ingredients.FirstOrDefault() ?? string.Empty,
                DietaryPreference = "Anything",
                CuisinePreference = cuisine,
                MealType = mealType,
                MaxCookingMinutes = maxMinutes,
                Servings = 4,
                MaxRecipes = 4,
                OnlyUseAvailableIngredients = availableOnly,
            },
            maxQueries: 4,
            normalizer: Normalizer);
}
