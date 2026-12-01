namespace Recipe.Api.Models;

public sealed record ServiceStatusResponse(
    string Status,
    string AiProvider,
    bool AzureConfigured,
    string RecipeProvider,
    bool RecipeProviderConfigured,
    /// <summary>Serper queries issued by this process, and the ceiling if one is set. Zero means no cap.</summary>
    int SerperCreditsUsed = 0,
    int SerperCreditCeiling = 0,
    /// <summary>
    /// The compilation this process is running, and the environment it believes it is in. A stale binary
    /// once produced a whole investigation's worth of wrong conclusions, so the runner checks this before
    /// it spends anything.
    /// </summary>
    string BuildId = "",
    string Environment = "",
    string PlanningMode = "");
