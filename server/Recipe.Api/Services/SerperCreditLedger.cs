namespace Recipe.Api.Services;

/// <summary>
/// How many Serper credits this process has spent, and a ceiling it will not cross.
///
/// Credits, not queries. It counted one per planned query, and a query is not a request: in Combined mode
/// each query asks the web index and the image index, which is two billable requests, so a ceiling of 23
/// would have permitted 46. The shipped configuration is ImageSearch and asks one endpoint, which is why
/// the recorded rate of four credits per search was right -- the error was latent, and it would have
/// arrived with the mode that costs twice as much.
///
/// What a request costs is Serper's business, not ours to assume, so the claim is reconciled against the
/// number Serper itself reports in each response and a divergence is logged rather than guessed at.
///
/// A benchmark runner cannot enforce a credit budget from outside: one API call can fan out into a planned
/// batch, a retry and a quality fallback, and all of that happens inside the request. The only place a hard
/// limit can be honoured before each provider request is next to the provider.
///
/// Off unless a ceiling is configured, so ordinary running is unchanged. It is a spending guard, not a
/// search behaviour: nothing here touches which queries are chosen or how results are ranked.
/// </summary>
public sealed class SerperCreditLedger
{
    private readonly object _gate = new();
    private int _used;
    private int _reported;

    /// <summary>Zero means no ceiling.</summary>
    public int Ceiling { get; private set; }

    public int Used
    {
        get
        {
            lock (_gate)
            {
                return _used;
            }
        }
    }

    /// <summary>
    /// What Serper said its own responses cost, where it said. Zero means nothing has reported, which is
    /// not the same as free: an older response shape carries no count.
    /// </summary>
    public int Reported
    {
        get
        {
            lock (_gate)
            {
                return _reported;
            }
        }
    }

    public int Remaining
    {
        get
        {
            lock (_gate)
            {
                return Ceiling <= 0 ? int.MaxValue : Math.Max(0, Ceiling - _used);
            }
        }
    }

    /// <summary>Sets the ceiling and clears the count, for a benchmark run that owns the process.</summary>
    public void Begin(int ceiling)
    {
        lock (_gate)
        {
            Ceiling = Math.Max(0, ceiling);
            _used = 0;
            _reported = 0;
        }
    }

    /// <summary>
    /// Claims <paramref name="credits"/>, or refuses the lot. Refusing rather than trimming is deliberate:
    /// a half-funded search would come back short and look like a search-quality result, and the whole
    /// point of the budget is that it fails loudly instead.
    /// </summary>
    public bool TryClaim(int credits, out string refusal)
    {
        refusal = string.Empty;
        if (credits <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            if (Ceiling > 0 && _used + credits > Ceiling)
            {
                refusal =
                    $"Serper credit ceiling reached: {_used} of {Ceiling} used, and this search needs " +
                    $"{credits} more. No further provider requests will be made.";
                return false;
            }

            _used += credits;
            return true;
        }
    }

    /// <summary>
    /// Records what Serper said one response cost. Reported separately from the claim rather than replacing
    /// it: the ceiling has to be honoured before the request goes out, and this arrives after.
    /// </summary>
    public void RecordReported(int credits)
    {
        if (credits <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _reported += credits;
        }
    }
}

/// <summary>Raised when a search would cross the configured Serper ceiling.</summary>
public sealed class SerperBudgetExhaustedException(string message) : Exception(message);
