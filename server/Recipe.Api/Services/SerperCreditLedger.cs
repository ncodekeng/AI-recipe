namespace Recipe.Api.Services;

/// <summary>
/// How many Serper queries this process has issued, and a ceiling it will not cross.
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
        }
    }

    /// <summary>
    /// Claims <paramref name="queries"/> credits, or refuses the lot. Refusing rather than trimming is
    /// deliberate: a half-funded search would come back short and look like a search-quality result, and
    /// the whole point of the budget is that it fails loudly instead.
    /// </summary>
    public bool TryClaim(int queries, out string refusal)
    {
        refusal = string.Empty;
        if (queries <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            if (Ceiling > 0 && _used + queries > Ceiling)
            {
                refusal =
                    $"Serper credit ceiling reached: {_used} of {Ceiling} used, and this search needs " +
                    $"{queries} more. No further provider requests will be made.";
                return false;
            }

            _used += queries;
            return true;
        }
    }
}

/// <summary>Raised when a search would cross the configured Serper ceiling.</summary>
public sealed class SerperBudgetExhaustedException(string message) : Exception(message);
