namespace Recipe.Api.Options;

public sealed class RecipeCatalogOptions
{
    public const string SectionName = "RecipeCatalog";

    public string Provider { get; init; } = "AzureWebSearch";
    public AzureWebSearchOptions AzureWebSearch { get; init; } = new();
    public GoogleSearchOptions GoogleSearch { get; init; } = new();
    public EdamamOptions Edamam { get; init; } = new();
    public PublisherExtractionOptions PublisherExtraction { get; init; } = new();
    public CommercialImageOptions CommercialImages { get; init; } = new();
    public RecipeCacheOptions Cache { get; init; } = new();
}

public sealed class PublisherExtractionOptions
{
    public bool Enabled { get; init; } = true;
    public int MaxResponseBytes { get; init; } = 2 * 1024 * 1024;
    public int MaxConcurrentRequests { get; init; } = 6;
    public bool CacheEnabled { get; init; }
    public int CacheDurationHours { get; init; } = 24;
    public int CacheMaxEntries { get; init; } = 500;
}

public sealed class AzureWebSearchOptions
{
    public int MaxToolCalls { get; init; } = 4;
    public int MaxOutputTokens { get; init; } = 4000;
    public int CandidateCount { get; init; } = 5;
    public int MinimumResultCount { get; init; } = 5;
    public int BatchSize { get; init; } = 3;
    public int MaxSearchAttempts { get; init; } = 2;
    public string Market { get; init; } = "en-GB";
}

/// <summary>
/// Discovery through Serper's Google Search API. Every limit is configurable rather than compiled in,
/// because the right numbers are a trade between breadth, latency and cost per search, and that balance
/// is a product decision that will move.
/// </summary>
public sealed class GoogleSearchOptions
{
    /// <summary>
    /// Server-side only. Set through configuration or an environment variable; it must never go anywhere
    /// the frontend build can read, unlike the VITE_ settings, which ship inside the bundle.
    /// </summary>
    public string ApiKey { get; init; } = string.Empty;

    public string Endpoint { get; init; } = "https://google.serper.dev/";

    /// <summary>How many planned queries to run for one search. More breadth, more credits.</summary>
    public int MaxQueries { get; init; } = 4;

    /// <summary>
    /// Which Serper endpoints discovery uses: WebSearch, ImageSearch, or Combined.
    ///
    /// Image search is here because a client demonstrated that searching Google Images for an ingredient
    /// returns individual recipes from many publishers at once. It is a genuinely different index, not a
    /// different view of the same one, so it finds pages the web search does not -- and it also returns
    /// Pinterest boards, stock photo libraries and supermarket listings, which the web search mostly does
    /// not. Hence RecipeDishConcept.IsUnsuitableSource.
    ///
    /// Configurable because each mode is a different trade of speed, breadth and credits, and that is a
    /// product decision to be made on measurements rather than compiled in.
    ///
    /// ImageSearch by default: an image result already carries the original publisher page URL, so the
    /// image index answers the whole question on its own and the web index is not needed to start with.
    /// WebSearch and Combined stay available behind this setting for the case where image search alone
    /// turns out not to cover enough recipes -- which is a measurement, so the code for it stays.
    /// </summary>
    public string DiscoveryMode { get; init; } = "ImageSearch";

    /// <summary>Image results requested per query. Serper bills an image query the same as a web query.</summary>
    public int ImageResultsPerQuery { get; init; } = 10;

    public bool UsesWebSearch =>
        !DiscoveryMode.Equals("ImageSearch", StringComparison.OrdinalIgnoreCase);

    public bool UsesImageSearch =>
        DiscoveryMode.Equals("ImageSearch", StringComparison.OrdinalIgnoreCase) ||
        DiscoveryMode.Equals("Combined", StringComparison.OrdinalIgnoreCase);

    /// <summary>Results requested per query. Serper is reported to charge extra beyond ten.</summary>
    public int ResultsPerQuery { get; init; } = 10;

    /// <summary>Queries run together. They are independent, so the slowest sets the pace.</summary>
    public int MaxConcurrentQueries { get; init; } = 4;

    /// <summary>A deadline for the whole discovery step, not per query.</summary>
    public int TimeoutSeconds { get; init; } = 8;

    /// <summary>Google country and language codes, matching the app's en-GB market.</summary>
    public string Country { get; init; } = "gb";

    public string Language { get; init; } = "en";

    /// <summary>
    /// How many candidate pages may be read before giving up on filling the results. Discovery returns far
    /// more than this on purpose, because most of the cost of a candidate is paid only if it is read: a
    /// listing page or a duplicate is discarded for free.
    ///
    /// 40 rather than 24, because 24 was costing results it did not need to. Measured on 26 November 2026,
    /// the Italian basket found 38 candidates, had the list cut to 24, read every one of them, lost 15 to
    /// dish deduplication and 6 as unreadable, and returned three recipes -- while 14 candidates it had
    /// already found were never eligible to be read. The Korean basket did the same with 39.
    ///
    /// It costs nothing in the ordinary case. This is a ceiling on the candidate list, not a number of
    /// fetches: a batch of four strong recipes still stops after one wave of six, and the baskets that read
    /// 24 pages were among the fastest in that run -- 9.9 seconds for the Italian one -- because the time
    /// in a search goes on the cooking guide, not on page reads.
    /// </summary>
    public int MaxPagesRead { get; init; } = 40;

    /// <summary>
    /// Pages read at once. They are independent fetches of other people's servers, so this is the one
    /// number that is as much about being a good citizen as about speed.
    /// </summary>
    public int MaxConcurrentPageReads { get; init; } = 6;

