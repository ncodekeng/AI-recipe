using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Asking a model what to search for, under investigation against the deterministic planner.
///
/// The properties that have to hold whatever the benchmark concludes: allergies never reach a search box, a
/// model that cannot answer costs nobody a search, and nothing but search text comes back -- no recipe, no
/// URL, no browsing.
/// </summary>
public sealed class LlmQueryPlanningTests
{
    private readonly IngredientNormalizer _normalizer = new();

    [Fact]
    public async Task An_allergy_is_never_sent_to_the_model()
    {
        // "no peanuts" in a search box finds peanut recipes, and a model handed an allergy would write
        // exactly that query. FoodSafetyRules enforces allergies against the real ingredient list after
        // extraction, which is the only place the claim can honestly be made.
        var handler = new CaptureHandler(FourQueries());
        var request = Request() with
        {
            Allergens = ["peanuts", "shellfish"],
            AvoidIngredients = ["coriander"],
        };

        await Planner(handler).PlanAsync(request, 4, CancellationToken.None);

        Assert.DoesNotContain("peanut", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shellfish", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("allerg", handler.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_model_is_given_no_tools_and_asked_for_no_recipe()
    {
        var handler = new CaptureHandler(FourQueries());

        await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        // No browsing, and nothing that would make it write a recipe.
        Assert.DoesNotContain("web_search", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"tools\"", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ingredient amounts", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceUrl", handler.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_basket_and_the_preferences_do_reach_the_model()
    {
        var handler = new CaptureHandler(FourQueries());
        var request = Request() with
        {
            CuisinePreference = "Mexican",
            MealType = "Dinner",
            CustomInstructions = "something the children will eat",
            MaxCookingMinutes = 30,
        };

        await Planner(handler).PlanAsync(request, 4, CancellationToken.None);

        Assert.Contains("Taco bread", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Mexican", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Dinner", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("children will eat", handler.Body, StringComparison.OrdinalIgnoreCase);

        // The time limit is deliberately NOT sent. A planner that knows it writes it into a query, and a
        // query that names a time finds pages titled that way rather than recipes that take that long.
        // RecipeCatalogService enforces the limit after extraction, against the publisher's stated time.
        Assert.DoesNotContain("maxCookingMinutes", handler.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_model_that_cannot_answer_costs_nobody_a_search(HttpStatusCode status)
    {
        // The deterministic plan is always computed first, so a failure here makes a search ordinary rather
        // than failed. Returning empty is how the caller knows to keep what it has.
        var handler = new CaptureHandler("upstream trouble", status);

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Empty(plan.Queries);
    }

    [Fact]
    public async Task An_unreadable_answer_also_costs_nothing()
    {
        var handler = new CaptureHandler(Raw("I'm sorry, I can't help with that."));

        Assert.Empty((await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None)).Queries);
    }

    [Fact]
    public async Task Nothing_is_asked_when_no_model_is_configured()
    {
        var handler = new CaptureHandler(FourQueries());
        var planner = new LlmQueryPlanner(
            new HttpClient(handler),
            new IngredientNormalizer(),
            Microsoft.Extensions.Options.Options.Create(new FoodAiOptions()),
            NullLogger<LlmQueryPlanner>.Instance);

        Assert.Empty((await planner.PlanAsync(Request(), 4, CancellationToken.None)).Queries);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Search_operators_and_quoting_are_stripped_out()
    {
        // Asked for plain search text, a model still sometimes returns a quoted phrase or an operator,
        // neither of which helps an image search.
        var handler = new CaptureHandler(Answer(
            "\"beef tacos\" recipe",
            "site:bbcgoodfood.com beef fajitas",
            "beef quesadillas OR beef burritos",
            "   beef   enchiladas   recipe   "));

        var queries = (await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None)).Texts;

        Assert.All(queries, query =>
        {
            Assert.DoesNotContain("\"", query, StringComparison.Ordinal);
            Assert.DoesNotContain("site:", query, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("  ", query, StringComparison.Ordinal);
        });
        Assert.Contains("beef enchiladas recipe", queries);
    }

    [Fact]
    public async Task A_plan_that_is_not_four_queries_is_not_used()
    {
        // Exactly four, because the budget is four searches and a plan of nine is not a plan of four with
        // spares: the four that would be taken were never chosen to work together.
        var handler = new CaptureHandler(Answer(
            "one recipe", "two recipe", "three recipe", "four recipe",
            "five recipe", "six recipe", "seven recipe", "eight recipe", "nine recipe"));

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Empty(plan.Queries);
        Assert.Contains("wanted 4", plan.ValidationFailure);
    }

    // ---- What the model is told, and what it may come back with -----------------------------------

    [Fact]
    public async Task The_model_is_told_both_what_the_customer_said_and_what_it_means()
    {
        // The whole taco failure in one line: a basket of "Taco bread" searched as bell pepper found nine
        // stuffed-pepper recipes and no tacos, because nothing downstream knew a tortilla was in the
        // kitchen. Both words go, and neither replaces the other.
        var handler = new CaptureHandler(FourQueries());

        await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Contains("Taco bread", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tortilla", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bell pepper", handler.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Four_names_for_one_dinner_is_not_a_plan()
    {
        // What the model actually returned on 25 November 2026: three fajita recipes under three titles,
        // which the benchmark of the day counted as three distinct results.
        var handler = new CaptureHandler(Answer(
            ("ground beef fajitas recipe", "fajitas", "fajitas"),
            ("flank steak fajitas recipe", "fajitas", "fajitas"),
            ("beef steak fajitas recipe", "steak fajitas", "fajitas"),
            ("beef quesadillas recipe", "quesadillas", "quesadillas")));

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Empty(plan.Queries);
        Assert.Contains("same dinner", plan.ValidationFailure);
    }

    [Fact]
    public async Task Dishes_with_different_names_in_one_family_are_still_one_family()
    {
        // Named differently, cooked the same: the test is what the dish is, not what it is called.
        var handler = new CaptureHandler(Answer(
            ("recipes with beef and potato", "dinner", "dinner"),
            ("swedish meatballs recipe", "kottbullar", "meatballs"),
            ("albondigas recipe", "albondigas", "spanish meatballs"),
            ("beef burritos recipe", "burritos", "burritos")));

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Empty(plan.Queries);
        Assert.Contains("same dinner", plan.ValidationFailure);
    }

    [Fact]
    public async Task The_natural_language_query_is_not_held_to_the_dish_rule()
    {
        // It is the one query that is not about a dish: it asks the way a person would type, and whatever
        // dish it happens to name is incidental. Holding it to the rule turned down the first live plan
        // for the client's own basket, for naming tacos in the natural query and again in the simple one.
        var handler = new CaptureHandler(Answer(
            ("mexican recipes with beef tortilla and bell pepper", "tacos", "tacos"),
            ("beef fajitas recipe", "fajitas", "fajitas"),
            ("beef quesadillas recipe", "quesadillas", "quesadillas"),
            ("easy beef tacos recipe", "tacos", "tacos")));

        var plan = await Planner(handler).PlanAsync(
            Request() with { CuisinePreference = "Mexican" }, 4, CancellationToken.None);

        Assert.Equal(4, plan.Queries.Count);
        Assert.Null(plan.ValidationFailure);
    }

    [Fact]
    public async Task Four_genuinely_different_dinners_are_accepted()
    {
        var handler = new CaptureHandler(Answer(
            ("mexican recipes with beef tortilla and bell pepper", "tacos", "tacos"),
            ("beef fajitas recipe", "fajitas", "fajitas"),
            ("beef quesadillas recipe", "quesadillas", "quesadillas"),
            ("easy beef burritos recipe", "burritos", "burritos")));

        var plan = await Planner(handler).PlanAsync(
            Request() with { CuisinePreference = "Mexican" }, 4, CancellationToken.None);

        Assert.Equal(4, plan.Queries.Count);
        Assert.Null(plan.ValidationFailure);
        Assert.Equal(
            new[] { "basket", "cuisine_dish", "alternative_dish", "simple" },
            plan.Queries.Select(query => query.Intent).ToArray());
    }

    [Fact]
    public async Task A_plan_that_wanders_into_another_kitchen_is_not_used()
    {
        // The model's own answer for the client's Mexican basket on 25 November 2026 led with an
        // Indian-spiced beef taco. Those pages are turned down after extraction anyway, so a query spent
        // on them is a quarter of the search budget thrown away before it is spent.
        var handler = new CaptureHandler(Answer(
            ("indian spiced beef and pepper tacos recipe", "tacos", "tacos"),
            ("beef fajitas recipe", "fajitas", "fajitas"),
            ("beef quesadillas recipe", "quesadillas", "quesadillas"),
            ("beef burritos recipe", "burritos", "burritos")));

        var plan = await Planner(handler).PlanAsync(
            Request() with { CuisinePreference = "Mexican" }, 4, CancellationToken.None);

        Assert.Empty(plan.Queries);
        Assert.Contains("Indian", plan.ValidationFailure);
    }

    [Fact]
    public async Task A_cooking_time_never_reaches_the_search_box()
    {
        // Measured across the seventeen baskets on 26 November 2026: dropping the time from the query
        // lifted availability from 21% to 25% and relevance from 71 to 78. The limit itself is still
        // enforced after extraction, against the publisher's own stated time.
        var handler = new CaptureHandler(Answer(
            ("beef tacos recipe under 30 minutes", "tacos", "tacos"),
            ("quick beef fajitas recipe", "fajitas", "fajitas"),
            ("20 minute beef quesadillas recipe", "quesadillas", "quesadillas"),
            ("beef burritos recipe in 15 mins", "burritos", "burritos")));

        var plan = await Planner(handler).PlanAsync(
            Request() with { MaxCookingMinutes = 30 }, 4, CancellationToken.None);

        Assert.Equal(4, plan.Queries.Count);
        Assert.All(plan.Texts, query =>
        {
            Assert.DoesNotContain("minute", query, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mins", query, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("quick", query, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task A_schema_is_asked_for_and_a_refusal_falls_back_to_plain_json()
    {
        // A deployment without structured outputs answers 400. That is worth one plain retry, because the
        // plan is still useful; anything else is a failure and the caller keeps its deterministic plan.
        var handler = new SchemaRefusingHandler(FourQueries());

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Contains("json_schema", handler.FirstBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("json_schema", handler.LastBody, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, plan.Queries.Count);
        Assert.False(plan.UsedStructuredOutput);
    }

    [Fact]
    public async Task What_the_call_cost_is_reported()
    {
        var handler = new CaptureHandler(RawWithUsage(FourQueriesText(), promptTokens: 1200, outputTokens: 180));

        var plan = await Planner(handler).PlanAsync(Request(), 4, CancellationToken.None);

        Assert.Equal(1200, plan.PromptTokens);
        Assert.Equal(180, plan.CompletionTokens);
        // 1200 prompt at $0.40 a million, plus 180 completion at $1.60 a million.
        Assert.Equal(0.000768m, plan.EstimatedCostUsd, 6);
    }

    // ---- Which baskets are worth asking about ------------------------------------------------------

    [Fact]
    public void A_straightforward_basket_needs_no_model()
    {
        // Mexican with tortillas: the dish table already knows this means tacos, instantly and for nothing.
        //
        // The limit is stated rather than left to the request default, which used to be 45 minutes. That
        // default was doing the work here: the planner appends "under 45 minutes" to a query for any limit
        // of an hour or less, and the thin-coverage rule only fires when every query ends in "recipe". So
        // the suffix, not the dish table, was what kept this basket off the model. With the default now
        // Unlimited -- which is what the app has always actually sent -- the same basket asks the model.
        // Latent rather than live, since the configured planning mode is Deterministic.
        var decision = Choose(Request() with { CuisinePreference = "Mexican", MaxCookingMinutes = 45 });

        Assert.False(decision.AskTheModel);
    }

    [Fact]
    public void The_customers_own_words_are_worth_asking_about()
    {
        var decision = Choose(Request() with
        {
            CuisinePreference = "Mexican",
            CustomInstructions = "something warming for a cold night",
        });

        Assert.True(decision.AskTheModel);
        Assert.Equal("custom instructions", decision.Reason);
    }

    [Fact]
    public void An_ingredient_the_dictionary_has_never_heard_of_is_worth_asking_about()
    {
        var decision = Choose(Request() with
        {
            CuisinePreference = "Mexican",
            Ingredients = [new IngredientInput("Beef", "500 g"), new IngredientInput("Nopales", "2 cups")],
        });

        Assert.True(decision.AskTheModel);
        Assert.Equal("unfamiliar ingredient", decision.Reason);
    }

    [Fact]
    public void A_complex_combination_is_worth_asking_about()
    {
        var decision = Choose(Request() with
        {
            CuisinePreference = "Mexican",
            Ingredients =
            [
                new IngredientInput("Beef", "500 g"),
                new IngredientInput("Tortillas", "8"),
                new IngredientInput("Peppers", "3"),
                new IngredientInput("Rice", "300 g"),
                new IngredientInput("Black beans", "1 tin"),
            ],
        });

        Assert.True(decision.AskTheModel);
        Assert.Equal("complex combination", decision.Reason);
    }

    [Fact]
    public void A_plan_that_names_no_dish_is_worth_asking_about()
    {
        // The thin coverage the client's own search suffered from: no cuisine, nothing matched, so the plan
        // fell back to generic forms.
        var decision = QueryPlanChoice.For(
            Request() with { CuisinePreference = string.Empty },
            _normalizer,
            ["beef tortilla pepper recipe"],
            complexBasketSize: 5);

        Assert.True(decision.AskTheModel);
        Assert.Equal("thin deterministic coverage", decision.Reason);
    }

    private QueryPlanChoice.Decision Choose(GenerateRecipesRequest request)
    {
        var focus = _normalizer.SelectRecipeSearchFocus(request.Ingredients, 3, mainIngredient: request.MainIngredient);
        var queries = RecipeSearchPlanner.Plan(request, 4, 0, focus, _normalizer);
        return QueryPlanChoice.For(request, _normalizer, queries, complexBasketSize: 5);
    }

    private static GenerateRecipesRequest Request() => new()
    {
        Ingredients =
        [
            new IngredientInput("Beef", "500 g"),
            new IngredientInput("Taco bread", "8"),
            new IngredientInput("Peppers", "3"),
        ],
        DietaryPreference = "Anything",
        MaxRecipes = 4,
        Servings = 4,
    };

    private static LlmQueryPlanner Planner(HttpMessageHandler handler) =>
        new(
            new HttpClient(handler),
            new IngredientNormalizer(),
            Microsoft.Extensions.Options.Options.Create(new FoodAiOptions
            {
                AzureOpenAI = new AzureOpenAiOptions
                {
                    Endpoint = "https://example-openai.openai.azure.com/",
                    ApiKey = "test-key",
                    Deployment = "gpt-4.1-mini",
                },
                QueryPlanning = new QueryPlanningOptions { Mode = "Llm" },
            }),
            NullLogger<LlmQueryPlanner>.Instance);

    /// <summary>
    /// A plan in the shape the planner now asks for: a query, its strategy, and the dish it expects.
    /// Each entry is given its own family so a test about something else is not failed by the diversity
    /// rule; tests about that rule name the families themselves.
    /// </summary>
    private static string Answer(params string[] queries) =>
        Answer(queries.Select((query, index) => (query, $"dish {index}", $"family {index}")).ToArray());

    private static string Answer(params (string Query, string Concept, string Family)[] entries) =>
        Raw(JsonSerializer.Serialize(new
        {
            queries = entries.Select((entry, index) => new
            {
                query = entry.Query,
                intent = index switch
                {
                    0 => "basket",
                    1 => "cuisine_dish",
                    2 => "alternative_dish",
                    _ => "simple",
                },
                dish_concept = entry.Concept,
                dish_family = entry.Family,
            }),
        }));

    /// <summary>Four valid, different queries, for a test that is about something else.</summary>
    private static string FourQueries() =>
        Answer("beef tacos recipe", "beef fajitas recipe", "beef quesadillas recipe", "beef burritos recipe");

    private static string FourQueriesText() => JsonSerializer.Serialize(new
    {
        queries = new[]
        {
            new { query = "beef tacos recipe", intent = "basket", dish_concept = "tacos", dish_family = "tacos" },
            new { query = "beef fajitas recipe", intent = "cuisine_dish", dish_concept = "fajitas", dish_family = "fajitas" },
            new { query = "beef quesadillas recipe", intent = "alternative_dish", dish_concept = "quesadillas", dish_family = "quesadillas" },
            new { query = "beef burritos recipe", intent = "simple", dish_concept = "burritos", dish_family = "burritos" },
        },
    });

    private static string RawWithUsage(string text, int promptTokens, int outputTokens) =>
        JsonSerializer.Serialize(new
        {
            output = new[] { new { content = new[] { new { type = "output_text", text } } } },
            usage = new { input_tokens = promptTokens, output_tokens = outputTokens },
        });

    /// <summary>Refuses a json_schema request once, the way a deployment without support for it does.</summary>
    private sealed class SchemaRefusingHandler(string payload) : HttpMessageHandler
    {
        private int _calls;

        public string FirstBody { get; private set; } = string.Empty;

        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (_calls++ == 0)
            {
                FirstBody = body;
                LastBody = body;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("unsupported response format", Encoding.UTF8, "application/json"),
                };
            }

            LastBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>The Azure Responses API shape, which is where the text arrives.</summary>
    private static string Raw(string text) =>
        JsonSerializer.Serialize(new
        {
            output = new[] { new { content = new[] { new { type = "output_text", text } } } },
        });

    private sealed class CaptureHandler(string payload, HttpStatusCode status = HttpStatusCode.OK)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            if (request.Content is not null)
            {
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        }
    }
}
