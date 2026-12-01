using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// PLATE live acceptance runner.
//
// One runner for every scope: all 36 baskets, a list of ids, a tag, with repeats. It drives the real API
// over HTTP, so it exercises the contract the app sends rather than any internal seam.
//
// Two things it deliberately does not do. It does not judge a result with the classifier being tested --
// cooking time, diet, allergens and dish form are re-checked here from the publisher evidence in the
// response, with this file's own word lists. And it does not police the credit budget itself: a single API
// call fans out into planned, retry and fallback batches, so the ceiling is enforced inside the server by
// SerperCreditLedger. The runner sets it, reads it back, and stops when the server says it is spent.

var options = Args.Parse(args);
if (options is null)
{
    Args.PrintUsage();
    return 2;
}

var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
var fixtures = Fixtures.Load();
var selected = Fixtures.Select(fixtures, options);
if (selected.Count == 0)
{
    Console.Error.WriteLine("No baskets matched the selection.");
    return 2;
}

var status = await Api.StatusAsync(http, options.BaseUrl);
if (status is null)
{
    Console.Error.WriteLine($"No API at {options.BaseUrl}. Start the instance first.");
    return 2;
}

Console.WriteLine($"API      : {options.BaseUrl}");
Console.WriteLine($"provider : {status["recipeProvider"]} (configured: {status["recipeProviderConfigured"]})");
Console.WriteLine($"credits  : {status["serperCreditsUsed"]} used, ceiling {status["serperCreditCeiling"]}");
Console.WriteLine($"baskets  : {selected.Count} x {options.Repeat} run(s)");
Console.WriteLine();

var runningBuild = status["buildId"]?.GetValue<string>() ?? "";
Console.WriteLine($"build    : {runningBuild} ({status["environment"]}, planning {status["planningMode"]})");
if (options.ExpectBuild is { Length: > 0 } expected &&
    !expected.Equals(runningBuild, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine(
        $"Refusing to run: the API reports build {runningBuild}, not {expected}. " +
        "Rebuild and restart the instance before spending credits.");
    return 2;
}

var ceiling = status["serperCreditCeiling"]?.GetValue<int>() ?? 0;
if (ceiling <= 0)
{
    Console.Error.WriteLine(
        "Refusing to run: the API reports no Serper ceiling. Start it with " +
        "RecipeCatalog__GoogleSearch__MaxTotalCredits set, so the budget is enforced before each request.");
    return 2;
}

var results = new List<BasketResult>();
foreach (var basket in selected)
{
    for (var attempt = 1; attempt <= options.Repeat; attempt++)
    {
        var before = await Api.CreditsAsync(http, options.BaseUrl);
        if (ceiling - before < options.ReserveCredits)
        {
            Console.WriteLine($"stopping: {before} of {ceiling} credits used, less than {options.ReserveCredits} left.");
            goto done;
        }

        var result = await Runner.RunAsync(http, options.BaseUrl, basket, attempt);
        result.CreditsUsed = await Api.CreditsAsync(http, options.BaseUrl) - before;
        results.Add(result);
        Console.WriteLine(result.OneLine());
    }
}

done:
var totalCredits = await Api.CreditsAsync(http, options.BaseUrl);
Directory.CreateDirectory(options.OutputDirectory);
var jsonPath = Path.Combine(options.OutputDirectory, "live-acceptance.json");
var markdownPath = Path.Combine(options.OutputDirectory, "live-acceptance.md");
File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
File.WriteAllText(markdownPath, Report.Markdown(results, options, totalCredits, ceiling));

Console.WriteLine();
Console.WriteLine($"passed {results.Count(r => r.Passed)} of {results.Count}; credits used {totalCredits} of {ceiling}");
Console.WriteLine($"json     : {jsonPath}");
Console.WriteLine($"markdown : {markdownPath}");
return results.All(r => r.Passed) ? 0 : 1;

// ---------------------------------------------------------------------------------------------------

internal sealed record Options(
    string BaseUrl,
    IReadOnlyList<string> Ids,
    string? Tag,
    string? Difficulty,
    int Repeat,
    int ReserveCredits,
    string OutputDirectory,
    /// <summary>Refuse to run unless the API reports this compilation. A stale binary once cost a whole
    /// investigation's worth of wrong conclusions.</summary>
    string? ExpectBuild = null);

internal static class Args
{
    public static Options? Parse(string[] args)
    {
        var baseUrl = "http://127.0.0.1:5070";
        var ids = new List<string>();
        string? tag = null, difficulty = null;
        var repeat = 1;
        var reserve = 20;
        var output = Path.Combine(AppContext.BaseDirectory, "reports");
        string? expectBuild = null;

        for (var i = 0; i < args.Length; i++)
        {
            var next = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--base-url" when next is not null: baseUrl = next; i++; break;
                case "--baskets" when next is not null: ids.AddRange(next.Split(',', StringSplitOptions.RemoveEmptyEntries)); i++; break;
                case "--tag" when next is not null: tag = next; i++; break;
                case "--difficulty" when next is not null: difficulty = next; i++; break;
                case "--repeat" when next is not null && int.TryParse(next, out var r): repeat = Math.Max(1, r); i++; break;
                case "--reserve-credits" when next is not null && int.TryParse(next, out var c): reserve = Math.Max(0, c); i++; break;
                case "--out" when next is not null: output = next; i++; break;
                case "--expect-build" when next is not null: expectBuild = next; i++; break;
                case "--help" or "-h": return null;
                default: Console.Error.WriteLine($"Unknown argument: {args[i]}"); return null;
            }
        }

        return new Options(baseUrl.TrimEnd('/'), ids, tag, difficulty, repeat, reserve, output, expectBuild);
    }

    public static void PrintUsage() => Console.WriteLine("""
        PLATE live acceptance runner

          --base-url <url>         API to drive (default http://127.0.0.1:5070)
          --baskets <id,id,...>    specific basket ids; omit for every basket
          --tag <group>            cuisine | filters | negative
          --difficulty <level>     basic | hard
          --repeat <n>             independent runs per basket (default 1)
          --reserve-credits <n>    stop when fewer than this many remain (default 20)
          --out <dir>              where the json and markdown reports are written
          --expect-build <id>      refuse to run unless /api/status reports this build

        The Serper ceiling is enforced by the API, not here. Start it with
        RecipeCatalog__GoogleSearch__MaxTotalCredits set, or this runner refuses.
        """);
}