    /// <summary>
    /// A deadline for reading pages, separate from the discovery deadline.
    ///
    /// 22 rather than 15, because a short batch is the worst outcome a search has and this was causing
    /// them. Measured on 26 November 2026, a British basket of lamb, potato and onion read twelve pages in
    /// fifteen seconds -- slow publishers, not many of them -- hit this deadline with two recipes accepted
    /// and returned two. The guide no longer runs inside a search, which freed about nine seconds of the
    /// customer's wait, and this spends a few of them on the baskets that need it. A quick basket never
    /// reaches it: the median search reads its pages in about four seconds.
    /// </summary>
    public int PageReadTimeoutSeconds { get; init; } = 22;

    /// <summary>
    /// The match percentage at which a result counts as worth the customer's evening.
    ///
    /// 45 because that is where the measured batches separate. On 26 November 2026, across the seventeen
    /// cuisine baskets, the leading results sat at 75-79 and the results the client objected to sat at
    /// 24-40, with very little in between; a floor at 45 calls the first group strong and the second weak
    /// without having to split anything close.
    ///
    /// Zero switches the whole mechanism off and restores the previous behaviour of stopping at the first
    /// full batch, whatever is in it.
    /// </summary>
    public int StrongMatchPercentage { get; init; } = 45;

    /// <summary>
    /// How many of the results must clear that floor before a full batch is accepted as finished.
    ///
    /// All four of them. The complaint being answered was three strong results followed by a weak one, so
    /// a bar of three is exactly the bar that permits it: measured on 26 November 2026 at three, the
    /// Eastern European basket returned 83, 75, 49 and 39 and stopped after six of its thirty-two
    /// candidates, because three results had already cleared the floor.
    ///
    /// The cost is bounded by MaxPageReadsWhenWeak, and it is paid only on the baskets where no fourth
    /// strong recipe has been found yet. A batch of four strong results stops after one wave of six, as it
    /// always did.
    ///
    /// Set to 0 to switch the mechanism off, or lower to tolerate a weak result in exchange for fewer page
    /// reads on difficult baskets.
    /// </summary>
    public int MinimumStrongMatches { get; init; } = 4;

    /// <summary>
    /// The most pages one search may read while it is still looking for a strong enough batch.
    ///
    /// This is the cost ceiling on the whole mechanism. A strong batch never reaches it -- the search stops
    /// at the fourth acceptance as it always did, around 12 pages -- so this is spent only on the baskets
    /// that were returning a weak result anyway. 24 is two more waves than the median search already reads,
    /// against a median of 36 candidates found per search, so it looks at most of what was discovered
    /// without ever fanning out to all of it.
    ///
    /// No further searching is involved and no provider credits are spent: these candidates were already
    /// found and paid for by the four queries.
    ///
    /// Distinct from MaxPagesRead, which caps the candidate list: this caps the reads spent improving a
    /// batch that is already full. A batch that cannot even be filled is not bounded by this at all, and
    /// reads the list to its end, because three recipes is a worse answer to the customer than a fourth
    /// found on the thirtieth page.
    /// </summary>
    public int MaxPageReadsWhenWeak { get; init; } = 30;

    /// <summary>
    /// The match percentage below which a result is not worth a place at all, whatever else recommends it.
    ///
    /// Deliberately lower than StrongMatchPercentage, because the two answer different questions. The
    /// strong-match floor decides whether to keep searching; this decides what to do when the only way to
    /// fill the batch with four different dinners is to include something poor. Between the two numbers
    /// variety wins -- a 43 that is a different dinner stays, because giving it up to reinstate an 83 of a
    /// dish already in the batch is the repeated batch the client objected to. Below this number it does
    /// not: measured on 26 November 2026 the diversity rule put a cream cheese French toast casserole at
    /// 21 into a French dinner basket, and beetroot dumplings using 29% of the basket at 31 into an
    /// Eastern European one, each having turned down a strong page of a dish already in hand.
    ///
    /// Zero switches that repair off and lets variety win at any price.
    /// </summary>
    public int MinimumShownPercentage { get; init; } = 40;

    /// <summary>
    /// Whether a recipe must actually contain the main ingredient the customer asked about. On by default:
    /// a brisket search that returns a taco casserole is worse than one that returns less.
    /// </summary>
    public bool RequireMainIngredient { get; init; } = true;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}

public sealed class EdamamOptions
{
    public string AppId { get; init; } = string.Empty;
    public string AppKey { get; init; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AppId) &&
        !string.IsNullOrWhiteSpace(AppKey);
}

public sealed class CommercialImageOptions
{
    public bool Enabled { get; init; } = true;
    public bool AllowUnverifiedForTesting { get; init; }
    public bool AllowUnverifiedPublisherImagesForPrototype { get; init; }
    public int MaxCandidates { get; init; } = 8;
    public int MaxResponseBytes { get; init; } = 2 * 1024 * 1024;
    public bool CacheEnabled { get; init; } = true;
    public int CacheDurationHours { get; init; } = 168;
    public int CacheMaxEntries { get; init; } = 500;
    public string[] AllowedProviders { get; init; } =
        ["WikimediaCommons", "Pexels", "Pixabay"];
}

public sealed class RecipeCacheOptions
{
    public bool Enabled { get; init; }
    public bool ProviderPermissionConfirmed { get; init; }
    public int DurationHours { get; init; } = 168;
    public int MaxEntries { get; init; } = 500;

    public bool CanStoreProviderData => Enabled && ProviderPermissionConfirmed;
}
