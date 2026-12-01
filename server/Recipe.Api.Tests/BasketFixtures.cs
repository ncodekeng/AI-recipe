using System.Text.Json;
using System.Text.Json.Serialization;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The basket fixtures and what they mean, loaded once and shared by both runners.
///
/// Expectations are dish families rather than publisher titles, because a title is marketing: a publisher
/// writes "The Only Weeknight Beef Tacos You Need" and the family is "tacos". A case passes on the family,
/// so a perfectly good page does not fail the suite for its headline.
///
/// The point of the suite is not that four recipes came back. Four verified recipes that ignore the chosen
/// cuisine, meal type or intent are a failure, and a mandatory-filter violation fails a case whatever its
/// relevance.
/// </summary>
public static class BasketFixtures
{
    public sealed record BasketRequest
    {
        public List<string> Ingredients { get; init; } = [];
        public string CuisinePreference { get; init; } = string.Empty;
        public string MealType { get; init; } = string.Empty;
        public int MaxCookingMinutes { get; init; }
        public List<string> Allergens { get; init; } = [];
        public string DietaryPreference { get; init; } = "Anything";
        public List<string> RecipePreferences { get; init; } = [];
        public string CustomInstructions { get; init; } = string.Empty;
        public bool OnlyUseAvailableIngredients { get; init; }
        public int MaxRecipes { get; init; } = 4;
    }

    public sealed record BasketExpectation
    {
        /// <summary>"results" when a dish is expected, "anyResultOrNone" when only the filters are judged.</summary>
        public string Outcome { get; init; } = "results";

        public string? PreferredTopDishFamily { get; init; }

        public List<string> AcceptableTopDishFamilies { get; init; } = [];

        /// <summary>Dishes that are wrong answers rather than merely worse ones.</summary>
        public List<string> MustNotReturn { get; init; } = [];

        /// <summary>
        /// Dishes that may legitimately appear but must never be classified as the dish that was asked
        /// for. "Taco Stuffed Peppers" is a fair Mexican dinner and is not a taco.
        /// </summary>
        public List<string> MustNotBeCountedAs { get; init; } = [];
    }

    public sealed record Basket
    {
        public string Id { get; init; } = string.Empty;
        public string Difficulty { get; init; } = "basic";
        public string Group { get; init; } = "cuisine";
        public string? Tests { get; init; }
        public BasketRequest Request { get; init; } = new();
        public BasketExpectation Expected { get; init; } = new();

        public bool JudgesDish =>
            Expected.Outcome.Equals("results", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(Expected.PreferredTopDishFamily);
    }

    private sealed record FixtureFile
    {
        [JsonPropertyName("baskets")]
        public List<Basket> Baskets { get; init; } = [];
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static IReadOnlyList<Basket> All { get; } = Load();

    private static IReadOnlyList<Basket> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "plate-api-test-baskets.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Basket fixtures not found at {path}. They are copied by the csproj Content item.", path);
        }

        var file = JsonSerializer.Deserialize<FixtureFile>(File.ReadAllText(path), Options)
                   ?? throw new InvalidOperationException("Basket fixtures could not be read.");
        return file.Baskets;
    }

    public static IEnumerable<object[]> Group(string group) =>
        All.Where(basket => basket.Group.Equals(group, StringComparison.OrdinalIgnoreCase))
            .Select(basket => new object[] { basket.Id });

    public static IEnumerable<object[]> Difficulty(string difficulty) =>
        All.Where(basket => basket.Difficulty.Equals(difficulty, StringComparison.OrdinalIgnoreCase))
            .Select(basket => new object[] { basket.Id });

    public static IEnumerable<object[]> Ids() => All.Select(basket => new object[] { basket.Id });

    public static Basket ById(string id) =>
        All.FirstOrDefault(basket => basket.Id == id)
        ?? throw new KeyNotFoundException($"No basket fixture with id '{id}'.");

    /// <summary>Maps a fixture to the real API DTO, so the suite exercises the contract the app sends.</summary>
    public static GenerateRecipesRequest ToApiRequest(this Basket basket)
    {
        var request = basket.Request;
        return new GenerateRecipesRequest
        {
            Ingredients = request.Ingredients
                .Select(name => new IngredientInput(name, "as available"))
                .ToList(),
            Allergens = request.Allergens,
            AvoidIngredients = [],
            DietaryPreference = request.DietaryPreference,
            CuisinePreference = request.CuisinePreference,
            MealType = request.MealType,
            RecipePreferences = request.RecipePreferences,
            RecentlyShownRecipeIds = [],
            MainIngredient = request.Ingredients.FirstOrDefault() ?? string.Empty,
            CustomInstructions = request.CustomInstructions,
            MaxCookingMinutes = request.MaxCookingMinutes,
            Servings = 4,
            ShowPhotos = false,
            MaxRecipes = request.MaxRecipes,
            OnlyUseAvailableIngredients = request.OnlyUseAvailableIngredients,
        };
    }

    /// <summary>
    /// Whether a returned title answers the case. The dish family first, because that is what the
    /// expectation names; then the dish concept, which knows a fajita from a taco and so keeps a similarly
    /// named alternative from passing as the real thing.
    /// </summary>
    public static bool Answers(this BasketExpectation expectation, string? title)
    {
        var families = expectation.AcceptableTopDishFamilies.Count > 0
            ? expectation.AcceptableTopDishFamilies
            : expectation.PreferredTopDishFamily is null ? [] : [expectation.PreferredTopDishFamily];

        var family = DishFamily.Of(title);
        foreach (var wanted in families)
        {
            if (family is not null && family.Equals(DishFamily.Of(wanted), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (RecipeDishConcept.IsSameDish(title, wanted))
            {
                return true;
            }

            // The expectation is a family name rather than a dish, so a title containing it counts --
            // "French Potato Salad" answers "salad". Whole words only, so "pie" does not match "pierogi".
            var words = (title ?? string.Empty)
                .ToLowerInvariant()
                .Split([' ', ',', '-', '(', ')', '&'], StringSplitOptions.RemoveEmptyEntries);
            var wantedWords = wanted.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (wantedWords.Length > 0 && wantedWords.All(word => words.Contains(word)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A dish the case rules out, matched on identity rather than on the words in the title.</summary>
    public static string? Forbidden(this BasketExpectation expectation, string? title) =>
        expectation.MustNotReturn.FirstOrDefault(banned =>
            RecipeDishConcept.IsSameDish(title, banned) ||
            string.Equals(title?.Trim(), banned.Trim(), StringComparison.OrdinalIgnoreCase));
}
