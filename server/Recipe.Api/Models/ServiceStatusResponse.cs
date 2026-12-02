namespace Recipe.Api.Models;

public sealed record ServiceStatusResponse(
    string Status,
    string AiProvider,
    bool AzureConfigured,
    string RecipeProvider,
    bool RecipeProviderConfigured,
    /// <summary>
    /// Serper credits claimed by this process, and the ceiling if one is set. Zero means no cap.
    ///
    /// Claimed, which is one per billable request rather than one per planned query: a query asks every
    /// endpoint the discovery mode uses. SerperCreditsReported is what Serper itself said those requests
    /// cost, where it said -- zero until a response carries the figure. The two are reported separately
    /// because the claim has to be made before a request goes out and the charge is only known after.
    /// </summary>
    int SerperCreditsUsed = 0,
    int SerperCreditCeiling = 0,
    int SerperCreditsReported = 0,
    /// <summary>
    /// The compilation this process is running, and the environment it believes it is in. A stale binary
    /// once produced a whole investigation's worth of wrong conclusions, so the runner checks this before
    /// it spends anything.
    /// </summary>
    string BuildId = "",
    string Environment = "",
    string PlanningMode = "");
