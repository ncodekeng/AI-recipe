using System.Text;

/// <summary>The run, written so it can be read without the JSON beside it.</summary>
internal static class Report
{
    public static string Markdown(
        IReadOnlyList<BasketResult> results,
        Options options,
        int creditsUsed,
        int ceiling)
    {
        var text = new StringBuilder();
        text.AppendLine("# PLATE live acceptance run");
        text.AppendLine();
        text.AppendLine($"- API: `{options.BaseUrl}`");
        text.AppendLine($"- Baskets: {results.Select(r => r.Id).Distinct().Count()}, runs: {results.Count}");
        text.AppendLine($"- Passed: **{results.Count(r => r.Passed)} of {results.Count}**");
        text.AppendLine($"- Serper credits: **{creditsUsed}** of a {ceiling} ceiling");
        if (results.Count > 0)
        {
            var ordered = results.Select(r => r.LatencyMs).OrderBy(ms => ms).ToList();
            text.AppendLine($"- Latency: median {ordered[ordered.Count / 2]}ms, max {ordered[^1]}ms");
            text.AppendLine($"- Expected dish first: {results.Count(r => r.TopOne)} / in four: {results.Count(r => r.TopFour)}");
        }

        text.AppendLine();
        text.AppendLine("| Basket | Result | Expected at | Latency | Credits | Failure kind |");
        text.AppendLine("|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            var where = r.ExpectedPosition >= 0 ? $"#{r.ExpectedPosition + 1}" : "absent";
            text.AppendLine(
                $"| {r.Id} | {(r.Passed ? "pass" : "**fail**")} | {where} | {r.LatencyMs}ms | {r.CreditsUsed} | {(r.FailureKind.Length == 0 ? "-" : r.FailureKind)} |");
        }

        foreach (var r in results)
        {
            text.AppendLine();
            text.AppendLine($"## {r.Id}" + (r.Attempt > 1 ? $" (run {r.Attempt})" : string.Empty));
            text.AppendLine();
            text.AppendLine($"Request: `{r.Request.ToJsonString()}`");
            text.AppendLine();
            if (r.Error is not null)
            {
                text.AppendLine($"API said: {r.Error}");
                text.AppendLine();
            }

            if (r.Recipes.Count > 0)
            {
                text.AppendLine("| # | Recipe | Publisher | Cuisine | Category | Total | Match |");
                text.AppendLine("|---|---|---|---|---|---|---|");
                for (var i = 0; i < r.Recipes.Count; i++)
                {
                    var recipe = r.Recipes[i];
                    var host = Uri.TryCreate(recipe.Url, UriKind.Absolute, out var uri) ? uri.Host : "-";
                    text.AppendLine(
                        $"| {i + 1} | {recipe.Title} | {host} | {recipe.Cuisine} ({recipe.CuisineStanding}) | " +
                        $"{recipe.PublisherCategory ?? "-"} | {recipe.CookingMinutes}m | {recipe.IngredientMatch}% |");
                }

                text.AppendLine();
            }

            if (r.Violations.Count > 0)
            {
                text.AppendLine("Violations:");
                foreach (var violation in r.Violations)
                {
                    text.AppendLine($"- {violation}");
                }
            }
            else if (r.Error is null)
            {
                text.AppendLine("No mandatory filter violations.");
            }
        }

        return text.ToString();
    }
}
