using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

public sealed class PublisherRecipePageClientTests
{
    [Fact]
    public async Task Enriches_recipe_from_matching_publisher_json_ld()
    {
        const string html = """
            <html><head>
            <script type="application/ld+json">
            {
              "@context": "https://schema.org",
              "@graph": [
                { "@type": "WebPage", "name": "Dinner" },
                {
                  "@type": ["Recipe", "Thing"],
                  "name": "Chicken and Potato Traybake",
                  "image": { "url": "/images/chicken-potato.jpg" },
                  "prepTime": "PT15M",
                  "cookTime": "PT30M",
                  "totalTime": "PT45M",
                  "recipeYield": "4 servings",
                  "nutrition": { "calories": "420 calories" },
                  "recipeIngredient": [
                    "2 chicken breasts",
                    "500 g potatoes",
                    "1 tbsp olive oil"
                  ],
                  "recipeInstructions": [
                    { "@type": "HowToStep", "text": "Publisher method is not copied." }
                  ]
                }
              ]
            }
            </script>
            </head></html>
            """;
        var handler = new PageHandler(html);
        var client = CreateClient(handler, "Development", allowTestImages: true);
        var original = Recipe("Chicken Potato Traybake");

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([original], "Azure Web Search", "Safety"),
            new GenerateRecipesRequest
            {
                Ingredients = [new IngredientInput("chicken", "2"), new IngredientInput("potato", "500 g")],
                MainIngredient = "chicken"
            },
            CancellationToken.None);

        var recipe = Assert.Single(response.Recipes);
        Assert.True(recipe.PublisherPageVerified);
        Assert.Equal("Chicken and Potato Traybake", recipe.Title);
        Assert.Equal(3, recipe.Ingredients.Count);
        Assert.Contains(recipe.Ingredients, ingredient => ingredient.Name.Equals("chicken", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(15, recipe.PrepMinutes);
        Assert.Equal(30, recipe.CookMinutes);
        Assert.Equal(45, recipe.CookingMinutes);
        Assert.Equal(4, recipe.Servings);
        Assert.Equal(420, recipe.CaloriesPerServing);
        Assert.Equal(RecipeDirectionsKinds.AiGenerated, recipe.DirectionsKind);
        Assert.Equal(original.Steps, recipe.Steps);
        Assert.Equal("Safety", response.SafetyNote);
        Assert.Null(response.Notice);
        Assert.Equal("https://publisher.example.test/images/chicken-potato.jpg", recipe.PublisherImageCandidateUrl);
        Assert.DoesNotContain("chicken-potato.jpg", JsonSerializer.Serialize(recipe), StringComparison.Ordinal);

        var testImage = client.CreateUnverifiedPublisherImageForTesting(recipe);
        Assert.NotNull(testImage);
        Assert.Equal("Recipe publisher", testImage.Provider);
        Assert.False(testImage.IsVerified);
        Assert.False(testImage.CommercialUseAllowed);
    }

    /// <summary>
    /// Measured against the real site on 24 November 2026: a BBC Good Food recipe page carries 63 script
    /// tags and puts its Recipe JSON-LD in the 52nd. The scan used to stop after 50 script tags, so every
    /// page on the UK's largest recipe site fetched with a 200, parsed to nothing, failed verification and
    /// lost its photo. The budget now counts blocks parsed, not tags walked past.
    /// </summary>
    [Fact]
    public async Task Reads_json_ld_that_sits_behind_a_wall_of_framework_scripts()
    {
        var padding = string.Concat(Enumerable.Range(0, 51).Select(i =>
            $"<script src=\"/_next/static/chunk-{i}.js\"></script>\n"));
        var html = $$"""
            <html><head>
            <script type="application/ld+json">{"@type":"BreadcrumbList","itemListElement":[]}</script>
            {{padding}}
            <script type="application/ld+json">
            {
              "@context": "https://schema.org",
              "@type": "Recipe",
              "name": "Slow Cooker Beef Brisket",
              "image": [
                { "@type": "ImageObject", "url": "/brisket.jpg", "width": 900, "height": 836 }
              ],
              "totalTime": "PT9H",
              "recipeYield": "6",
              "recipeIngredient": ["1 kg beef brisket", "500 ml golden ale", "2 onions"],
              "recipeInstructions": [{ "@type": "HowToStep", "text": "Publisher method is not copied." }]
            }
            </script>
            </head></html>
            """;

        var client = CreateClient(new PageHandler(html), "Production", allowPrototypeImages: true);

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([Recipe("Slow Cooker Beef Brisket")], "Azure Web Search", "Safety"),
            new GenerateRecipesRequest
            {
                Ingredients = [new IngredientInput("beef brisket", "1 kg")],
                MainIngredient = "beef brisket"
            },
            CancellationToken.None);

        var recipe = Assert.Single(response.Recipes);
        Assert.True(recipe.PublisherPageVerified, "the Recipe block sits past the old 50-tag cut-off");
        Assert.Equal("https://publisher.example.test/brisket.jpg", recipe.PublisherImageCandidateUrl);

        // The customer-visible symptom: no verification meant no photo.
        var image = client.CreateUnverifiedPublisherImageForPrototype(recipe);
        Assert.NotNull(image);
        Assert.Equal("https://publisher.example.test/brisket.jpg", image.ImageUrl);
    }

