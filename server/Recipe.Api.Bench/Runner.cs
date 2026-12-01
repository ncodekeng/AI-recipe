using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Drives one basket and judges the answer independently.
///
/// Independently matters: the production classifiers are what is under test, so a run that asked
/// MealTypeFit whether MealTypeFit was right would always say yes. Cooking time is recomputed from the
/// publisher's own minutes, diet and allergens from this file's own word lists, and dish form from the
/// title and the publisher's category. A disagreement with the server is a finding, not a bug in the test.
/// </summary>
internal static class Runner
{
    private static readonly string[] MeatWords =
    [
        "beef", "pork", "lamb", "chicken", "turkey", "duck", "bacon", "ham", "sausage", "steak",
        "sirloin", "rump", "ribeye", "brisket", "mince", "veal", "venison", "chorizo", "salami",
        "pancetta", "prosciutto", "anchovy", "tuna", "salmon", "prawn", "shrimp", "fish", "gelatin",
    ];

    private static readonly string[] AnimalWords =
        [.. MeatWords, "milk", "butter", "cheese", "cream", "egg", "honey", "yoghurt", "yogurt"];

    private static readonly string[] GlutenWords =
        ["wheat", "flour", "bread", "breadcrumb", "pasta", "couscous", "semolina", "barley", "rye", "spelt"];

    private static readonly string[] PeanutWords = ["peanut", "groundnut"];

