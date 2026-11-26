namespace Recipe.Api.Options;

public sealed class UsageControlOptions
{
    public const string SectionName = "UsageControl";

    public bool Enabled { get; init; } = true;
    public bool AiEnabled { get; init; } = true;
    public bool AllowTestReset { get; init; }
    public int DailyScanLimit { get; init; } = 10;
    public int DailyRecipeLimit { get; init; } = 300;
    public decimal EstimatedScanCostUsd { get; init; } = 0.02m;
    public decimal EstimatedRecipeCostUsd { get; init; } = 0.05m;

    /// <summary>
    /// One recipe's cooking guide, written when the customer opens it rather than during the search.
    ///
    /// Lower than a whole search because it is one dish instead of four: measured on 26 November 2026 the
    /// batched call for four guides was the single largest cost in a search. A customer who opens one
    /// recipe now pays for one guide; the three they did not open are never written.
    /// </summary>
    public decimal EstimatedCookingGuideCostUsd { get; init; } = 0.012m;

    /// <summary>
    /// How many cooking guides one client may be written in a UTC day.
    ///
    /// The real bound on guides is that a client may only ask for one about a recipe its own search
    /// returned, and a search returns at most five -- so this cannot be the first line of defence and is
    /// not meant to be. It is the second: a cap that holds even if the first is wrong, and that keeps one
    /// client from taking a visible share of the global budget. 60 is twelve searches with every recipe
    /// opened, or sixty searches with one opened each, against a daily recipe allowance of 300.
    /// </summary>
    public int DailyCookingGuideLimit { get; init; } = 60;

    public decimal GlobalDailyBudgetUsd { get; init; } = 50m;
}
