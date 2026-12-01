using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The basket fixtures run against a fixed candidate set, so the question is whether the pipeline picks the
/// right page out of a known field -- not whether the web happens to hold a good one today. Deterministic,
/// free, and safe to gate CI on. The live suite answers the other question.
///
/// Each case is handed the dish the basket should produce plus the decoys the fixture rules out, dressed in
/// the metadata that makes them wrong answers: a main course where a salad was asked for, a dressing where a
/// dish was. If the pipeline returns a decoy, or lets one in beside the right answer, the case fails.
///
/// The ingredient floor is lowered to zero for these, because a floor rejection would hide the thing under
/// test: a fixture is about cuisine, meal type and dish identity, and the floor has its own tests.
/// </summary>
public sealed class BasketOfflineTests
{
    [Theory]
    [MemberData(nameof(BasketFixtures.Ids), MemberType = typeof(BasketFixtures))]
    public async Task A_basket_returns_the_dish_it_should_and_none_it_should_not(string id)
    {
        var basket = BasketFixtures.ById(id);
        var request = basket.ToApiRequest();
        var pages = CandidatePages(basket);

        RecipeGenerationResponse response;
        try
        {
            response = await GoogleRecipeSearchClientTests.Run(
                pages.Keys,
                pages,
                request,
                minimumShownPercentage: 0,
                strongMatchPercentage: 0);
        }
        catch (RecipeSafetyException failure)
        {
            // An empty batch is raised rather than returned. For a case that only judges the filters that
            // is a legitimate outcome; for one that names a dish it is a failure, and the message says which
            // gate emptied it.
            Assert.False(
                basket.JudgesDish,
                $"[{id}] expected a {basket.Expected.PreferredTopDishFamily} but the batch came back empty: {failure.Message}");
            return;
        }

        var titles = response.Recipes.Select(recipe => recipe.Title).ToList();

        // 1. Nothing the fixture rules out, anywhere in the batch -- not merely out of first place.
        foreach (var title in titles)
        {
            // A title that answers the case cannot also be a wrong answer. RecipeDishConcept.IsSameDish
            // reads a taco recipe and a taco seasoning as one dish, which is right for deduplication and
            // wrong here, so the expectation is consulted first.
            if (basket.Expected.Answers(title))
            {
                continue;
            }

            var banned = basket.Expected.Forbidden(title);
            Assert.True(banned is null, $"[{id}] returned '{title}', which the fixture rules out as '{banned}'");
        }

        // 2. Every mandatory filter, on every recipe. A violation fails the case whatever the relevance.
        foreach (var recipe in response.Recipes)
        {
            AssertMandatoryFilters(id, basket, recipe);
        }

        // Allergens and dietary restrictions are enforced by the catalog's validator rather than the search
        // client, so they are asserted through the production component itself. Anything it drops was a
        // conflict, and a conflict fails the case however relevant the recipe was.
        if (request.Allergens.Count > 0 ||
            !request.DietaryPreference.Equals("Anything", StringComparison.OrdinalIgnoreCase))
        {
            var validated = new RecipeSafetyValidator(NullLogger<RecipeSafetyValidator>.Instance).Validate(response, request);
            Assert.True(
                validated.Recipes.Count == response.Recipes.Count,
                $"[{id}] the safety validator dropped " +
                $"{response.Recipes.Count - validated.Recipes.Count} of {response.Recipes.Count} recipes, so the " +
                $"search returned something that conflicts with {request.DietaryPreference} / " +
                $"{string.Join(", ", request.Allergens)}");
        }

        // A dish that is fair to return but must never be mistaken for the one that was asked for.
        foreach (var impostor in basket.Expected.MustNotBeCountedAs)
        {
            Assert.False(
                basket.Expected.Answers(impostor),
                $"[{id}] '{impostor}' is being counted as {basket.Expected.PreferredTopDishFamily}");
        }

        if (!basket.JudgesDish)
        {
            return;
        }

        // 3. The dish itself: first place, and failing that somewhere in the four.
        Assert.NotEmpty(titles);
        var position = titles.FindIndex(title => basket.Expected.Answers(title));
        Assert.True(
            position >= 0,
            $"[{id}] expected {basket.Expected.PreferredTopDishFamily} in the batch, got: {string.Join(" | ", titles)}");
        Assert.True(
            position == 0,
            $"[{id}] expected {basket.Expected.PreferredTopDishFamily} first, found it at {position + 1} of {titles.Count}: {string.Join(" | ", titles)}");
    }