    public static async Task<BasketResult> RunAsync(HttpClient http, string baseUrl, Basket basket, int attempt)
    {
        var result = new BasketResult { Id = basket.Id, Attempt = attempt, Request = basket.Request };
        var payload = BuildPayload(basket.Request);

        var clock = Stopwatch.StartNew();
        HttpResponseMessage response;
        string body;
        try
        {
            response = await http.PostAsync(
                $"{baseUrl}/api/recipes/generate",
                new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
            body = await response.Content.ReadAsStringAsync();
        }
        catch (Exception failure)
        {
            result.LatencyMs = clock.ElapsedMilliseconds;
            result.Error = failure.Message;
            result.FailureKind = "transport";
            result.Violations.Add($"request failed: {failure.Message}");
            return result;
        }

        clock.Stop();
        result.LatencyMs = clock.ElapsedMilliseconds;
        result.Status = (int)response.StatusCode;

        var json = JsonNode.Parse(body)?.AsObject();
        var recipes = json?["recipes"]?.AsArray();

        if (recipes is null || recipes.Count == 0)
        {
            result.Error = json?["detail"]?.GetValue<string>() ?? json?["notice"]?.GetValue<string>() ?? body[..Math.Min(200, body.Length)];
            // An empty batch is a legitimate answer for a case that only judges the filters.
            var judgesDish = basket.Expected["preferredTopDishFamily"] is not null &&
                             (basket.Expected["outcome"]?.GetValue<string>() ?? "results") == "results";
            if (judgesDish)
            {
                result.FailureKind = "discovery";
                result.Violations.Add($"no results: {result.Error}");
            }

            return result;
        }

        foreach (var entry in recipes)
        {
            var o = entry!.AsObject();
            result.Recipes.Add(new RecipeRow
            {
                Title = o["title"]?.GetValue<string>() ?? "",
                Url = o["sourceUrl"]?.GetValue<string>(),
                Cuisine = o["cuisine"]?.GetValue<string>(),
                CuisineStanding = o["cuisineStandingLabel"]?.GetValue<string>(),
                PublisherCategory = o["publisherCategory"]?.GetValue<string>(),
                CookingMinutes = o["cookingMinutes"]?.GetValue<int>() ?? 0,
                PrepMinutes = o["prepMinutes"]?.GetValue<int?>(),
                CookMinutes = o["cookMinutes"]?.GetValue<int?>(),
                IngredientMatch = o["ingredientMatch"]?.GetValue<int>() ?? 0,
                Ingredients = (o["ingredients"]?.AsArray() ?? [])
                    .Select(i => i?["name"]?.GetValue<string>() ?? "")
                    .Where(name => name.Length > 0)
                    .ToList(),
            });
        }

        Judge(basket, result);
        return result;
    }

    private static void Judge(Basket basket, BasketResult result)
    {
        var request = basket.Request;
        var limit = request["maxCookingMinutes"]?.GetValue<int>() ?? 0;
        var mealType = request["mealType"]?.GetValue<string>() ?? "";
        var cuisine = request["cuisinePreference"]?.GetValue<string>() ?? "";
        var diet = request["dietaryPreference"]?.GetValue<string>() ?? "Anything";
        var allergens = (request["allergens"]?.AsArray() ?? []).Select(a => a!.GetValue<string>()).ToList();
        var instructions = request["customInstructions"]?.GetValue<string>() ?? "";

        foreach (var recipe in result.Recipes)
        {
            var haystack = string.Join(" ", recipe.Ingredients.Append(recipe.Title)).ToLowerInvariant();

            // Cooking time, recomputed from the publisher's own figures.
            if (limit > 0)
            {
                var total = recipe.CookingMinutes > 0
                    ? recipe.CookingMinutes
                    : recipe.PrepMinutes is > 0 && recipe.CookMinutes is > 0
                        ? recipe.PrepMinutes.Value + recipe.CookMinutes.Value
                        : 0;
                if (total <= 0)
                {
                    Fail(result, "validation", $"'{recipe.Title}' states no total time under a {limit} minute limit");
                }
                else if (total > limit)
                {
                    Fail(result, "validation", $"'{recipe.Title}' takes {total} min, over the {limit} minute limit");
                }
            }

            // Diet and allergens, from this runner's own lists rather than the server's.
            if (diet.Equals("Vegetarian", StringComparison.OrdinalIgnoreCase) && !DeclaresFree(haystack, "meat"))
            {
                var hit = MeatWords.FirstOrDefault(w => Mentions(haystack, w));
                if (hit is not null) Fail(result, "validation", $"'{recipe.Title}' contains {hit} but Vegetarian was asked for");
            }

            if (diet.Equals("Vegan", StringComparison.OrdinalIgnoreCase))
            {
                var hit = AnimalWords.FirstOrDefault(w => Mentions(haystack, w));
                if (hit is not null) Fail(result, "validation", $"'{recipe.Title}' contains {hit} but Vegan was asked for");
            }

            foreach (var allergen in allergens)
            {
                var words = allergen.Equals("Gluten", StringComparison.OrdinalIgnoreCase) ? GlutenWords
                    : allergen.Equals("Peanuts", StringComparison.OrdinalIgnoreCase) ? PeanutWords
                    : [allergen.ToLowerInvariant()];
                var subject = allergen.Equals("Gluten", StringComparison.OrdinalIgnoreCase) ? "gluten" : allergen.ToLowerInvariant();
                if (DeclaresFree(haystack, subject))
                {
                    continue;
                }

                var hit = words.FirstOrDefault(w => Mentions(haystack, w));
                if (hit is not null) Fail(result, "validation", $"'{recipe.Title}' contains {hit}, declared allergen {allergen}");
            }

            // Dish form, read from the title and the publisher's category rather than from MealTypeFit.
            if (mealType is "Salad" or "Soup" or "Sandwich")
            {
                var form = mealType.ToLowerInvariant();
                var category = (recipe.PublisherCategory ?? "").ToLowerInvariant();
                var titled = recipe.Title.ToLowerInvariant();
                var head = titled.Contains(form, StringComparison.Ordinal) &&
                           !titled.Contains("with " + form, StringComparison.Ordinal) &&
                           !titled.Contains("served with", StringComparison.Ordinal);
                if (!head && !category.Contains(form, StringComparison.Ordinal))
                {
                    Fail(result, "validation", $"'{recipe.Title}' [{recipe.PublisherCategory}] is not evidently a {mealType}");
                }
            }

            if (cuisine.Length > 0 && recipe.CuisineStanding is { } standing &&
                standing.Contains("mismatch", StringComparison.OrdinalIgnoreCase))
            {
                Fail(result, "validation", $"'{recipe.Title}' is a confirmed {cuisine} mismatch");
            }

            // Custom instruction exclusions, read literally.
            foreach (var banned in ExcludedWords(instructions))
            {
                if (Mentions(recipe.Title.ToLowerInvariant(), banned))
                {
                    Fail(result, "validation", $"'{recipe.Title}' is the '{banned}' the instructions ruled out");
                }
            }

            foreach (var forbidden in (basket.Expected["mustNotReturn"]?.AsArray() ?? []))
            {
                var banned = forbidden!.GetValue<string>();
                if (recipe.Title.Equals(banned, StringComparison.OrdinalIgnoreCase))
                {
                    Fail(result, "ranking", $"returned '{banned}', which the fixture rules out");
                }
            }
        }

        // Where the expected dish landed.
        var families = (basket.Expected["acceptableTopDishFamilies"]?.AsArray() ?? [])
            .Select(f => f!.GetValue<string>().ToLowerInvariant())
            .ToList();
        if (families.Count > 0)
        {
            result.ExpectedPosition = result.Recipes.FindIndex(r =>
                families.Any(f => f.Split(' ').All(word => r.Title.ToLowerInvariant().Contains(word, StringComparison.Ordinal))));

            if (result.ExpectedPosition < 0)
            {
                Fail(result, "discovery", $"expected {families[0]}, got: {string.Join(" | ", result.Recipes.Select(r => r.Title))}");
            }
        }
    }

    private static void Fail(BasketResult result, string kind, string message)
    {
        if (result.FailureKind.Length == 0)
        {
            result.FailureKind = kind;
        }

        if (!result.Violations.Contains(message))
        {
            result.Violations.Add(message);
        }
    }

    private static bool Mentions(string haystack, string word) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            haystack, $@"\b{System.Text.RegularExpressions.Regex.Escape(word)}s?\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(250));

    private static bool DeclaresFree(string haystack, string subject) =>
        haystack.Contains($"{subject} free", StringComparison.OrdinalIgnoreCase) ||
        haystack.Contains($"{subject}-free", StringComparison.OrdinalIgnoreCase) ||
        haystack.Contains($"free from {subject}", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> ExcludedWords(string instructions)
    {
        var text = instructions.ToLowerInvariant();
        foreach (var marker in new[] { "not ", "no ", "without ", "instead of ", "rather than " })
        {
            var at = text.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) continue;
            var rest = text[(at + marker.Length)..].Split([' ', ',', '.'], StringSplitOptions.RemoveEmptyEntries);
            if (rest.Length > 0 && rest[0].Length > 3)
            {
                yield return rest[0].TrimEnd('s');
            }
        }
    }

    private static JsonObject BuildPayload(JsonObject request)
    {
        var ingredients = new JsonArray();
        foreach (var name in request["ingredients"]!.AsArray())
        {
            ingredients.Add(new JsonObject
            {
                ["name"] = name!.GetValue<string>(),
                ["quantity"] = "as available",
            });
        }

        return new JsonObject
        {
            ["ingredients"] = ingredients,
            ["allergens"] = (request["allergens"] ?? new JsonArray()).DeepClone(),
            ["avoidIngredients"] = new JsonArray(),
            ["dietaryPreference"] = request["dietaryPreference"]?.GetValue<string>() ?? "Anything",
            ["cuisinePreference"] = request["cuisinePreference"]?.GetValue<string>() ?? "",
            ["mealType"] = request["mealType"]?.GetValue<string>() ?? "",
            ["recipePreferences"] = (request["recipePreferences"] ?? new JsonArray()).DeepClone(),
            ["recentlyShownRecipeIds"] = new JsonArray(),
            ["mainIngredient"] = request["ingredients"]!.AsArray().FirstOrDefault()?.GetValue<string>() ?? "",
            ["customInstructions"] = request["customInstructions"]?.GetValue<string>() ?? "",
            ["maxCookingMinutes"] = request["maxCookingMinutes"]?.GetValue<int>() ?? 0,
            ["servings"] = 4,
            ["showPhotos"] = false,
            ["maxRecipes"] = request["maxRecipes"]?.GetValue<int>() ?? 4,
            ["onlyUseAvailableIngredients"] = request["onlyUseAvailableIngredients"]?.GetValue<bool>() ?? false,
        };
    }
}