internal sealed class Basket
{
    public string Id { get; set; } = "";
    public string Difficulty { get; set; } = "basic";
    public string Group { get; set; } = "cuisine";
    public JsonObject Request { get; set; } = new();
    public JsonObject Expected { get; set; } = new();
}

internal static class Fixtures
{
    public static List<Basket> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "plate-api-test-baskets.json");
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var baskets = new List<Basket>();
        foreach (var entry in root["baskets"]!.AsArray())
        {
            var o = entry!.AsObject();
            baskets.Add(new Basket
            {
                Id = o["id"]!.GetValue<string>(),
                Difficulty = o["difficulty"]?.GetValue<string>() ?? "basic",
                Group = o["group"]?.GetValue<string>() ?? "cuisine",
                Request = o["request"]!.AsObject().DeepClone().AsObject(),
                Expected = (o["expected"] ?? new JsonObject()).DeepClone().AsObject(),
            });
        }

        return baskets;
    }

    public static List<Basket> Select(List<Basket> all, Options options)
    {
        IEnumerable<Basket> chosen = all;
        if (options.Ids.Count > 0)
        {
            chosen = options.Ids
                .Select(id => all.FirstOrDefault(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                .Where(b => b is not null)!;
        }

        if (options.Tag is not null)
        {
            chosen = chosen.Where(b => b.Group.Equals(options.Tag, StringComparison.OrdinalIgnoreCase));
        }

        if (options.Difficulty is not null)
        {
            chosen = chosen.Where(b => b.Difficulty.Equals(options.Difficulty, StringComparison.OrdinalIgnoreCase));
        }

        return chosen.ToList();
    }
}

internal static class Api
{
    public static async Task<JsonObject?> StatusAsync(HttpClient http, string baseUrl)
    {
        try
        {
            var body = await http.GetStringAsync($"{baseUrl}/api/status");
            return JsonNode.Parse(body)?.AsObject();
        }
        catch
        {
            return null;
        }
    }

    public static async Task<int> CreditsAsync(HttpClient http, string baseUrl)
    {
        var status = await StatusAsync(http, baseUrl);
        return status?["serperCreditsUsed"]?.GetValue<int>() ?? 0;
    }
}

internal sealed class BasketResult
{
    public string Id { get; set; } = "";
    public int Attempt { get; set; }
    public JsonObject Request { get; set; } = new();
    public string? Error { get; set; }
    public int Status { get; set; }
    public long LatencyMs { get; set; }
    public int CreditsUsed { get; set; }
    public List<RecipeRow> Recipes { get; set; } = [];
    public int ExpectedPosition { get; set; } = -1;
    public bool TopOne => ExpectedPosition == 0;
    public bool TopFour => ExpectedPosition is >= 0 and < 4;
    public List<string> Violations { get; set; } = [];
    public string FailureKind { get; set; } = "";
    /// <summary>
    /// An empty batch is a legitimate answer for a case that only judges the filters -- the 15 minute
    /// case is written to accept it. The runner records what the API said either way, so the message is
    /// not an error on its own; only a violation is.
    /// </summary>
    public bool Passed => Violations.Count == 0;

    public string OneLine()
    {
        var mark = Passed ? "PASS" : "FAIL";
        var where = ExpectedPosition >= 0 ? $"#{ExpectedPosition + 1}" : "absent";
        return $"  {mark} {Id,-38} {LatencyMs,6}ms {CreditsUsed,3}cr  expected={where}  " +
               (Violations.Count > 0 ? string.Join("; ", Violations.Take(2)) : Error ?? "");
    }
}

internal sealed class RecipeRow
{
    public string Title { get; set; } = "";
    public string? Url { get; set; }
    public string? Cuisine { get; set; }
    public string? CuisineStanding { get; set; }
    public string? PublisherCategory { get; set; }
    public int CookingMinutes { get; set; }
    public int? PrepMinutes { get; set; }
    public int? CookMinutes { get; set; }
    public int IngredientMatch { get; set; }
    public List<string> Ingredients { get; set; } = [];
}