    private static void AssertMandatoryFilters(string id, BasketFixtures.Basket basket, RecipeSuggestion recipe)
    {
        var request = basket.Request;

        if (request.MaxCookingMinutes > 0)
        {
            var timing = CookingTimeRules.Assess(request.MaxCookingMinutes, recipe);
            Assert.True(
                timing.Accepted,
                $"[{id}] '{recipe.Title}' breaks the {request.MaxCookingMinutes} minute limit: {timing.Reason}");
        }

        if (!string.IsNullOrWhiteSpace(request.MealType))
        {
            var fit = MealTypeFit.Assess(request.MealType, recipe.PublisherCategory, recipe.Title);
            Assert.True(
                fit.Accepted,
                $"[{id}] '{recipe.Title}' is not a {request.MealType}: {fit.Reason}");
        }

        if (!string.IsNullOrWhiteSpace(request.CuisinePreference))
        {
            var standing = CuisineFit.Assess(request.CuisinePreference, recipe.Cuisine, recipe.Title).Standing;
            Assert.False(
                CuisineFit.IsConfirmedMismatch(standing),
                $"[{id}] '{recipe.Title}' is from another kitchen than {request.CuisinePreference}");
        }


    }

    /// <summary>
    /// The field each case is judged against: the dish it should find, the decoys it must turn down, and one
    /// unrelated page so a batch is never filled purely because there was nothing else.
    /// </summary>
    private static Dictionary<string, string> CandidatePages(BasketFixtures.Basket basket)
    {
        var pages = new Dictionary<string, string>();
        var request = basket.Request;
        var minutes = request.MaxCookingMinutes > 0 ? Math.Max(10, request.MaxCookingMinutes - 5) : 35;
        var time = $"PT{minutes}M";

        if (basket.JudgesDish)
        {
            pages[$"https://expected.test/{basket.Id}"] = GoogleRecipeSearchClientTests.RecipePage(
                Headline(basket),
                request.Ingredients,
                totalTime: time,
                cuisine: string.IsNullOrWhiteSpace(request.CuisinePreference) ? null : request.CuisinePreference,
                category: CategoryFor(request.MealType));
        }

        var index = 0;
        foreach (var banned in basket.Expected.MustNotReturn)
        {
            pages[$"https://decoy{index++}.test/page"] = GoogleRecipeSearchClientTests.RecipePage(
                banned,
                DecoyIngredients(banned),
                totalTime: time,
                cuisine: string.IsNullOrWhiteSpace(request.CuisinePreference) ? null : request.CuisinePreference,
                category: DecoyCategory(banned));
        }

        pages["https://unrelated.test/page"] = GoogleRecipeSearchClientTests.RecipePage(
            "Plain Boiled Water",
            ["water"],
            totalTime: time);

        return pages;
    }

    /// <summary>
    /// A decoy's own ingredients, read from its own name, never the customer's basket.
    ///
    /// Handing every decoy the basket made them artificially perfect: the brisket case's "Beef Mince
    /// Chilli" page listed beef brisket, so the one thing that case exists to test -- that a cut is not
    /// interchangeable with mince -- could not be tested at all. A chilli page says chilli and mince.
    /// </summary>
    private static string[] DecoyIngredients(string banned)
    {
        var words = banned
            .ToLowerInvariant()
            .Split([' ', ',', '-', '&', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length > 2 && !Filler.Contains(word))
            .ToArray();

        return [.. words, "onions", "olive oil", "salt"];
    }

    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "with", "for", "next", "level", "classic", "creamy", "easy", "best",
    };

    /// <summary>A publisher's headline for the expected dish, so no case passes by matching its own words.</summary>
    private static string Headline(BasketFixtures.Basket basket)
    {
        var family = basket.Expected.PreferredTopDishFamily ?? "dinner";
        var cuisine = basket.Request.CuisinePreference;
        return string.IsNullOrWhiteSpace(cuisine)
            ? $"Proper {family} for a weeknight"
            : $"Proper {cuisine} {family} for a weeknight";
    }

    private static string CategoryFor(string mealType) => mealType switch
    {
        "" or "Any" => "Main course",
        _ => $"Main course; {mealType}",
    };

    private static string DecoyCategory(string banned)
    {
        var lower = banned.ToLowerInvariant();
        if (lower.Contains("dressing") || lower.Contains("vinaigrette") || lower.Contains("seasoning"))
        {
            return "Dressing";
        }

        return "Main course";
    }
}
