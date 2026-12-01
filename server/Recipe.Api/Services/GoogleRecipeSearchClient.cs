using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Recipe.Api.Models;
using Recipe.Api.Options;

namespace Recipe.Api.Services;

/// <summary>
/// Finds recipes by searching for pages and then reading them, in that order.
///
/// The Azure path does both in one breath: a model is asked to search the web and write the recipes out in
/// the same response. Measured over 21 calls on 24 November 2026 that cost 14.3 seconds a call and 96-98%
/// of every search, because the time goes on generating 14-26KB of recipe prose a token at a time, and
/// because the calls run one after another -- two to five of them, a quarter of which were retries for
/// unreadable JSON. It also drifts: three searches for beef brisket returned a beef burger, savoury mince,
/// stroganoff, stir fry, roast beef and a taco casserole, and no brisket at all.
///
/// Here the two halves are separated and each is done by the thing that is good at it. A search engine
/// finds pages in about a second. Publishers state their own titles, ingredients, timings and servings in
/// schema.org markup that costs nothing to parse and cannot drift, because the page either says brisket or
/// it does not. Nothing is asked to invent a URL, and no recipe is claimed without the page being read.
///
/// What is deliberately not here is the cooking method. It is the publisher's own writing, so it is never
/// copied: recipes leave here with no steps at all. CookingGuideWriter then writes PLATE's own guide for the
/// same dish, after ranking, so the method a customer reads is ours and the facts around it are the
/// publisher's. Keeping the two apart is also what lets a dish survive a failed guide: the ingredients,
/// timings and photo are already real, so the recipe is still worth returning without one.
/// </summary>
public sealed class GoogleRecipeSearchClient(
    IRecipeDiscoveryProvider discovery,
    PublisherRecipePageClient publisherPages,
    IngredientNormalizer normalizer,
    RecipeRankingService ranking,
    LlmQueryPlanner llmQueries,
    IOptions<RecipeCatalogOptions> options,
    IOptions<FoodAiOptions> foodAiOptions,
    ILogger<GoogleRecipeSearchClient> logger)
{
    private readonly GoogleSearchOptions _options = options.Value.GoogleSearch;
    private readonly QueryPlanningOptions _planning = foodAiOptions.Value.QueryPlanning;

    /// <summary>Below this a page is a fragment, an index or an advert, not a recipe.</summary>
    private const int MinimumIngredientLines = 3;

    public bool IsConfigured => discovery.IsConfigured;

    public async Task<RecipeGenerationResponse> FindRecipesAsync(
        GenerateRecipesRequest request,
        CancellationToken cancellationToken)
    {
        var target = Math.Clamp(request.MaxRecipes, 1, 12);

        // "Show more results" sends back the ids of everything already on screen. A recipe's id is the hash
        // of its source URL, so a candidate can be recognised as already-seen straight from the search
        // result, before its page is fetched -- the cheapest possible place to drop it.
        var alreadyShown = request.RecentlyShownRecipeIds.ToHashSet();
        var continuation = alreadyShown.Count > 0;

        // And the plan moves on. The ids alone would only empty the batch: the planner would return the same
        // four queries, discovery the same pages, and every one of them would be filtered out. The plan is
        // longer than one batch precisely so there is somewhere else to look.
        var batchesAlready = continuation ? Math.Max(1, alreadyShown.Count / target) : 0;

        // Which of the basket to actually search for. A basket is whatever came off a fridge shelf, in no
        // useful order, so the strongest few are chosen rather than the first few: one substantial protein,
        // then staple bases, then useful produce, and never the salt. The Azure and Edamam paths have always
        // done this; leaving it out here meant a basket of salt, olive oil, water, chicken thighs and rice
        // searched for "salt olive oil water" and returned marinated olives and an olive oil bread dip.
        var searchFocus = normalizer.SelectRecipeSearchFocus(
            request.Ingredients,
            maxCount: 3,
            mainIngredient: request.MainIngredient);

        var planning = System.Diagnostics.Stopwatch.StartNew();
        var queries = RecipeSearchPlanner.Plan(
            request,
            _options.MaxQueries,
            batchesAlready * _options.MaxQueries,
            searchFocus,
            normalizer,
            CarrierRetentionMode(_planning));

        // The deterministic plan is always computed first, so a model is an upgrade on something that
        // already works rather than a dependency. Under investigation: see QueryPlanningOptions.
        var planSource = "deterministic";
        var plannerTokens = 0;
        var plannerCostUsd = 0m;
        var plannerMs = 0L;
        string? plannerInvalid = null;
        var fallbackFired = "no";

        // Counted separately, because they answer different questions and one number cannot. A model can
        // be asked and refused; a fallback can fire and its plan still be rejected; a retry can run a
        // second batch of searches that costs credits whether or not its results are kept. Reporting
        // "plans used = 0" beside a model bill is what made the last benchmark unreadable.
        var modelRequests = 0;
        var modelAccepted = 0;
        var modelRejected = 0;
        var fallbackActivations = 0;
        var extraBatches = 0;
        var searchQueries = 0;
        if (_planning.UsesLlm && llmQueries.IsConfigured && batchesAlready == 0)
        {
            var choice = _planning.IsHybrid
                ? QueryPlanChoice.For(request, normalizer, queries, _planning.ComplexBasketSize)
                : new QueryPlanChoice.Decision(true, "llm");

            if (choice.AskTheModel)
            {
                var suggested = await llmQueries.PlanAsync(request, _options.MaxQueries, cancellationToken);
                modelRequests++;
                if (suggested.Queries.Count > 0) { modelAccepted++; } else { modelRejected++; }
                plannerTokens = suggested.PromptTokens + suggested.CompletionTokens;
                plannerCostUsd = suggested.EstimatedCostUsd;
                plannerMs = suggested.ElapsedMs;
                plannerInvalid = suggested.ValidationFailure;
                if (suggested.Queries.Count > 0)
                {
                    queries = suggested.Texts;
                    planSource = choice.Reason;
                }
                else
                {
                    // A model that cannot answer, or answers badly, makes the search ordinary not failed.
                    planSource = $"{choice.Reason} (fell back)";
                }
            }
        }

        var planningMs = planning.ElapsedMilliseconds;
        logger.LogInformation(
            "QUERY PLAN mode={Mode} source={Source} queries={Count} elapsed={ElapsedMs}ms "
            + "llmMs={LlmMs} tokens={Tokens} costUsd={CostUsd:F5} invalid={Invalid} serperCredits={Credits} "
            + "text={Queries}",
            _planning.Mode,
            planSource,
            queries.Count,
            planningMs,
            plannerMs,
            plannerTokens,
            plannerCostUsd,
            plannerInvalid ?? "none",
            queries.Count,
            // The queries themselves. Their absence made "which queries did it run" unanswerable from a
            // log, which is the first thing any search investigation needs.
            string.Join(" | ", queries.Select(query => query.Length > 60 ? query[..60] : query)));

        if (queries.Count == 0)
        {
            // The plan is exhausted. For a continuation that is the end of the list, not a failure.
            return continuation
                ? Nothing()
                : throw new RecipeSafetyException(
                    "The recipe search could not be planned. Try different ingredients or restrictions.");
        }

        searchQueries += queries.Count;
        var candidates = await discovery.DiscoverAsync(queries, _options.ResultsPerQuery, cancellationToken);

        // Listing pages are dropped before anything is fetched. An index page titled "Beef brisket recipes"
        // was 3 of the 33 candidates in the measured run, and each one would otherwise cost a page read to
        // discover it holds no single recipe.
        var worthReading = candidates
            .Where(candidate => !RecipeDishConcept.IsListingPage(candidate.Title, candidate.Url))
            // A pinboard, a stock photo library or a supermarket page cannot hold a publisher recipe. Image
            // search finds plenty of all three, and each one would otherwise cost a page read to find out.
            .Where(candidate => !RecipeDishConcept.IsUnsuitableSource(candidate.Url))
            .Where(candidate => !alreadyShown.Contains(StableGuid(candidate.Url)))
            .Take(Math.Clamp(_options.MaxPagesRead, 1, 60))
            .ToList();

        if (worthReading.Count == 0)
        {
            if (continuation)
            {
                return Nothing();
            }

            throw new RecipeSafetyException(
                "The recipe search found no candidate pages to read. Try different ingredients or restrictions.");
        }

        var collected = await ReadUntilEnoughAsync(worthReading, request, target, cancellationToken);

        // A weak batch is worth asking a model about, where guessing beforehand was not. Off by default and
        // unbenchmarked; see QueryPlanningOptions. Applied to a later batch rather than the first, because
        // the first is what the customer is waiting for and this doubles the search.
        if (_planning.ResultQualityFallback &&
            llmQueries.IsConfigured &&
            (continuation || _planning.FallbackOnFirstBatch) &&
            planSource == "deterministic")
        {
            var verdict = BatchQuality.Assess(
                collected.Recipes, request, target, _planning,
                collected.Recipes.Select(recipe => Strength(recipe, request)).ToList());
            if (verdict.Weak)
            {
                // One attempt and no more. A second would double the search again for a customer who is
                // already waiting, and the first retry is where the evidence says the gain is.
                fallbackActivations++;
                var replanned = await llmQueries.PlanAsync(request, _options.MaxQueries, cancellationToken);
                modelRequests++;
                if (replanned.Queries.Count > 0) { modelAccepted++; } else { modelRejected++; }
                plannerTokens += replanned.PromptTokens + replanned.CompletionTokens;
                plannerCostUsd += replanned.EstimatedCostUsd;
                plannerMs += replanned.ElapsedMs;
                plannerInvalid ??= replanned.ValidationFailure;
                fallbackFired = verdict.Reason;
                if (replanned.Queries.Count > 0)
                {
                    logger.LogInformation(
                        "BATCH RETRY reason={Reason} had={Had} target={Target}",
                        verdict.Reason,
                        collected.Recipes.Count,
                        target);

                    extraBatches++;
                    searchQueries += replanned.Texts.Count;
                    var retried = await SearchAgainAsync(
                        replanned.Texts, request, target, alreadyShown, collected, cancellationToken);

                    // Only if it actually did better. A retry that finds less, or finds the same dinners
                    // again, keeps what was already in hand: a fallback having run is not a reason to
                    // throw away results that verified.
                    var acceptance = AcceptRetry(retried, collected, request);
                    if (acceptance.Accept)
                    {
                        collected = retried!;
                        planSource = $"retry: {verdict.Reason}";
                    }

                    logger.LogInformation(
                        "RETRY {Outcome} reason={Reason} had={Had} now={Now}",
                        acceptance.Accept ? "KEPT" : "DISCARDED: " + acceptance.Reason,
                        verdict.Reason,
                        collected.Recipes.Count,
                        retried?.Recipes.Count ?? 0);
                }
            }
        }

        if (collected.Recipes.Count == 0)
        {
            if (continuation)
            {
                return Nothing();
            }

            // "Cook with what I have" coming back empty is an ordinary answer, not an error: the customer
            // asked a narrow question and the honest reply is that nothing found needs no shopping. The
            // app shows that beside the results and offers the unfiltered search, so an error here would
            // replace a useful screen with a red box.
            if (request.OnlyUseAvailableIngredients)
            {
                return new RecipeGenerationResponse(
                    [],
                    "Google Search",
                    Notice,
                    "No recipe was found that needs nothing bought. Showing every practical match instead "
                    + "is one tap away.");
            }

            // Which of the three ways a search can come back empty, because they need different answers
            // from the customer. Pages were found and read in all three cases; what differs is why none
            // of them is worth showing, and only the first is "nothing was readable".
            //
            // The cuisine case used to be filled with a recipe from the wrong kitchen rather than left
            // empty -- a wrong answer is better than no answer, went the reasoning. It is not, when the
            // customer can simply be told that the filter is what emptied the batch and offered the
            // search without it.
            // The counters, before the throw. The pipeline summary below is logged only on the way out
            // with results, so an empty batch left no record of why it was empty -- which sent three
            // separate investigations to read counters belonging to a different, successful search and
            // conclude the message contradicted them. It never did.
            logger.LogInformation(
                "GOOGLE EMPTY read={Read} rejectedMainIngredient={Main} rejectedDuplicate={Duplicate} "
                + "rejectedThin={Thin} rejectedCuisine={Cuisine} rejectedBelowFloor={Floor} "
                + "rejectedIncomplete={Incomplete} rejectedCookingTime={Time} rejectedMealType={Meal} "
                + "rejectedInstruction={Instruction} cuisine={Requested} mealType={RequestedMeal}",
                collected.PagesRead,
                collected.RejectedMainIngredient,
                collected.RejectedDuplicate,
                collected.RejectedThin,
                collected.RejectedCuisine,
                collected.RejectedBelowFloor,
                collected.RejectedIncomplete,
                collected.RejectedCookingTime,
                collected.RejectedMealType,
                collected.RejectedInstruction,
                request.CuisinePreference,
                request.MealType);

            throw new RecipeSafetyException(
                collected.RejectedMealType > 0 && !string.IsNullOrWhiteSpace(request.MealType)
                    ? $"No {request.MealType.ToLowerInvariant()} could be verified for what you have. The "
                      + "pages found were other kinds of dish. Try a different meal type, or Any."
                    : collected.RejectedCookingTime > 0 && request.MaxCookingMinutes > 0
                    ? $"No recipe could be confirmed to take {CookingTimeRules.Describe(request.MaxCookingMinutes)}. "
                      + "The pages found either state a longer time or do not say how long they take. Try "
                      + "allowing more time."
                    : collected.RejectedCuisine > 0 && !string.IsNullOrWhiteSpace(request.CuisinePreference)
                    ? $"No {request.CuisinePreference} recipe could be verified for what you have. The pages "
                      + "found were from other kitchens. Try searching without the cuisine filter."
                    : collected.RejectedBelowFloor > 0
                        ? "No recipe was found close enough to what you have to be worth cooking. Try "
                          + "adding an ingredient, or removing a restriction."
                        : "No page found could be read as a recipe for what you have. PLATE will not invent one.");
        }

        logger.LogInformation(
            "GOOGLE PIPELINE batch={Batch} queries={Queries} candidates={Candidates} fromImages={FromImages} "
            + "read={Read} accepted={Accepted} acceptedFromImages={AcceptedFromImages} "
            + "rejectedListing={RejectedListing} rejectedSource={RejectedSource} rejectedSeen={RejectedSeen} "
            + "rejectedMainIngredient={RejectedMain} rejectedDuplicate={RejectedDuplicate} "
            + "rejectedThin={RejectedThin} rejectedWeak={RejectedWeak} rejectedFamily={RejectedFamily} "
            + "rejectedCuisine={RejectedCuisine} rejectedBelowFloor={RejectedBelowFloor} "
            + "rejectedIncomplete={RejectedIncomplete} rejectedCookingTime={RejectedCookingTime} "
            + "rejectedMealType={RejectedMealType} rejectedInstruction={RejectedInstruction} "
            + "replaced={Replaced} relaxed={Relaxed} "
            + "families={Families} weakest={Weakest} planSource={PlanSource} fallback={Fallback} "
            + "llmTokens={LlmTokens} llmCostUsd={LlmCostUsd:F5} serperCredits={SerperCredits}",
            batchesAlready + 1,
            queries.Count,
            candidates.Count,
            candidates.Count(candidate => candidate.Source == RecipeCandidateSource.ImageSearch),
            collected.PagesRead,
            collected.Recipes.Count,
            collected.AcceptedFromImages,
            candidates.Count(candidate => RecipeDishConcept.IsListingPage(candidate.Title, candidate.Url)),
            candidates.Count(candidate => RecipeDishConcept.IsUnsuitableSource(candidate.Url)),
            candidates.Count(candidate => alreadyShown.Contains(StableGuid(candidate.Url))),
            collected.RejectedMainIngredient,
            collected.RejectedDuplicate,
            collected.RejectedThin,
            collected.RejectedWeak,
            collected.RejectedFamily,
            collected.RejectedCuisine,
            collected.RejectedBelowFloor,
            collected.RejectedIncomplete,
            collected.RejectedCookingTime,
            collected.RejectedMealType,
            collected.RejectedInstruction,
            collected.Replaced,
            collected.Relaxed,
            DishFamily.DistinctFamilies(collected.Recipes.Select(recipe => recipe.Title)),
            collected.Recipes.Count == 0 ? 0 : collected.Recipes.Min(recipe => Strength(recipe, request)),
            planSource,
            fallbackFired,
            plannerTokens,
            plannerCostUsd,
            searchQueries);

        // Written last, so it reports what happened rather than what was expected to. Each count answers
        // one question: how often the model was asked, how often its answer was usable, how often a weak
        // batch sent us back, and how many searches were actually paid for.
        logger.LogInformation(
            "SEARCH ACCOUNT planSource={PlanSource} modelRequests={ModelRequests} "
            + "modelAccepted={ModelAccepted} modelRejected={ModelRejected} "
            + "fallbackActivations={FallbackActivations} fallbackReason={FallbackReason} "
            + "extraBatches={ExtraBatches} serperCredits={SerperCredits} llmTokens={LlmTokens} "
            + "llmCostUsd={LlmCostUsd:F5} llmMs={LlmMs} invalid={Invalid} verified={Verified}",
            planSource,
            modelRequests,
            modelAccepted,
            modelRejected,
            fallbackActivations,
            fallbackFired,
            extraBatches,
            searchQueries,
            plannerTokens,
            plannerCostUsd,
            plannerMs,
            plannerInvalid ?? "none",
            collected.Recipes.Count);

        // A short batch says why it is short, in the notice the app shows above the results.
        //
        // The customer asked for four and is getting three, and that is a different thing from the search
        // having failed, so it is stated rather than left looking like a thin result. Both reasons get a
        // sentence, because they call for different things from the customer: a batch cut by the floor
        // means the pages found were poor matches for this basket, and a batch short of candidates means
        // there was nothing else readable to find. Measured on 26 November 2026 across three runs, the
        // Eastern European basket was short for the second reason in two runs out of three and the first
        // in the other -- and only the first had anything to say.
        var shortBatchNotice = collected.Recipes.Count >= target
            ? null
            : collected.RejectedBelowFloor > 0
                ? $"Showing {collected.Recipes.Count} of {target}: the other pages found were too far "
                  + "from what you have to be worth cooking, and PLATE will not pad a batch out with them."
                : $"Showing {collected.Recipes.Count} of {target}: that is every different dinner the "
                  + "search could verify for these ingredients.";

        return new RecipeGenerationResponse(collected.Recipes, "Google Search", Notice, shortBatchNotice);
    }

    /// <summary>
    /// One more pass with a different plan, keeping whatever the first pass already found.
    ///
    /// Everything the first pass accepted is excluded by URL and by publisher, so the retry adds rather
    /// than repeats. Returns null when it found nothing worth having.
    /// </summary>
    private async Task<Collected?> SearchAgainAsync(
        IReadOnlyList<string> queries,
        GenerateRecipesRequest request,
        int target,
        HashSet<Guid> alreadyShown,
        Collected first,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<Guid>(alreadyShown);
        foreach (var recipe in first.Recipes)
        {
            seen.Add(recipe.Id);
        }

        var candidates = await discovery.DiscoverAsync(queries, _options.ResultsPerQuery, cancellationToken);
        var worthReading = candidates
            .Where(candidate => !RecipeDishConcept.IsListingPage(candidate.Title, candidate.Url))
            .Where(candidate => !RecipeDishConcept.IsUnsuitableSource(candidate.Url))
            .Where(candidate => !seen.Contains(StableGuid(candidate.Url)))
            .Take(Math.Clamp(_options.MaxPagesRead, 1, 60))
            .ToList();
        if (worthReading.Count == 0)
        {
            return null;
        }

        var extra = await ReadUntilEnoughAsync(worthReading, request, target, cancellationToken);
        if (extra.Recipes.Count == 0)
        {
            return null;
        }

        // Merged, first pass first, one recipe per publisher and one per dish across both.
        var merged = first.Recipes.ToList();
        var domains = merged.Select(recipe => DomainOf(recipe.SourceUrl ?? string.Empty))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var recipe in extra.Recipes)
        {
            if (merged.Count >= target)
            {
                break;
            }

            if (merged.Any(existing => RecipeDishConcept.IsSameDish(existing.Title, recipe.Title)) ||
                !domains.Add(DomainOf(recipe.SourceUrl ?? string.Empty)))
            {
                continue;
            }

            merged.Add(recipe);
        }

        return first with
        {
            Recipes = merged,
            PagesRead = first.PagesRead + extra.PagesRead,
        };
    }

    private const string Notice =
        "Ingredients and timings are read from each publisher's own recipe data, and the cooking guide is "
        + "PLATE's own. Check the source page before cooking, and treat allergy information as unconfirmed.";

    /// <summary>
    /// An empty batch, for a "show more" that has run out of plan. Returning nothing is the honest answer:
    /// the alternative is an error for what is the ordinary end of a list, and the app already reads an
    /// empty batch as "that is everything we could verify for this search".
    /// </summary>
    private static RecipeGenerationResponse Nothing() => new([], "Google Search", Notice);

    /// <summary>
    /// Reads candidate pages a wave at a time and stops as soon as there are enough distinct dishes.
    ///
    /// A wave rather than one big fan-out, because the point is to pay for as few page reads as possible:
    /// with six workers and a target of four, the common case reads six pages and stops. Firing all
    /// twenty-four at once would be no faster to the fourth result and would hit twenty publishers who
    /// were never needed.
    /// </summary>
    private async Task<Collected> ReadUntilEnoughAsync(
        IReadOnlyList<RecipeCandidate> candidates,
        GenerateRecipesRequest request,
        int target,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.PageReadTimeoutSeconds, 3, 60)));

        var waveSize = Math.Clamp(_options.MaxConcurrentPageReads, 1, 10);
        var accepted = new List<RecipeSuggestion>();
        var domains = new List<string>();
        var usedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pagesRead = 0;
        var rejectedMain = 0;
        var rejectedDuplicate = 0;
        var rejectedThin = 0;
        var rejectedWeak = 0;
        var rejectedFamily = 0;
        var rejectedCuisine = 0;
        var rejectedBelowFloor = 0;
        var rejectedIncomplete = 0;
        var rejectedCookingTime = 0;
        var rejectedMealType = 0;
        var rejectedInstruction = 0;
        var excludedByInstruction = CustomInstructionRules.ExcludedDishFamilies(request.CustomInstructions);
        var replaced = 0;
        var relaxed = 0;
        var acceptedFromImages = 0;

        // Pages turned down only for repeating a dish family already in the batch. Kept rather than
        // discarded, because that rule is about which four results are best and is not worth returning
        // three for: if the candidates run out, the strongest of these come back in below.
        //
        // Nothing else is held. A page from the wrong kitchen and a page below the absolute floor are
        // both discarded outright, because neither may fill a batch under any circumstances -- which is
        // what makes those two rules enforceable rather than preferences.
        var held = new List<(RecipeSuggestion Recipe, string Domain, RecipeCandidateSource Source)>();

        // How many of the accepted recipes are worth the customer's evening, and how many pages may be read
        // chasing them.
        //
        // Measured on 26 November 2026 across the seventeen cuisine baskets: ten of the seventeen batches
        // contained a result 30 or more points below their own best, four results scored under 30%, and the
        // median search read 12 of the 36 candidates it had found. The weak result was never a choice
        // between it and something better -- the loop stopped at the fourth acceptance and the other
        // twenty-four candidates were never fetched. So a full batch is no longer the only reason to stop.
        //
        // The candidates are already in hand and cost nothing further to search for; reading more of them
        // costs page fetches, which is why the budget is bounded and configurable. A strong batch still
        // stops at the fourth page exactly as before, so the common case keeps the latency it had.
        var floor = Math.Clamp(_options.StrongMatchPercentage, 0, 100);
        var wantStrong = Math.Clamp(_options.MinimumStrongMatches, 0, target);

        // The absolute floor, applied at the moment a page is examined rather than patched up afterwards.
        //
        // It used to be a repair: a weak result could be accepted and then swapped out at the end if a
        // held-back page happened to be strong enough to justify breaking the diversity rule. That left
        // the floor conditional on there being something to swap in, which is how a batch still went out
        // with a 31 in it on 26 November 2026 while the report said nothing below 40 is ever shown. A bar
        // that holds only when a replacement exists is not a bar. Now nothing below it is ever accepted,
        // and a basket with only three recipes worth cooking returns three.
        var shownMinimum = Math.Clamp(_options.MinimumShownPercentage, 0, floor);
        var pageBudget = floor == 0 || wantStrong == 0
            ? waveSize * 2
            : Math.Clamp(_options.MaxPageReadsWhenWeak, waveSize, 60);

        bool EnoughInHand() =>
            accepted.Count >= target &&
            (wantStrong == 0 || StrongCount() >= wantStrong || pagesRead >= pageBudget);

        int StrongCount() => accepted.Count(recipe => Strength(recipe, request) >= floor);

        int WeakestIndex(int bar)
        {
            var worst = -1;
            var worstStrength = int.MaxValue;
            for (var index = 0; index < accepted.Count; index++)
            {
                var strength = Strength(accepted[index], request);
                if (strength < worstStrength)
                {
                    worst = index;
                    worstStrength = strength;
                }
            }

            // Only a result below the bar is worth displacing. Above it the batch is good enough and
            // churning its last place for one more point would spend page reads for nothing.
            return worstStrength < bar ? worst : -1;
        }

        for (var offset = 0; offset < candidates.Count && !EnoughInHand(); offset += waveSize)
        {
            var wave = candidates.Skip(offset).Take(waveSize).ToList();
            IReadOnlyList<PublisherPageRecipe>[] pages;
            try
            {
                pages = await Task.WhenAll(wave.Select(candidate =>
                    publisherPages.ReadPageRecipesAsync(candidate.Url, deadline.Token)));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The page-reading deadline, not the caller giving up. Whatever was accepted still stands.
                logger.LogWarning("Reading candidate pages passed the deadline; returning what was read.");
                break;
            }

            pagesRead += wave.Count;

            // Every page in the wave is examined, including once the batch is full: a full batch is only
            // still being read because it is weak, and the whole point is to find something better than
            // its weakest result. Bounding this loop by accepted.Count made the pages be fetched and then
            // thrown away unlooked-at, which cost the reads and bought nothing.
            for (var i = 0; i < wave.Count; i++)
            {
                var candidate = wave[i];
                var page = BestRecipeOnPage(pages[i]);
                if (page is null)
                {
                    rejectedThin++;
                    continue;
                }

                if (!MentionsMainIngredient(page, request))
                {
                    rejectedMain++;
                    continue;
                }

                // Two dinners, not two pages about one dinner. The URL dedup in discovery cannot see this:
                // four publishers writing up the same slow-cooked brisket are four distinct URLs. One
                // recipe per publisher for the same reason -- a page of results from one site reads as a
                // thin search even when every dish on it differs.
                //
                // Membership is tested without claiming the domain, because a page examined here may still
                // be turned down for being no better than what is already in hand, and a page that was not
                // kept must not block the publisher that might yet supply a better one.
                var domain = DomainOf(candidate.Url);
                if (accepted.Any(existing => RecipeDishConcept.IsSameDish(existing.Title, page.Title)) ||
                    usedDomains.Contains(domain))
                {
                    rejectedDuplicate++;
                    continue;
                }

                var suggestion = BuildSuggestion(candidate, page, request);

                // The chosen cooking time, enforced here rather than on the finished batch. A batch is
                // picked on relevance, so filtering it afterwards would only shorten the results by luck;
                // asking now means the search reads on through the candidates it already has and spends
                // the remaining page budget looking for a recipe that does fit.
                //
                // Strict by instruction: a page whose total time cannot be established is turned down,
                // because the limit is a constraint the customer set, not a preference to weigh. The
                // publisher's own total is preferred; prep plus cook stands in only when both are stated.
                var timing = CookingTimeRules.Assess(
                    request.MaxCookingMinutes, page.TotalMinutes, page.PrepMinutes, page.CookMinutes);
                if (!timing.Accepted)
                {
                    rejectedCookingTime++;
                    logger.LogInformation(
                        "REJECTED TIME limit={Limit} prep={Prep} cook={Cook} total={Total} verdict={Verdict} "
                        + "reason={Reason} {Title}",
                        request.MaxCookingMinutes,
                        page.PrepMinutes,
                        page.CookMinutes,
                        timing.TotalMinutes,
                        timing.Verdict,
                        timing.Reason,
                        suggestion.Title);
                    continue;
                }

                // A recipe whose publisher placed it in another kitchen is not what somebody who picked a
                // cuisine asked for, however well it fits the basket. Only a stated cuisine counts as a
                // mismatch; a page that states none is Unknown and goes on as normal.
                //
                // Discarded, not held: a batch is never filled out of this pile, so picking a cuisine can
                // never produce a result from a different one.
                if (CuisineFit.IsConfirmedMismatch(StandingOf(suggestion, request)))
                {
                    rejectedCuisine++;
                    continue;
                }

                // And whether it is the kind of thing that was asked for. Separate from cuisine and from
                // the component penalty: a French main course is French and is a whole dish, and is still
                // not a salad. Salad, soup and sandwich are shapes of dish and are judged strictly;
                // breakfast, lunch, dinner and snack are occasions and reject only a contradiction.
                //
                // Discarded rather than held, for the cuisine reason: a batch filled from the held pile
                // must never be able to produce the dish the customer ruled out.
                // A dish the customer ruled out in their own words. Only the unambiguous half of what they
                // wrote reaches here -- "not tacos" names a dish this codebase knows, "not too spicy" names
                // nothing and stays the search hint it always was.
                if (CustomInstructionRules.IsExcluded(suggestion.Title, excludedByInstruction))
                {
                    rejectedInstruction++;
                    logger.LogInformation(
                        "REJECTED INSTRUCTION excluded={Excluded} family={Family} {Title}",
                        string.Join(", ", excludedByInstruction),
                        DishFamily.Of(suggestion.Title) ?? "unknown",
                        suggestion.Title);
                    continue;
                }

                var mealFit = MealTypeFit.Assess(request.MealType, page.Category, page.Title);
                if (!mealFit.Accepted)
                {
                    rejectedMealType++;
                    logger.LogInformation(
                        "REJECTED MEALTYPE asked={Asked} category={Category} dish={Dish} standing={Standing} "
                        + "evidence={Evidence} reason={Reason} {Title}",
                        request.MealType,
                        page.Category,
                        CuisineDishes.DishNameFrom(page.Title) ?? "unknown",
                        MealTypeFit.Label(mealFit.Standing),
                        mealFit.Evidence,
                        mealFit.Reason,
                        suggestion.Title);
                    continue;
                }

                // And below the absolute floor nothing is worth a slot, whatever else recommends it.
                // Discarded for the same reason: a short batch of recipes worth cooking is the honest
                // answer, and the response says so.
                if (Strength(suggestion, request) < shownMinimum)
                {
                    rejectedBelowFloor++;
                    continue;
                }

                // "Cook with what I have" asked here rather than only after the search.
                //
                // The mode was a filter applied to the finished batch, and the batch is chosen on
                // relevance, so it could only succeed by luck -- measured on 26 November 2026 it returned
                // nothing at all, not for the client's three-item basket and not for a deliberately
                // well-stocked thirty-two-item kitchen either. Four recipes picked for how much of the
                // basket they use will almost always want one more thing bought.
                //
                // Asking while there are still candidates left is what makes the mode work: the search
                // reads on through what it has already found, looking for the pages that need nothing,
                // and the page budget bounds the cost. The promise itself is unchanged -- nothing
                // non-pantry missing, and no ingredient line too mangled to judge.
                if (request.OnlyUseAvailableIngredients && !NeedsNothingBought(suggestion, request))
                {
                    rejectedIncomplete++;
                    logger.LogInformation(
                        "REJECTED AVAILABLE missing={Missing} ingredients={Count} {Title}",
                        string.Join(", ", Match(suggestion, request).MissingIngredients.Take(6).Select(item => item.Name)),
                        suggestion.Ingredients.Count,
                        suggestion.Title);
                    continue;
                }

                if (accepted.Count < target)
                {
                    // One dinner per dish family. Deduplication has already removed the pages that are the
                    // same recipe; this is the separate question of whether the batch is four different
                    // things to cook. Measured on 26 November 2026 the client's basket passed dedup and
                    // returned two quesadillas and two fajitas, because one title said BBQ and the other
                    // did not.
                    if (DishFamily.AlreadyRepresented(suggestion.Title, accepted.Select(item => item.Title)))
                    {
                        rejectedFamily++;
                        held.Add((suggestion, domain, candidate.Source));
                        continue;
                    }

                    accepted.Add(suggestion);
                    domains.Add(domain);
                    usedDomains.Add(domain);
                    if (candidate.Source == RecipeCandidateSource.ImageSearch)
                    {
                        acceptedFromImages++;
                    }

                    // One line per acceptance, because the two new rules are about which four pages get
                    // in, and a batch that reads wrong has to be attributable to the page that took the
                    // slot rather than reasoned about from the four titles that survived.
                    logger.LogInformation(
                        "ACCEPTED {Position} at={Strength}% family={Family} standing={Standing} {Title}",
                        accepted.Count,
                        Strength(suggestion, request),
                        DishFamily.Of(suggestion.Title) ?? "unknown",
                        StandingOf(suggestion, request),
                        suggestion.Title);

                    continue;
                }

                // The batch is already full, so this page was only read because the batch is weak. It earns
                // a place by being better than the weakest result in it, which is what makes reading on
                // worth the fetch: the alternative is handing the customer a 27% because it happened to
                // verify fourth.
                var weakestIndex = WeakestIndex(floor);
                if (weakestIndex < 0 || Strength(suggestion, request) <= Strength(accepted[weakestIndex], request))
                {
                    rejectedWeak++;
                    continue;
                }

                // A stronger page that would leave the batch holding fewer different dinners is not an
                // improvement to the batch. Swapping a weak gratin for a strong one is allowed, because
                // the dinners in hand are unchanged; putting a second gratin in beside the first is not,
                // however strong it is. See DishFamily.KeepsBatchAsDiverse for why this has to be counted
                // rather than tested against the candidate alone.
                if (!DishFamily.KeepsBatchAsDiverse(
                        accepted.Select(item => (string?)item.Title),
                        weakestIndex,
                        suggestion.Title))
                {
                    rejectedFamily++;
                    held.Add((suggestion, domain, candidate.Source));
                    continue;
                }

                logger.LogInformation(
                    "BATCH IMPROVED dropped={Dropped} at={Was}% for={Kept} at={Now}%",
                    accepted[weakestIndex].Title,
                    Strength(accepted[weakestIndex], request),
                    suggestion.Title,
                    Strength(suggestion, request));

                usedDomains.Remove(domains[weakestIndex]);
                accepted[weakestIndex] = suggestion;
                domains[weakestIndex] = domain;
                usedDomains.Add(domain);
                replaced++;
                if (candidate.Source == RecipeCandidateSource.ImageSearch)
                {
                    acceptedFromImages++;
                }
            }
        }

        // The candidates ran out before the batch filled, and the only pages turned down were turned down
        // for repeating a dish family. The strongest of those is a better answer than a short batch, so
        // the diversity rule relaxes here rather than earlier: by this point there is nothing else left
        // to find, and two quesadillas beat three dinners.
        //
        // This is the one rule that relaxes. The absolute floor and the cuisine rule never do, because
        // their pages were discarded as they were read -- there is nothing here to relax them with.
        if (accepted.Count < target && held.Count > 0)
        {
            foreach (var candidate in held.OrderByDescending(item => Strength(item.Recipe, request)))
            {
                if (accepted.Count >= target)
                {
                    break;
                }

                if (accepted.Any(existing => RecipeDishConcept.IsSameDish(existing.Title, candidate.Recipe.Title)) ||
                    !usedDomains.Add(candidate.Domain))
                {
                    continue;
                }

                logger.LogInformation(
                    "BATCH RELAXED added={Title} at={Strength}% family={Family} standing={Standing}",
                    candidate.Recipe.Title,
                    Strength(candidate.Recipe, request),
                    DishFamily.Of(candidate.Recipe.Title) ?? "unknown",
                    StandingOf(candidate.Recipe, request));

                accepted.Add(candidate.Recipe);
                domains.Add(candidate.Domain);
                relaxed++;
                if (candidate.Source == RecipeCandidateSource.ImageSearch)
                {
                    acceptedFromImages++;
                }
            }
        }

        return new Collected(
            accepted, pagesRead, rejectedMain, rejectedDuplicate, rejectedThin,
            rejectedWeak, rejectedFamily, rejectedCuisine, rejectedBelowFloor, rejectedIncomplete,
            rejectedCookingTime, rejectedMealType, rejectedInstruction, replaced, relaxed, acceptedFromImages);
    }

    /// <summary>
    /// What the cuisine evidence says about this recipe against what the customer asked for. Here rather
    /// than after ranking, so the search can look for a replacement while it still has candidates left.
    /// </summary>
    private static CuisineStanding StandingOf(RecipeSuggestion recipe, GenerateRecipesRequest request) =>
        CuisineFit.Assess(request.CuisinePreference, recipe.Cuisine, recipe.Title).Standing;

    /// <summary>
    /// What this recipe will score once it is ranked, computed here so the search can tell a strong result
    /// from a weak one while it still has the chance to look for a better page.
    ///
    /// It calls the ranking service rather than estimating, so the number the floor is compared against is
    /// the number the customer will see. That was the open limitation in the first attempt at judging a
    /// batch: basket utilisation is worked out against the pantry after the search, so the provider was
    /// left guessing from the verified count and the publisher's stated cuisine. It need not be -- the
    /// basket and the recipe's ingredients are both in hand here, and the arithmetic is a pure function of
    /// them.
    /// </summary>
    private int Strength(RecipeSuggestion recipe, GenerateRecipesRequest request) =>
        Match(recipe, request).MatchPercentage;

    /// <summary>
    /// Can this recipe be cooked tonight without going out? Nothing non-pantry missing, and no ingredient
    /// line so mangled that nobody can say whether it is missing.
    ///
    /// The second half matters as much as the first: a line that leaves no concept to compare against the
    /// basket counts as neither available nor missing, so a recipe with one of them used to look complete.
    /// Promising a customer they can cook now is exactly the claim that must not be made on a guess.
    /// </summary>
    /// <summary>
    /// The retention mode in force: the named setting where there is one, and the older boolean where
    /// that is all that was configured.
    /// </summary>
    private static CarrierRetention CarrierRetentionMode(QueryPlanningOptions planning) =>
        Enum.TryParse<CarrierRetention>(planning.CarrierRetention, ignoreCase: true, out var mode) &&
        mode != CarrierRetention.None
            ? mode
            : planning.RetainSignatureIngredients ? CarrierRetention.Signature : CarrierRetention.None;

    /// <summary>
    /// Whether a retried batch may replace the one in hand.
    ///
    /// More recipes is not enough on its own, and neither is more dinners. A batch that came back bigger
    /// by reaching into another kitchen, or by scraping along the floor of the relevance scale, is worse
    /// than the smaller batch it would replace -- the customer sees the quality, not the count. So the
    /// count has to improve AND nothing else may get worse.
    ///
    /// The retry merges into the original rather than replacing it (see SearchAgainAsync), so the recipes
    /// already verified cannot be lost here; what is guarded is what the retry adds.
    /// </summary>
    private (bool Accept, string Reason) AcceptRetry(
        Collected? retried,
        Collected original,
        GenerateRecipesRequest request)
    {
        if (retried is null)
        {
            return (false, "nothing came back");
        }

        var bigger = retried.Recipes.Count > original.Recipes.Count;
        var moreDinners = retried.Recipes.Count == original.Recipes.Count &&
            DishFamily.DistinctFamilies(retried.Recipes.Select(recipe => recipe.Title))
                > DishFamily.DistinctFamilies(original.Recipes.Select(recipe => recipe.Title));
        if (!bigger && !moreDinners)
        {
            return (false, "no better than what was already found");
        }

        // The cuisine rule is absolute everywhere else in this search and it is absolute here too.
        var cuisine = request.CuisinePreference?.Trim() ?? string.Empty;
        if (cuisine.Length > 0 && !cuisine.Equals("Surprise Me", StringComparison.OrdinalIgnoreCase))
        {
            var intruder = retried.Recipes.FirstOrDefault(recipe =>
                CuisineFit.IsConfirmedMismatch(Match(recipe, request).CuisineStanding));
            if (intruder is not null)
            {
                return (false, $"it brought in a {cuisine} mismatch");
            }
        }

        // No result below the floor, and the best of the batch no weaker than before: a retry that adds a
        // fourth recipe by lowering the ceiling has not helped.
        var floor = Math.Clamp(_options.MinimumShownPercentage, 0, 100);
        if (retried.Recipes.Any(recipe => Strength(recipe, request) < floor))
        {
            return (false, "it added a result below the floor");
        }

        var bestBefore = original.Recipes.Count == 0
            ? 0
            : original.Recipes.Max(recipe => Strength(recipe, request));
        var bestAfter = retried.Recipes.Max(recipe => Strength(recipe, request));
        if (bestAfter < bestBefore)
        {
            return (false, $"its best result is weaker ({bestAfter} against {bestBefore})");
        }

        // Every dinner the first batch found is still there. The merge preserves them by construction,
        // and this says so out loud rather than trusting it from a distance.
        var before = original.Recipes
            .Select(recipe => DishFamily.Of(recipe.Title) ?? string.Empty)
            .Where(family => family.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = retried.Recipes
            .Select(recipe => DishFamily.Of(recipe.Title) ?? string.Empty)
            .Where(family => family.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!before.IsSubsetOf(after))
        {
            return (false, "it lost a dinner the first batch had found");
        }

        return (true, "better on every count");
    }

    private bool NeedsNothingBought(RecipeSuggestion recipe, GenerateRecipesRequest request)
    {
        var match = Match(recipe, request);
        return match.MissingIngredients.Count == 0 && match.UnreadableIngredientCount == 0;
    }

    private RecipeMatch Match(RecipeSuggestion recipe, GenerateRecipesRequest request) =>
        ranking.CalculateMatch(
            request.Ingredients,
            recipe.Ingredients,
            request.MainIngredient,
            recipe.PublisherCategory,
            request.MealType,
            request.CuisinePreference,
            recipe.Cuisine,
            recipe.Title);

    /// <summary>
    /// A page can describe several recipes. The one with the most ingredients stated is the one the page is
    /// about; the others are usually a "you might also like" rail.
    /// </summary>
    private static PublisherPageRecipe? BestRecipeOnPage(IReadOnlyList<PublisherPageRecipe> pageRecipes) =>
        pageRecipes
            .Where(recipe =>
                !string.IsNullOrWhiteSpace(recipe.Title) &&
                recipe.IngredientLines.Count >= MinimumIngredientLines)
            .OrderByDescending(recipe => recipe.IngredientLines.Count)
            .FirstOrDefault();

    /// <summary>
    /// The relevance guarantee the model-driven search does not give. A customer who says brisket is not
    /// asking for whatever else is made of beef, so the word has to appear in what the publisher states
    /// the recipe contains.
    ///
    /// This deliberately does not use IngredientNormalizer. That exists to decide whether a pantry item
    /// covers a required one, and to do it generously -- it collapses a whole line to a canonical concept,
    /// so "1 kg beef brisket" becomes "beef" and the word that narrows the request is gone before any
    /// comparison happens. Generosity is right for "have I got this in?" and wrong for "is this the dish I
    /// asked for?": it is how a search for beef brisket returned beef mince in a taco casserole. So the
    /// words are compared as words, tolerating nothing but a plural.
    /// </summary>
    private bool MentionsMainIngredient(PublisherPageRecipe page, GenerateRecipesRequest request)
    {
        if (!_options.RequireMainIngredient)
        {
            return true;
        }

        var wanted = SignificantWords(request.MainIngredient).ToList();
        if (wanted.Count == 0)
        {
            return true;
        }

        var stated = page.IngredientLines
            .Append(page.Title)
            .SelectMany(SignificantWords)
            .ToHashSet(StringComparer.Ordinal);

        // Every word, not any of them: "beef brisket" is not satisfied by beef alone.
        return wanted.All(stated.Contains);
    }

    /// <summary>
    /// The words of a phrase, lowercased, stripped of punctuation and digits, and reduced to a rough
    /// singular. Short words are dropped because they carry no weight and match too much.
    /// </summary>
    private static IEnumerable<string> SignificantWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var letters = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            letters.Append(char.IsLetter(character) ? char.ToLowerInvariant(character) : ' ');
        }

        return letters.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length >= 4)
            .Select(Singular);
    }

    private static string Singular(string word) =>
        word.Length > 4 && word.EndsWith("es", StringComparison.Ordinal) ? word[..^2]
        : word.Length > 3 && word.EndsWith('s') ? word[..^1]
        : word;

    private RecipeSuggestion BuildSuggestion(
        RecipeCandidate candidate,
        PublisherPageRecipe page,
        GenerateRecipesRequest request)
    {
        var title = Truncate(page.Title.Trim(), 120);
        var totalMinutes = page.TotalMinutes ?? Sum(page.PrepMinutes, page.CookMinutes) ?? 0;
        var domain = DomainOf(candidate.Url);

        return new RecipeSuggestion(
            StableGuid(candidate.Url),
            title,
            // Factual, and not a word of the publisher's own description. Theirs is their writing.
            $"Published by {domain}.",
            totalMinutes,
            DifficultyFor(totalMinutes, page.IngredientLines.Count),
            CuisineFor(page),
            page.Servings ?? Math.Max(1, request.Servings),
            IngredientMatch: 0,
            Tags: [],
            Ingredients: publisherPages.MapPublisherIngredients(page.IngredientLines),
            // No steps on purpose: the method is the publisher's writing and is never copied. PLATE's own
            // guide is written when the customer opens the recipe, so nothing is written for the three
            // they do not open. See CookingGuideOptions.DeferUntilRecipeOpened.
            Steps: [],
            Accent: AccentFor(title),
            SourceName: domain,
            SourceUrl: candidate.Url,
            DirectionsKind: RecipeDirectionsKinds.Unavailable,
            CaloriesPerServing: page.CaloriesPerServing,
            SourceVerified: true,
            SourceTitle: string.IsNullOrWhiteSpace(candidate.Title) ? title : Truncate(candidate.Title.Trim(), 160),
            PrepMinutes: page.PrepMinutes,
            CookMinutes: page.CookMinutes,
            // The page was fetched and read, which is the whole basis for this recipe existing.
            PublisherPageVerified: true,
            PublisherImageCandidateUrl: page.ImageUrl,
            PublisherCategory: page.Category);
    }

    /// <summary>
    /// What cuisine this recipe actually is, on the evidence.
    ///
    /// It used to echo back whatever the customer picked, so a recipe was labelled Mexican because Mexican
    /// had been asked for -- a claim about the dish made from the question rather than the answer. The
    /// publisher's own recipeCuisine comes first, then the dish the title names, and where neither says
    /// anything the honest answer is that it is not stated. A missing label never costs a recipe its place:
    /// plenty of good recipes fill in no metadata at all.
    /// </summary>
    private static string CuisineFor(PublisherPageRecipe page) =>
        CuisineDishes.Canonicalise(page.Cuisine)
        ?? CuisineDishes.FromDishName(page.Title)
        ?? "Not stated";

    private static int? Sum(int? first, int? second) =>
        first is null && second is null ? null : (first ?? 0) + (second ?? 0);

    private static string DifficultyFor(int totalMinutes, int ingredientCount) =>
        (totalMinutes, ingredientCount) switch
        {
            ( <= 30, <= 8) => "Easy",
            ( >= 120, _) or (_, >= 16) => "Challenging",
            _ => "Medium"
        };

    private static string DomainOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host
            : "the publisher";

    private static Guid StableGuid(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash[..16]);
    }

    private static string AccentFor(string title) => ((StableGuid(title).GetHashCode() & int.MaxValue) % 3) switch
    {
        0 => "coral",
        1 => "saffron",
        _ => "sage"
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private sealed record Collected(
        IReadOnlyList<RecipeSuggestion> Recipes,
        int PagesRead,
        int RejectedMainIngredient,
        int RejectedDuplicate,
        int RejectedThin,
        /// <summary>Pages read after the batch was full that were no better than its weakest result.</summary>
        int RejectedWeak,
        /// <summary>Pages turned down for repeating a dish family already in the batch.</summary>
        int RejectedFamily,
        /// <summary>Pages whose publisher states a cuisine the customer did not ask for.</summary>
        int RejectedCuisine,
        /// <summary>Pages that scored below the absolute floor and so may never be shown.</summary>
        int RejectedBelowFloor,
        /// <summary>
        /// Pages turned down in "Cook with what I have" because something they need is not in the kitchen,
        /// or because a line of theirs could not be read well enough to say.
        /// </summary>
        int RejectedIncomplete,
        /// <summary>
        /// Pages turned down for the chosen cooking time: over the limit, or stating no total time at all.
        /// </summary>
        int RejectedCookingTime,
        /// <summary>
        /// Pages turned down for the chosen meal type: a different shape of dish, a component, or -- for
        /// salad, soup and sandwich -- nothing establishing that it is one.
        /// </summary>
        int RejectedMealType,
        /// <summary>Pages naming a dish the customer ruled out in their own words.</summary>
        int RejectedInstruction,
        /// <summary>Weak results displaced by a stronger page found by reading on.</summary>
        int Replaced,
        /// <summary>
        /// Held-back pages admitted at the end because the candidates ran out and a short batch is worse.
        /// </summary>
        int Relaxed,
        int AcceptedFromImages);
}
