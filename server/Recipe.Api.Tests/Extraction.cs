using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Publisher ingredient lines through the same extraction the live search uses.
///
/// Shared so that a test about ranking or about "Cook with what I have" is working from the names PLATE
/// would really have, rather than from names written out by hand. That distinction matters: the extraction
/// is where an ingredient can disappear, and a test that hands the ranking a tidy "chicken" cannot see it.
/// </summary>
internal static class Extraction
{
    public static IReadOnlyList<RecipeIngredient> Names(params string[] lines) => Client.Value
        .MapPublisherIngredients(lines);

    private static readonly Lazy<PublisherRecipePageClient> Client = new(() => new PublisherRecipePageClient(
        new HttpClient(new RefusingHandler()),
        new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 }),
        Microsoft.Extensions.Options.Options.Create(new RecipeCatalogOptions
        {
            PublisherExtraction = new PublisherExtractionOptions { Enabled = true }
        }),
        new TestHostEnvironment("Production"),
        new IngredientNormalizer(),
        NullLogger<PublisherRecipePageClient>.Instance));

    /// <summary>Nothing here fetches a page; a request would be a bug in the test.</summary>
    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Extraction must not fetch anything.");
    }
}
