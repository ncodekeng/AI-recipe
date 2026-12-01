using Recipe.Api.Options;
using Recipe.Api.Services;

var builder = WebApplication.CreateBuilder(args);
var configuredClientOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? [];
var allowedClientOrigins = configuredClientOrigins
    .Concat(builder.Environment.IsDevelopment()
        ? ["http://localhost:5173", "https://localhost:5173"]
        : Array.Empty<string>())
    .Where(origin => Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || builder.Environment.IsDevelopment()))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddControllers();
builder.Services.AddProblemDetails();
builder.Services.AddDataProtection();
builder.Services.Configure<FoodAiOptions>(builder.Configuration.GetSection(FoodAiOptions.SectionName));
builder.Services.Configure<RecipeCatalogOptions>(builder.Configuration.GetSection(RecipeCatalogOptions.SectionName));
builder.Services.Configure<UsageControlOptions>(builder.Configuration.GetSection(UsageControlOptions.SectionName));
builder.Services.Configure<PromptAdminOptions>(builder.Configuration.GetSection(PromptAdminOptions.SectionName));
var recipeCacheMaxEntries = builder.Configuration.GetValue<int?>("RecipeCatalog:Cache:MaxEntries") ?? 500;
var scanCacheMaxEntries = builder.Configuration.GetValue<int?>("FoodAi:ScanCache:MaxEntries") ?? 500;
var photoCacheMaxEntries = builder.Configuration.GetValue<int?>("RecipeCatalog:CommercialImages:CacheMaxEntries") ?? 500;
var publisherCacheMaxEntries = builder.Configuration.GetValue<int?>("RecipeCatalog:PublisherExtraction:CacheMaxEntries") ?? 500;
builder.Services.AddMemoryCache(options =>
    options.SizeLimit = Math.Clamp(
        recipeCacheMaxEntries + scanCacheMaxEntries + photoCacheMaxEntries + publisherCacheMaxEntries,
        20,
        10000));
builder.Services.AddSingleton<DemoFoodAiService>();
builder.Services.AddSingleton<RecipeSafetyValidator>();
builder.Services.AddSingleton<IngredientNormalizer>();
builder.Services.AddSingleton<RecipeRankingService>();
builder.Services.AddSingleton<RecipeSearchCache>();
builder.Services.AddSingleton<CookingGuideStore>();
builder.Services.AddSingleton<RecipePhotoCache>();
builder.Services.AddSingleton<IngredientScanCache>();
builder.Services.AddSingleton<IGroceryBasketService, DeliverooBasketService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PromptConfigurationStore>();
builder.Services.AddSingleton<IAiPromptProvider>(services =>
    services.GetRequiredService<PromptConfigurationStore>());
builder.Services.AddSingleton<AdminSessionService>();
builder.Services.AddSingleton<AiUsageGuard>();
builder.Services.AddSingleton<FeedbackService>();
builder.Services.AddHttpClient<AzureOpenAiClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(75);
});
builder.Services.AddHttpClient<EdamamRecipeClient>(client =>
{
    client.BaseAddress = new Uri("https://api.edamam.com/");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient<AzureGroundedRecipeClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(90);
});
// Writing the cooking guide: one call, no web_search tool, so it is a fraction of the old search call.
// The timeout is its own deadline rather than the 90 seconds the grounded client needs, because a slow
// guide is dropped and the recipes are still returned without one.
builder.Services.AddHttpClient<CookingGuideWriter>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(40);
});
// Asking a model what to search for, which is under investigation rather than in use. A short timeout
// because the deterministic plan is already in hand: waiting longer costs the customer more than better
// queries could be worth.
builder.Services.AddHttpClient<LlmQueryPlanner>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});
// Discovery through Serper. A short timeout on purpose: this step exists to be fast, and a slow search
// provider should be dropped and worked around rather than allowed to stretch the whole request. The
// per-query deadline inside the provider is shorter still.
// A spending guard for benchmark runs, off unless a ceiling is configured.
builder.Services.AddSingleton<SerperCreditLedger>();

