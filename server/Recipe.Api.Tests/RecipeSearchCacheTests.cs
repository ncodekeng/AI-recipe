using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

public sealed class RecipeSearchCacheTests
{
    [Fact]
    public void Cache_is_disabled_without_explicit_provider_permission()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = false
        });
        var request = Request(["lamb", "onion"]);

        cache.Store(request, Response());

        Assert.False(cache.TryGet(request, out _));
    }

    [Fact]
    public void Cache_reuses_normalized_ingredient_and_safety_settings()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true,
            DurationHours = 168
        });
        var original = Request(["Lamb shanks", "Red onions"], ["Milk", "Peanuts"]);
        var equivalent = Request(["onion", "lamb"], ["Peanuts", "MILK"]);
        var response = Response();

        cache.Store(original, response);

        Assert.True(cache.TryGet(equivalent, out var cached));
        Assert.Same(response, cached);
    }

    [Fact]
    public void Cache_does_not_cross_different_safety_settings()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        cache.Store(Request(["lamb"]), Response());

        Assert.False(cache.TryGet(Request(["lamb"], ["Milk"]), out _));
    }

    [Fact]
    public void Cache_does_not_cross_different_cooking_time_limits()
    {
        // The limit is enforced on the batch, so a batch gathered for "any time" must never be served back
        // to someone who asked for 30 minutes. The key already carried MaxCookingMinutes; this pins it,
        // because the enforcement now depends on it.
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        cache.Store(Request(["lamb"]) with { MaxCookingMinutes = 0 }, Response());

        Assert.False(cache.TryGet(Request(["lamb"]) with { MaxCookingMinutes = 30 }, out _));
        Assert.False(cache.TryGet(Request(["lamb"]) with { MaxCookingMinutes = 240 }, out _));
        Assert.True(cache.TryGet(Request(["lamb"]) with { MaxCookingMinutes = 0 }, out _));
    }

    [Fact]
    public void Cache_does_not_cross_different_recent_recipe_history()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        var original = Request(["lamb"]);
        original.RecentlyShownRecipeIds.Add(Guid.NewGuid());
        cache.Store(original, Response());

        Assert.False(cache.TryGet(Request(["lamb"]), out _));
    }

    [Fact]
    public void Cache_does_not_cross_photo_preferences()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        var withPhotos = Request(["lamb"]);
        var withoutPhotos = Request(["lamb"]);
        withoutPhotos = new GenerateRecipesRequest
        {
            Ingredients = withoutPhotos.Ingredients,
            Allergens = withoutPhotos.Allergens,
            AvoidIngredients = withoutPhotos.AvoidIngredients,
            DietaryPreference = withoutPhotos.DietaryPreference,
            MaxCookingMinutes = withoutPhotos.MaxCookingMinutes,
            Servings = withoutPhotos.Servings,
            ShowPhotos = false
        };
        cache.Store(withPhotos, Response());

        Assert.False(cache.TryGet(withoutPhotos, out _));
    }

    [Fact]
    public void Cache_does_not_cross_recipe_scope()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        var showAll = Request(["lamb"]);
        var pantryOnly = new GenerateRecipesRequest
        {
            Ingredients = showAll.Ingredients,
            Allergens = showAll.Allergens,
            AvoidIngredients = showAll.AvoidIngredients,
            DietaryPreference = showAll.DietaryPreference,
            MaxCookingMinutes = showAll.MaxCookingMinutes,
            Servings = showAll.Servings,
            ShowPhotos = showAll.ShowPhotos,
            OnlyUseAvailableIngredients = true
        };
        cache.Store(showAll, Response());

        Assert.False(cache.TryGet(pantryOnly, out _));
    }

    [Fact]
    public void Cache_does_not_cross_recipe_providers()
    {
        var memory = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 });
        var settings = new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        };
        var azureCache = CreateCache(settings, "AzureWebSearch", memory);
        var edamamCache = CreateCache(settings, "Edamam", memory);

        azureCache.Store(Request(["lamb"]), Response());

        Assert.False(edamamCache.TryGet(Request(["lamb"]), out _));
    }

    [Fact]
    public void Cache_does_not_cross_prompt_revisions()
    {
        var prompts = new TestPromptProvider();
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        }, prompts: prompts);
        cache.Store(Request(["lamb"]), Response());

        prompts.ChangeRevision("test-prompts-v2");

        Assert.False(cache.TryGet(Request(["lamb"]), out _));
    }

    [Fact]
    public void Cache_does_not_cross_main_ingredient_or_result_count()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        cache.Store(Request(["lamb", "potato"], mainIngredient: "lamb", maxRecipes: 5), Response());

        Assert.False(cache.TryGet(Request(["lamb", "potato"], mainIngredient: "potato", maxRecipes: 5), out _));
        Assert.False(cache.TryGet(Request(["lamb", "potato"], mainIngredient: "lamb", maxRecipes: 3), out _));
    }

    [Fact]
    public void Cache_does_not_cross_cuisine_or_recipe_preferences()
    {
        var cache = CreateCache(new RecipeCacheOptions
        {
            Enabled = true,
            ProviderPermissionConfirmed = true
        });
        var original = Request(["lamb"]);
        original = new GenerateRecipesRequest
        {
            Ingredients = original.Ingredients,
            Allergens = original.Allergens,
            AvoidIngredients = original.AvoidIngredients,
            DietaryPreference = original.DietaryPreference,
            CuisinePreference = "Italian",
            RecipePreferences = ["High Protein"],
            MaxCookingMinutes = original.MaxCookingMinutes,
            Servings = original.Servings,
            MaxRecipes = original.MaxRecipes
        };
        cache.Store(original, Response());

        var differentCuisine = new GenerateRecipesRequest
        {
            Ingredients = original.Ingredients,
            Allergens = original.Allergens,
            AvoidIngredients = original.AvoidIngredients,
            DietaryPreference = original.DietaryPreference,
            CuisinePreference = "French",
            RecipePreferences = original.RecipePreferences,
            MaxCookingMinutes = original.MaxCookingMinutes,
            Servings = original.Servings,
            MaxRecipes = original.MaxRecipes
        };
        var differentPreference = new GenerateRecipesRequest
        {
            Ingredients = original.Ingredients,
            Allergens = original.Allergens,
            AvoidIngredients = original.AvoidIngredients,
            DietaryPreference = original.DietaryPreference,
            CuisinePreference = original.CuisinePreference,
            RecipePreferences = ["Budget Friendly"],
            MaxCookingMinutes = original.MaxCookingMinutes,
            Servings = original.Servings,
            MaxRecipes = original.MaxRecipes
        };

        Assert.False(cache.TryGet(differentCuisine, out _));
        Assert.False(cache.TryGet(differentPreference, out _));
    }

    private static RecipeSearchCache CreateCache(
        RecipeCacheOptions cacheOptions,
        string provider = "AzureWebSearch",
        IMemoryCache? memory = null,
        TestPromptProvider? prompts = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RecipeCatalogOptions
        {
            Provider = provider,
            Cache = cacheOptions
        });
        return new RecipeSearchCache(
            memory ?? new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 }),
            new IngredientNormalizer(),
            options,
            prompts ?? new TestPromptProvider(),
            NullLogger<RecipeSearchCache>.Instance);
    }

    private static GenerateRecipesRequest Request(
        string[] ingredients,
        string[]? allergens = null,
        string mainIngredient = "",
        int maxRecipes = 5) => new()
        {
            Ingredients = ingredients.Select(name => new IngredientInput(name, "as needed")).ToList(),
            Allergens = (allergens ?? []).ToList(),
            AvoidIngredients = ["celery"],
            DietaryPreference = "Halal-style",
            MainIngredient = mainIngredient,
            MaxCookingMinutes = 90,
            Servings = 4,
            MaxRecipes = maxRecipes
        };

    private static RecipeGenerationResponse Response() => new(
        [new RecipeSuggestion(
            Guid.NewGuid(),
            "Sourced lamb",
            "A real recipe.",
            90,
            "Source recipe",
            "European",
            4,
            0,
            ["Dinner"],
            [new RecipeIngredient("500 g", "lamb")],
            [],
            "coral",
            SourceName: "Publisher",
            SourceUrl: "https://publisher.example.test/lamb")],
        "Edamam",
        "Check labels.");
}