    [Fact]
    public async Task Rejects_json_ld_for_a_different_recipe()
    {
        const string html = """
            <script type="application/ld+json">
            {
              "@type": "Recipe",
              "name": "Chocolate Cake",
              "recipeIngredient": ["flour", "cocoa", "sugar"]
            }
            </script>
            """;
        var handler = new PageHandler(html);
        var client = CreateClient(handler);
        var original = Recipe("Chicken Potato Traybake");

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([original], "Azure Web Search", "Safety"),
            Request(),
            CancellationToken.None);

        Assert.False(Assert.Single(response.Recipes).PublisherPageVerified);
    }

    [Fact]
    public async Task Enriches_legacy_recipe_microdata_and_resolves_relative_image()
    {
        const string html = """
            <html><body>
            <div itemscope itemtype="http://schema.org/Recipe">
              <h1 itemprop="name">Spanish Paprika Beef</h1>
              <time itemprop="totalTime">70 mins</time>
              <span itemprop="recipeYield">4-6 people</span>
              <meta itemprop=" image" content="/media/976_11846_x.jpg" />
              <ul>
                <li itemprop="ingredients">1 kg topside joint, boned and rolled</li>
                <li itemprop="ingredients">2 red onions</li>
                <li itemprop="ingredients">1 tbsp smoked paprika</li>
              </ul>
              <div itemprop="recipeInstructions">Publisher method is not copied.</div>
            </div>
            </body></html>
            """;
        var handler = new PageHandler(html);
        var client = CreateClient(handler, "Development", allowTestImages: true);
        var original = Recipe("Spanish Paprika Beef") with
        {
            Ingredients =
            [
                new RecipeIngredient("1 kg", "topside joint"),
                new RecipeIngredient("2", "red onions"),
                new RecipeIngredient("1 tbsp", "smoked paprika")
            ],
            SourceName = "Abel & Cole",
            SourceUrl = "https://www.abelandcole.co.uk/recipes/spanish-paprika-beef"
        };

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([original], "Azure Web Search", "Safety"),
            new GenerateRecipesRequest
            {
                Ingredients =
                [
                    new IngredientInput("topside joint", "1 kg"),
                    new IngredientInput("red onion", "2"),
                    new IngredientInput("smoked paprika", "1 tbsp")
                ]
            },
            CancellationToken.None);

        var recipe = Assert.Single(response.Recipes);
        Assert.True(recipe.PublisherPageVerified);
        Assert.Equal("Spanish Paprika Beef", recipe.Title);
        Assert.Equal(70, recipe.CookingMinutes);
        Assert.Equal(4, recipe.Servings);
        Assert.Equal(3, recipe.Ingredients.Count);
        Assert.Equal(
            "https://www.abelandcole.co.uk/media/976_11846_x.jpg",
            recipe.PublisherImageCandidateUrl);
        Assert.Equal(original.Steps, recipe.Steps);

        var image = client.CreateUnverifiedPublisherImageForTesting(recipe);
        Assert.NotNull(image);
        Assert.Equal(recipe.PublisherImageCandidateUrl, image.ImageUrl);
        Assert.Equal("Unverified publisher image", image.LicenseType);
    }

    [Fact]
    public async Task Never_requests_a_private_or_local_source_url()
    {
        var handler = new PageHandler("<html></html>");
        var client = CreateClient(handler);
        var original = Recipe("Chicken Potato Traybake") with
        {
            SourceUrl = "https://127.0.0.1/recipe"
        };

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([original], "Azure Web Search", "Safety"),
            Request(),
            CancellationToken.None);

        Assert.False(Assert.Single(response.Recipes).PublisherPageVerified);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Caches_a_successful_page_without_recipe_data()
    {
        var handler = new PageHandler("<html><body>No structured recipe</body></html>");
        var client = CreateClient(handler);
        var original = Recipe("Chicken Potato Traybake");
        var response = new RecipeGenerationResponse([original], "Azure Web Search", "Safety");

        await client.EnrichAsync(response, Request(), CancellationToken.None);
        await client.EnrichAsync(response, Request(), CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public void Production_never_maps_an_unlicensed_publisher_image()
    {
        var client = CreateClient(new PageHandler("<html></html>"), "Production", allowTestImages: true);
        var recipe = Recipe("Chicken Potato Traybake") with
        {
            PublisherPageVerified = true,
            PublisherImageCandidateUrl = "https://publisher.example.test/food.jpg"
        };

        Assert.Null(client.CreateUnverifiedPublisherImageForTesting(recipe));
    }

    [Fact]
    public void Prototype_mode_returns_a_real_publisher_image_with_unverified_rights()
    {
        var client = CreateClient(
            new PageHandler("<html></html>"),
            "Production",
            allowPrototypeImages: true);
        var recipe = Recipe("Chicken Potato Traybake") with
        {
            PublisherPageVerified = true,
            PublisherImageCandidateUrl = "https://publisher.example.test/food.jpg"
        };

        var image = client.CreateUnverifiedPublisherImageForPrototype(recipe);

        Assert.NotNull(image);
        Assert.Equal("https://publisher.example.test/food.jpg", image.ImageUrl);
        Assert.Equal("Recipe publisher", image.Provider);
        Assert.False(image.IsVerified);
        Assert.False(image.CommercialUseAllowed);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.2.3.4", false)]
    [InlineData("172.20.1.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.10.20", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Public_address_filter_blocks_non_public_networks(string value, bool expected)
    {
        Assert.Equal(expected, SafePublisherHttpMessageHandler.IsPublicAddress(IPAddress.Parse(value)));
    }

    [Fact]
    public async Task A_hostile_ingredient_line_costs_that_line_and_not_the_page()
    {
        // The quantity patterns carry a wall-clock timeout, and an unhandled timeout used to abort the
        // whole search from inside one line -- intermittently, which is how a loaded machine trips a 100ms
        // budget. A line that defeats the pattern now degrades to the publisher's own words, which is the
        // conservative direction: the allergen and dietary checks read the original text too, so nothing
        // goes unexamined.
        var hostile = "1" + new string(' ', 500) + "cup" + new string(' ', 500) + "of" + new string(' ', 500) + "peanuts";
        var html = $$"""
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Recipe","name":"Brisket with Peanuts",
             "totalTime":"PT45M","recipeYield":"4",
             "recipeIngredient":["{{hostile}}","400 g beef brisket","2 cups (chopped, aaaaaaaaaaaaaaaaaaaa"],
             "recipeInstructions":[{"@type":"HowToStep","text":"Publisher method is not copied."}]}
            </script></head><body></body></html>
            """;

        var client = CreateClient(new PageHandler(html), "Development", allowTestImages: true);

        var response = await client.EnrichAsync(
            new RecipeGenerationResponse([Recipe("Brisket with Peanuts")], "Azure Web Search", "Safety"),
            new GenerateRecipesRequest
            {
                Ingredients = [new IngredientInput("beef brisket", "400 g")],
                MainIngredient = "beef brisket",
            },
            CancellationToken.None);

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal(3, recipe.Ingredients.Count);
        // The peanuts survive somewhere readable, so the safety checks can still see them.
        Assert.Contains(recipe.Ingredients, item =>
            item.Name.Contains("peanut", StringComparison.OrdinalIgnoreCase) ||
            (item.OriginalText ?? string.Empty).Contains("peanut", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(recipe.Ingredients, item => item.Name.Contains("brisket", StringComparison.OrdinalIgnoreCase));
    }

    private static PublisherRecipePageClient CreateClient(
        HttpMessageHandler handler,
        string environment = "Production",
        bool allowTestImages = false,
        bool allowPrototypeImages = false)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RecipeCatalogOptions
        {
            PublisherExtraction = new PublisherExtractionOptions
            {
                Enabled = true,
                CacheEnabled = true,
                CacheDurationHours = 24,
                CacheMaxEntries = 50
            },
            Cache = new RecipeCacheOptions
            {
                Enabled = true,
                ProviderPermissionConfirmed = true
            },
            CommercialImages = new CommercialImageOptions
            {
                AllowUnverifiedForTesting = allowTestImages,
                AllowUnverifiedPublisherImagesForPrototype = allowPrototypeImages
            }
        });
        return new PublisherRecipePageClient(
            new HttpClient(handler),
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 50 }),
            options,
            new TestHostEnvironment(environment),
            new IngredientNormalizer(),
            NullLogger<PublisherRecipePageClient>.Instance);
    }

    private static GenerateRecipesRequest Request() => new()
    {
        Ingredients = [new IngredientInput("chicken", "2"), new IngredientInput("potato", "500 g")],
        MainIngredient = "chicken"
    };

    private static RecipeSuggestion Recipe(string title) => new(
        Guid.Parse("2740508f-2387-4d63-9608-a64b1e7761d7"),
        title,
        "Real recipe.",
        35,
        "Easy",
        "British",
        2,
        0,
        ["Web grounded"],
        [new RecipeIngredient("2", "chicken"), new RecipeIngredient("500 g", "potato")],
        ["Keep this separately labelled AI cooking guide."],
        "sage",
        SourceName: "Example Publisher",
        SourceUrl: "https://publisher.example.test/chicken-potato",
        DirectionsKind: RecipeDirectionsKinds.AiGenerated,
        SourceVerified: true);

    private sealed class PageHandler(
        string payload,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string mediaType = "text/html") : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(payload, Encoding.UTF8, mediaType)
            });
        }
    }
}
