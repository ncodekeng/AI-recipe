using Recipe.Api.Models;

namespace Recipe.Api.Services;

public sealed class RecipeRankingService(IngredientNormalizer normalizer)
{
    public RecipeMatch CalculateMatch(
        IEnumerable<IngredientInput> pantry,
        IEnumerable<RecipeIngredient> requiredIngredients,
        string? mainIngredient = null,
        string? publisherCategory = null,
        string? mealType = null,
        string? requestedCuisine = null,
        string? publisherCuisine = null,
        string? title = null)
    {
        var pantryNames = pantry
            .Where(item => !string.IsNullOrWhiteSpace(item.Name))
            .Select(item => item.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var statedRequired = requiredIngredients
            .Where(item => !string.IsNullOrWhiteSpace(item.Name))
            // A publisher's line, so it is read as one -- see IsPantryStapleInRecipeLine.
            .Where(item => !normalizer.IsPantryStapleInRecipeLine(MatchText(item)))
            .ToList();
        var meaningfulRequired = statedRequired
            .GroupBy(item => normalizer.Normalize(MatchText(item)), StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .Select(group => group.First())
            .ToList();

        // The lines that fell out of the grouping above: neither the extracted name nor the publisher's
        // own line left a concept to compare against the basket. They are not counted as missing, because
        // nothing is known about them, and that is precisely why the strict mode has to see them.
        var unreadableRequired = statedRequired
            .Count(item => normalizer.Normalize(MatchText(item)).Length == 0);

        var available = new List<RecipeIngredient>();
        var missing = new List<RecipeIngredient>();
        foreach (var ingredient in meaningfulRequired)
        {
            if (pantryNames.Any(item => normalizer.Matches(item, MatchText(ingredient))))
            {
                available.Add(ingredient);
            }
            else
            {
                missing.Add(ingredient);
            }
        }

        var requiredCount = meaningfulRequired.Count;
        var relevantPantryCount = pantryNames
            .Select(normalizer.Normalize)
            .Where(item => !string.IsNullOrWhiteSpace(item) && !normalizer.IsPantryStaple(item))
            .Distinct(StringComparer.Ordinal)
            .Count();
        var relevantIngredientCount = Math.Min(relevantPantryCount, requiredCount);
        var coverage = relevantIngredientCount == 0
            ? 1d
            : Math.Min(1d, (double)available.Count / relevantIngredientCount);
        var availability = requiredCount == 0
            ? 1d
            : (double)available.Count / requiredCount;
        // The name is ours, derived from the publisher's line; the line itself is theirs. So the line gets
        // the final say, because a recipe is only dropped when its main ingredient is genuinely absent.
        // Measured on 25 November 2026: "Easy chicken casserole" was dropped from a chicken search because
        // its chicken line reduced to the name "bone-in" -- the same extraction that turned BBC Good Food's
        // dual units "150g/5½oz small mushrooms" into the name "/5½oz small mushrooms". The customer got
        // three recipes instead of four over a quantity format.
        var mainIngredientPresent = string.IsNullOrWhiteSpace(mainIngredient) ||
            meaningfulRequired.Any(item =>
                normalizer.Matches(mainIngredient, item.Name) ||
                (!string.IsNullOrWhiteSpace(item.OriginalText) &&
                    normalizer.Matches(mainIngredient, item.OriginalText)));
        // Two different questions, and the customer's is the first one.
        //
        //   coverage     = how much of THEIR basket the recipe uses   (basket utilisation)
        //   availability = how much of the RECIPE they already have   (recipe completeness)
        //
        // These were weighted 0.40 and 0.60, so a recipe was ranked mostly on how little shopping it
        // needed. That favours short recipes: something with four ingredients, three of them staples, scores
        // well while using almost nothing the customer actually has. Measured on the client's taco basket on
        // 25 November 2026, the leading result used 18% of the basket. The weights are now the other way
        // round, because somebody who put beef, tortillas and peppers in a basket wants those three cooked.
        //
        // The main ingredient needs no weight here: a recipe without it is dropped outright above, which is
        // the strongest preference the ranking can express.
        // How much of the customer's basket the recipe uses, weighted by how much each ingredient defines a
        // dish. Counting them equally makes the tortillas and the onion the same contribution; the
        // tortillas decide what the dinner is and nearly every savoury recipe uses an onion.
        var basketWeights = pantryNames
            .Where(name => !normalizer.IsPantryStaple(name))
            .GroupBy(normalizer.Normalize, StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => normalizer.DistinctivenessWeight(group.First()));

        var usedConcepts = available
            .Select(ingredient => normalizer.Normalize(MatchText(ingredient)))
            .ToHashSet(StringComparer.Ordinal);
        var usedWeight = basketWeights
            .Where(entry => usedConcepts.Contains(entry.Key) ||
                            pantryNames.Any(name =>
                                normalizer.Normalize(name).Equals(entry.Key, StringComparison.Ordinal) &&
                                available.Any(ingredient => normalizer.Matches(name, MatchText(ingredient)))))
            .Sum(entry => entry.Value);
        var totalWeight = basketWeights.Sum(entry => entry.Value);
        var basketUtilisation = totalWeight == 0
            ? 1d
            : Math.Min(1d, (double)usedWeight / totalWeight);

        // Whether this is a dinner or a part of one. Both halves default to full credit, because neither
        // absent metadata nor a basket without a staple base is evidence against a recipe.
        var carrierConcepts = basketWeights.Keys
            .Where(concept => normalizer.IsCarrierBase(concept))
            .ToList();
        var usesACarrier = carrierConcepts.Count == 0 ||
                           carrierConcepts.Any(concept => usedConcepts.Contains(concept));

        var course = RecipeCourses.Classify(publisherCategory, title);
        var wholeDishWanted = RecipeCourses.WantsAWholeDish(mealType);
        var isAWholeDish = !wholeDishWanted ||
                           course is RecipeCourse.Main or RecipeCourse.Unknown;

        // A dish, built on something the customer has. For a basket of beef, tortillas and peppers that
        // separates beef tacos and quesadillas, which use the tortillas, from taco meat, which is a filling,
        // and from taco stuffed peppers, which is a dinner that leaves the tortillas in the cupboard.
        var suitability = (usesACarrier ? 0.6d : 0d) + (isAWholeDish ? 0.4d : 0d);

        // Whether it is the kitchen that was asked for. Previously absent from this formula entirely, which
        // is how a page the publisher called American outranked one the publisher called Mexican.
        var cuisine = CuisineFit.Assess(requestedCuisine, publisherCuisine, title);

        // The four parts of a match, and what each is for:
        //
        //   utilisation 0.40  how much of the customer's basket gets used -- the point of the app
        //   availability 0.25  how much of the recipe they already have -- the length of the shopping list
        //   suitability 0.20  whether it is a dinner rather than a filling or a sauce
        //   cuisine     0.15  whether it is the kitchen they chose
        //
        // The cuisine share is the smallest because ingredients are what the customer typed in and the
        // cuisine is a picker they may have left alone, and it is large enough to settle two recipes a
        // couple of points apart on ingredients -- which is exactly the case the client reported.
        var matchPercentage = mainIngredientPresent
            ? (int)Math.Round(
                (basketUtilisation * 0.40d + availability * 0.25d +
                 suitability * 0.20d + cuisine.Score * 0.15d) * 100d,
                MidpointRounding.AwayFromZero)
            : 0;

        // The two numbers the customer can act on, kept apart from the relevance score above and from each
        // other. A recipe can use the whole basket and still need six more things bought; those are
        // different facts and the app has room to say both.
        var availabilityPercentage = mainIngredientPresent
            ? (int)Math.Round(availability * 100d, MidpointRounding.AwayFromZero)
            : 0;
        var basketUsePercentage = mainIngredientPresent
            ? (int)Math.Round(basketUtilisation * 100d, MidpointRounding.AwayFromZero)
            : 0;
        return new RecipeMatch(
            available,
            missing,
            requiredCount,
            available.Count,
            matchPercentage,
            coverage,
            availability,
            basketUtilisation,
            suitability,
            cuisine.Score,
            cuisine.Standing,
            availabilityPercentage,
            basketUsePercentage,
            mainIngredientPresent,
            BuildMatchReason(
                availabilityPercentage,
                basketUsePercentage,
                available,
                missing,
                mainIngredientPresent),
            unreadableRequired);
    }

    /// <summary>
    /// The text that identifies an ingredient for matching: its name, or the publisher's own line when the
    /// name carries nothing.
    ///
    /// The name is extracted by PLATE and can reduce to nothing at all. Measured on 25 November 2026,
    /// "Creamy Tuscan Chicken" lost its chicken because the line's name came out as "boneless", which is a
    /// noise word -- so it normalized to the empty string, the empty group was discarded here, and the
    /// ingredient had vanished before the main-ingredient test could look for it. A chicken search then
    /// returned three recipes instead of four. The publisher's line still said chicken breasts.
    /// </summary>
    private string MatchText(RecipeIngredient ingredient)
    {
        var name = ingredient.Name ?? string.Empty;
        return normalizer.Normalize(name).Length > 0
            ? name
            : ingredient.OriginalText ?? name;
    }

    public IReadOnlyList<RecipeSuggestion> Rank(
        IEnumerable<RecipeSuggestion> recipes,
        IEnumerable<IngredientInput> pantry,
        IEnumerable<Guid>? recentlyShownRecipeIds = null,
        bool onlyUseAvailableIngredients = false,
        string? mainIngredient = null,
        string? mealType = null,
        string? requestedCuisine = null,
        int wantedCount = 4,
        int minimumRelevance = 0)
    {
        var recentIds = recentlyShownRecipeIds?.ToHashSet() ?? [];
        var candidates = recipes
            .Select((recipe, providerIndex) =>
            {
                var match = CalculateMatch(
                    pantry,
                    recipe.Ingredients,
                    mainIngredient,
                    recipe.PublisherCategory,
                    mealType,
                    requestedCuisine,
                    recipe.Cuisine,
                    recipe.Title);
                var enriched = recipe with
                {
                    // The card's figure is what the customer has of this recipe; the relevance score is
                    // what ordered the batch. Two numbers, two names, neither standing in for the other.
                    IngredientMatch = match.AvailabilityPercentage,
                    RelevanceScore = match.MatchPercentage,
                    BasketUsePercentage = match.BasketUsePercentage,
                    CuisineStandingLabel = CuisineFit.Label(match.CuisineStanding),
                    AvailableIngredients = match.AvailableIngredients,
                    MissingIngredients = match.MissingIngredients,
                    RequiredIngredientCount = match.RequiredIngredientCount,
                    AvailableIngredientCount = match.AvailableIngredientCount,
                    MatchReason = match.MatchReason
                };
                return new RankedRecipe(
                    enriched,
                    Score(enriched, providerIndex) - (recentIds.Contains(enriched.Id) ? 35 : 0),
                    recentIds.Contains(enriched.Id),
                    match.MainIngredientPresent,
                    match.CuisineStanding,
                    match.UnreadableIngredientCount);
            })
            .Where(item => item.MainIngredientPresent)
            .ToList();

        // A recipe whose publisher placed it in a different kitchen from the one the customer chose is not
        // a primary result. Measured on 26 November 2026 the cuisine term pushed those down the order but
        // still left them in the batch, which is what the client objected to: picking Mexican and being
        // shown a recipe its own publisher calls Indian is a wrong answer however well it fits the basket.
        //
        // Only a confirmed mismatch -- somebody stated a cuisine and it was not the one asked for. A page
        // that states nothing is Unknown and stays, because that is most of the web.
        //
        // Kept only if excluding them would leave nothing at all, since no recipes is a worse answer than
        // a recipe from the wrong kitchen. The search itself now looks for replacements rather than
        // relying on this, so a batch should rarely arrive here needing them.
        if (!string.IsNullOrWhiteSpace(requestedCuisine))
        {
            var fitting = candidates
                .Where(item => !CuisineFit.IsConfirmedMismatch(item.CuisineStanding))
                .ToList();
            if (fitting.Count > 0)
            {
                candidates = fitting;
            }
        }

        // The absolute relevance floor, applied here as well as in the search, and without the escape
        // hatch the cuisine rule above has.
        //
        // The search already refuses to accept anything below it, so on the live path this normally
        // removes nothing. It is here because this is the last gate before the customer and the floor was
        // previously enforced in one place only: a recipe that arrived from the cache, from a retry pass,
        // or from either of the other two providers was never measured against it. A bar enforced in one
        // of four paths is the inconsistency the client found, not a bar.
        //
        // Nothing is kept back to avoid an empty result. Where the cuisine rule relents rather than return
        // nothing -- a recipe from the wrong kitchen still being a recipe -- this does not, because a
        // result this far from the basket is not an answer to the question that was asked.
        if (minimumRelevance > 0)
        {
            candidates = candidates
                .Where(item => item.Recipe.RelevanceScore >= minimumRelevance)
                .ToList();
        }

        // "Cook with what I have" is a promise, not a sort order: every ingredient the recipe needs is
        // already in the kitchen. So a recipe qualifies only when nothing non-pantry is missing AND every
        // one of its lines was legible enough to decide that about.
        //
        // The second half is the part that was missing. An ingredient line PLATE cannot reduce to a
        // concept is dropped before the available/missing split, so it counted as neither -- and a recipe
        // with one unreadable line looked complete. That is the one failure this mode must not have: the
        // customer is told they can cook tonight without going out.
        //
        // Pantry staples -- salt, pepper, water, oil -- are assumed present and are not part of the
        // promise. That is deliberate and is what the notice beside the results says.
        if (onlyUseAvailableIngredients)
        {
            candidates = candidates
                .Where(item => MissingCount(item.Recipe) == 0 && item.UnreadableIngredientCount == 0)
                .ToList();
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        // Nothing is promoted to the front if it uses substantially less of the basket than the best
        // candidate does. The two picks below exist to lead with something worth cooking -- a traditional
        // dish a few items short, or something cookable tonight -- and neither is worth burying a far better
        // match for. Measured on 25 November 2026, a Korean basket led with a sheet-pan japchae using 24% of
        // the basket because it needed no shopping, above three recipes using 68%.
        const int promotionBand = 20;
        var bestMatch = candidates.Max(item => item.Recipe.RelevanceScore);
        bool StrongEnoughToLead(RankedRecipe item) =>
            item.Recipe.RelevanceScore >= bestMatch - promotionBand;

        var leading = new List<RankedRecipe>();
        var traditionalNearMatch = candidates
            .Where(StrongEnoughToLead)
            .Where(item => IsTraditional(item.Recipe))
            .Where(item => MissingCount(item.Recipe) is >= 1 and <= 3)
            .OrderBy(item => item.WasRecentlyShown)
            .ThenBy(item => MissingCount(item.Recipe))
            .ThenByDescending(item => item.Recipe.RelevanceScore)
            .ThenByDescending(item => item.Score)
            .FirstOrDefault();
        if (traditionalNearMatch is not null)
        {
            leading.Add(traditionalNearMatch);
        }

        var completeMatch = candidates
            .Where(item => MissingCount(item.Recipe) == 0)
            .Where(StrongEnoughToLead)
            .Where(item => leading.All(selected => selected.Recipe.Id != item.Recipe.Id))
            .OrderBy(item => item.WasRecentlyShown)
            .ThenByDescending(item => item.Recipe.RelevanceScore)
            .ThenByDescending(item => item.Score)
            .FirstOrDefault();
        if (completeMatch is not null)
        {
            leading.Add(completeMatch);
        }

        if (leading.Count == 0)
        {
            // Nothing qualified to be promoted, so lead with the best match rather than the shortest
            // shopping list. This used to pick the recipe missing fewest ingredients, which is how the
            // sheet-pan japchae reached first place: the band above kept it out of the complete-match pick
            // and this put it straight back, because needing no shopping also scores highest here.
            leading.Add(candidates
                .OrderBy(item => item.WasRecentlyShown)
                .ThenByDescending(item => item.Recipe.RelevanceScore)
                .ThenByDescending(item => item.Score)
                .First());
        }

        var selectedIds = leading.Select(item => item.Recipe.Id).ToHashSet();
        // The remainder is varied, but within bands rather than freely.
        //
        // It used to be shuffled outright, so a recipe using a fifth of the basket could land above one
        // using two thirds -- the variety was real and so was the cost of it. Banding by how much of the
        // basket each uses keeps comparable recipes shuffling against each other while a substantially
        // stronger match stays above a substantially weaker one. The band is wide enough (a fifth of the
        // scale) that near-equal recipes still swap places between searches, which is what keeps a repeated
        // search from looking frozen.
        const int bandWidth = 20;
        var variedRemainder = candidates
            .Where(item => !selectedIds.Contains(item.Recipe.Id))
            .Select(item => new
            {
                Item = item,
                Band = item.Recipe.RelevanceScore / bandWidth,
                RandomOrder = Random.Shared.Next(),
            })
            .OrderBy(item => item.Item.WasRecentlyShown)
            .ThenByDescending(item => item.Band)
            .ThenBy(item => item.RandomOrder)
            .Select(item => item.Item);

        return SpreadAcrossDishFamilies(
            leading.Concat(variedRemainder).Select(item => item.Recipe).ToList(),
            wantedCount);
    }

    /// <summary>
    /// Reorders so that the results the customer is shown are as many different dinners as the list can
    /// supply, without dropping anything.
    ///
    /// Deduplication has already removed the pages that are the same recipe. This answers the separate
    /// question the client raised: two quesadillas and two fajitas are not four dinners, and a cooking
    /// method in one title and not the other should not buy the second slot. Measured on 26 November 2026
    /// the client's basket returned exactly that -- Ground Beef Quesadillas, Spiced BBQ Beef Quesadillas,
    /// Sheet Pan Steak Fajitas and Beef Fajitas -- all four distinct recipes, two dinners.
    ///
    /// Nothing is discarded: a recipe whose family is already taken moves behind the ones that are new, so
    /// if the list has only two families it still returns four recipes. Three dinners is a worse answer to
    /// the customer than two quesadillas, and the search is the right place to go looking for a third.
    /// </summary>
    private static List<RecipeSuggestion> SpreadAcrossDishFamilies(
        List<RecipeSuggestion> ordered,
        int wantedCount)
    {
        if (ordered.Count <= 1 || wantedCount <= 1)
        {
            return ordered;
        }

        var shown = new List<RecipeSuggestion>();
        var held = new List<RecipeSuggestion>();
        foreach (var recipe in ordered)
        {
            if (shown.Count < wantedCount &&
                !DishFamily.AlreadyRepresented(recipe.Title, shown.Select(item => item.Title)))
            {
                shown.Add(recipe);
            }
            else
            {
                held.Add(recipe);
            }
        }

        return shown.Concat(held).ToList();
    }

    private static int MissingCount(RecipeSuggestion recipe) =>
        recipe.MissingIngredients?.Count ?? recipe.RequiredIngredientCount;

    private static bool IsTraditional(RecipeSuggestion recipe) =>
        recipe.Tags.Any(tag => tag.Equals("Traditional", StringComparison.OrdinalIgnoreCase));

    private static double Score(RecipeSuggestion recipe, int providerIndex)
    {
        var missingCount = recipe.MissingIngredients?.Count ?? recipe.RequiredIngredientCount;
        var nearMatchBonus = missingCount switch
        {
            0 => 8,
            1 => 24,
            2 => 22,
            3 => 17,
            _ => Math.Max(0, 13 - ((missingCount - 3) * 4))
        };
        var providerRelevance = Math.Max(0, 32 - (providerIndex * 2));
        var usefulComplexity = Math.Min(recipe.RequiredIngredientCount, 8) * 1.2;
        var excessComplexityPenalty = Math.Max(0, recipe.RequiredIngredientCount - 12) * 1.5;

        return (recipe.RelevanceScore * 0.55) + nearMatchBonus + providerRelevance +
               usefulComplexity - excessComplexityPenalty;
    }

    /// <summary>
    /// The sentence shown under a recipe. It states the two ingredient figures separately and never the
    /// relevance score, which is an ordering number and means nothing to somebody in their kitchen.
    /// </summary>
    private static string BuildMatchReason(
        int availabilityPercentage,
        int basketUsePercentage,
        IReadOnlyList<RecipeIngredient> available,
        IReadOnlyList<RecipeIngredient> missing,
        bool mainIngredientPresent)
    {
        if (!mainIngredientPresent)
        {
            return "The selected main ingredient is not part of this recipe.";
        }

        var used = string.Join(", ", available
            .Select(item => item.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6));
        var missingNames = string.Join(", ", missing
            .Select(item => item.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3));
        var usedText = string.IsNullOrWhiteSpace(used)
            ? "uses no confirmed non-pantry ingredients yet"
            : $"uses {used}";
        var missingText = missing.Count switch
        {
            0 => "no non-pantry ingredients are missing",
            1 => $"only {missingNames} is missing",
            _ => $"{missingNames} are missing"
        };
        return $"You have {availabilityPercentage}% of what this recipe needs and it uses "
            + $"{basketUsePercentage}% of your ingredients - {usedText}; {missingText}.";
    }

    private sealed record RankedRecipe(
        RecipeSuggestion Recipe,
        double Score,
        bool WasRecentlyShown,
        bool MainIngredientPresent,
        CuisineStanding CuisineStanding = CuisineStanding.NotAsked,
        int UnreadableIngredientCount = 0);
}