builder.Services.AddHttpClient<SerperDiscoveryProvider>(client =>
{
    var endpoint = builder.Configuration["RecipeCatalog:GoogleSearch:Endpoint"];
    client.BaseAddress = new Uri(
        string.IsNullOrWhiteSpace(endpoint) ? "https://google.serper.dev/" : endpoint);
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient<PublisherRecipePageClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("PLATE/1.0 (publisher recipe metadata verification)");
}).ConfigurePrimaryHttpMessageHandler(SafePublisherHttpMessageHandler.Create);
builder.Services.AddHttpClient<CommercialRecipeImageClient>(client =>
{
    client.BaseAddress = new Uri("https://commons.wikimedia.org/");
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("PLATE/1.0 (commercial-license image verification)");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false
});
// The seam is the interface, so the pipeline can be tested against a stub and a second search engine can
// be added without touching it. SerperDiscoveryProvider is registered above with its own HttpClient.
builder.Services.AddScoped<IRecipeDiscoveryProvider>(services =>
    services.GetRequiredService<SerperDiscoveryProvider>());
builder.Services.AddScoped<GoogleRecipeSearchClient>();
builder.Services.AddScoped<IRecipeAiService, RecipeAiService>();
builder.Services.AddScoped<IRecipeCatalogService, RecipeCatalogService>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("PlateClient", policy =>
    {
        if (allowedClientOrigins.Length > 0)
        {
            policy.WithOrigins(allowedClientOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
    });
});

var app = builder.Build();

app.UseExceptionHandler();
if (allowedClientOrigins.Length > 0)
{
    app.UseCors("PlateClient");
}

// RecipeCatalog:GoogleSearch:MaxTotalCredits caps what one process may spend at Serper. Zero is no cap.
//
// It is a fuse for a benchmark run, not a quota, and it must never become one by accident in production:
// the count is process-local and never resets, so a ceiling reached there would fail every later search
// until someone restarted the app -- and the restart would silently hand back a full allowance. So it is
// refused outright in Production unless somebody says, in configuration, that they meant it.
{
    var ceiling = builder.Configuration.GetValue<int>("RecipeCatalog:GoogleSearch:MaxTotalCredits");
    var allowedInProduction = builder.Configuration
        .GetValue<bool>("RecipeCatalog:GoogleSearch:AllowCreditCeilingInProduction");
    if (ceiling > 0 && app.Environment.IsProduction() && !allowedInProduction)
    {
        app.Logger.LogError(
            "SERPER BUDGET a ceiling of {Ceiling} credits is configured but ignored in Production. It is a "
            + "benchmark fuse: the count never resets, so it would fail every search once spent. Set "
            + "RecipeCatalog:GoogleSearch:AllowCreditCeilingInProduction to use it deliberately.",
            ceiling);
    }
    else if (ceiling > 0)
    {
        app.Services.GetRequiredService<SerperCreditLedger>().Begin(ceiling);
        app.Logger.LogWarning(
            "SERPER BUDGET ceiling set to {Ceiling} credits for this process. Process-local, never reset, "
            + "and cleared by a restart.",
            ceiling);
    }
}

app.MapControllers();

if (Directory.Exists(app.Environment.WebRootPath))
{
    // index.html names the content-hashed bundles, so it must never be cached. Served cacheable, a browser
    // keeps yesterday's copy, asks for yesterday's /assets/* by name, and a deployment looks like it did
    // nothing at all -- which is exactly how the 30 November deploy appeared from outside until the page was
    // fetched with a cache-busting query. The hashed files themselves are safe to keep forever, because a
    // new build gives them new names.
    var webAssets = new StaticFileOptions
    {
        OnPrepareResponse = served =>
        {
            var headers = served.Context.Response.Headers;
            if (served.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                headers.CacheControl = "no-cache, must-revalidate";
            }
            else if (served.Context.Request.Path.StartsWithSegments("/assets"))
            {
                headers.CacheControl = "public, max-age=31536000, immutable";
            }
        },
    };

    app.UseDefaultFiles();
    app.UseStaticFiles(webAssets);
    // The fallback serves index.html for every client route, so it needs the same no-cache treatment.
    app.MapFallbackToFile("index.html", webAssets);
}

app.Run();

public partial class Program;
