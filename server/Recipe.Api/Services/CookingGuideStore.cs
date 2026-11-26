using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Recipe.Api.Models;

namespace Recipe.Api.Services;

/// <summary>
/// What the cooking guide endpoint is allowed to write a guide about, and what it has already written.
///
/// Moving the guide out of the search was worth about nine seconds of a twelve-second search, and it
/// created a problem the batched call never had: an endpoint that takes a dish and returns prose about it.
/// As first written it took the title and the ingredient lines straight from the request body, which means
/// anybody could post any title and any ingredients and have a model write about them. The recipe id was
/// echoed back and never checked. That is a model with a public front door, paid for by PLATE.
///
/// So the facts come from here instead of from the caller. A search records what it returned, to the
/// client it returned it to, and the endpoint accepts a recipe id and nothing else: the title, the
/// ingredients, the servings and -- importantly -- the allergens and dietary preference are the ones the
/// search itself used. A caller cannot name a dish that was never found, cannot alter its ingredients, and
/// cannot drop the restrictions the guide is screened against.
///
/// Three more things fall out of having the record:
///
///   - access. A guide is only written for a recipe this client's own search returned. Another client's
///     recipe id is not found, which is the honest answer: here it does not exist.
///   - caching. A guide is PLATE's own writing, so it can be kept and served again -- which it now is,
///     keyed by the recipe and by the restrictions it was screened against, because the same dish for
///     somebody avoiding dairy is not the same guide.
///   - single flight. Two requests for one guide wait on the same gate, so the second is served the first
///     one's answer rather than paying for a second model call.
///
/// Everything lives in memory and expires. The subjects are what was just sent to one customer, held for
/// as long as they might still be looking at it -- not a store of publisher data gathered for reuse, which
/// is RecipeSearchCache's business and is gated behind the provider permission this is not.
/// </summary>
public sealed class CookingGuideStore(IMemoryCache cache, ILogger<CookingGuideStore> logger)
{
    /// <summary>
    /// How long after a search its recipes can still have guides written for them.
    ///
    /// Long enough to cover reading the results, cooking from one, and coming back to another; short
    /// enough that the record of what one customer searched for does not sit around. A customer who comes
    /// back the next day searches again, which is what the app's own results screen does anyway once the
    /// food settings change.
    /// </summary>
    private static readonly TimeSpan SubjectLifetime = TimeSpan.FromHours(6);

    /// <summary>
    /// How long a written guide is kept. Longer than the subject, because the guide is PLATE's own text
    /// about a published recipe and does not go stale the way a search result does.
    /// </summary>
    private static readonly TimeSpan GuideLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// One gate per guide, so that two requests for the same one do not both pay for it. Keyed the same
    /// way the cache is, and removed once the gate is free again.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>
    /// The recipe facts a guide is written from, as the search found them. Not as a caller describes them.
    /// </summary>
    public sealed record GuideSubject(
        Guid RecipeId,
        string Title,
        string Cuisine,
        int Servings,
        int CookingMinutes,
        IReadOnlyList<RecipeIngredient> Ingredients,
        IReadOnlyList<string> Allergens,
        string DietaryPreference,
        IReadOnlyList<string> AvoidIngredients);

    /// <summary>
    /// Records what a search returned, so the recipes in it can have guides written for them.
    ///
    /// Called with the batch the customer is actually being shown, after ranking, and on a cached result
    /// as well as a fresh one -- a customer served from the cache can open a recipe exactly as any other.
    /// </summary>
    public void Issue(
        string clientKey,
        GenerateRecipesRequest request,
        IEnumerable<RecipeSuggestion> recipes)
    {
        var issued = 0;
        foreach (var recipe in recipes)
        {
            if (recipe.Id == Guid.Empty || string.IsNullOrWhiteSpace(recipe.Title))
            {
                continue;
            }

            cache.Set(
                SubjectKey(clientKey, recipe.Id),
                new GuideSubject(
                    recipe.Id,
                    recipe.Title,
                    recipe.Cuisine ?? string.Empty,
                    Math.Clamp(recipe.Servings, 1, 24),
                    Math.Clamp(recipe.CookingMinutes, 0, 1_440),
                    recipe.Ingredients,
                    // The restrictions the search itself ran under, not whatever the next request says.
                    request.Allergens.ToList(),
                    request.DietaryPreference,
                    request.AvoidIngredients.ToList()),
                new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = SubjectLifetime,
                    Size = 1,
                });
            issued++;
        }

        if (issued > 0)
        {
            logger.LogInformation("GUIDE SUBJECTS issued={Issued}", issued);
        }
    }

    /// <summary>
    /// The recipe this client may have a guide written about, or null when there is no such recipe for
    /// this client -- whether because it was never issued, because it has expired, or because it belongs
    /// to somebody else. The three are deliberately one answer.
    /// </summary>
    public GuideSubject? Find(string clientKey, Guid recipeId) =>
        recipeId != Guid.Empty &&
        cache.TryGetValue(SubjectKey(clientKey, recipeId), out GuideSubject? subject)
            ? subject
            : null;

    public bool TryGetGuide(GuideSubject subject, out IReadOnlyList<string> steps)
    {
        if (cache.TryGetValue(GuideKey(subject), out IReadOnlyList<string>? cached) && cached is not null)
        {
            steps = cached;
            return true;
        }

        steps = [];
        return false;
    }

    public void StoreGuide(GuideSubject subject, IReadOnlyList<string> steps)
    {
        if (steps.Count == 0)
        {
            // A failed or empty guide is not cached: the next request should get a real attempt.
            return;
        }

        cache.Set(
            GuideKey(subject),
            steps,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = GuideLifetime,
                Size = 1,
            });
    }

    /// <summary>
    /// Runs <paramref name="write"/> for this guide with nothing else writing the same one at the same
    /// time, serving the cache to whoever arrives second.
    /// </summary>
    public async Task<IReadOnlyList<string>> WriteOnceAsync(
        GuideSubject subject,
        Func<CancellationToken, Task<IReadOnlyList<string>>> write,
        CancellationToken cancellationToken)
    {
        var key = GuideKey(subject);
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Whoever held the gate may have just written it.
            if (TryGetGuide(subject, out var alreadyWritten))
            {
                logger.LogInformation("GUIDE CACHED recipe={RecipeId}", subject.RecipeId);
                return alreadyWritten;
            }

            var steps = await write(cancellationToken);
            StoreGuide(subject, steps);
            return steps;
        }
        finally
        {
            gate.Release();
            if (gate.CurrentCount == 1)
            {
                // Nobody is waiting, so the gate has served its purpose. Removed rather than kept, so a
                // long-running instance does not accumulate one semaphore per recipe it has ever seen.
                Gates.TryRemove(new KeyValuePair<string, SemaphoreSlim>(key, gate));
            }
        }
    }

    private static string SubjectKey(string clientKey, Guid recipeId) =>
        $"guide-subject:{Digest(clientKey)}:{recipeId:N}";

    /// <summary>
    /// A guide's identity: the recipe, and the restrictions it was written and screened under. The second
    /// half matters -- the same dish written for somebody avoiding dairy is a different guide, and serving
    /// one for the other would hand a customer a method that mentions what they asked to avoid.
    /// </summary>
    private static string GuideKey(GuideSubject subject)
    {
        var identity = JsonSerializer.Serialize(new
        {
            subject.RecipeId,
            subject.Servings,
            Allergens = Ordered(subject.Allergens),
            Diet = subject.DietaryPreference.Trim().ToLowerInvariant(),
            Avoid = Ordered(subject.AvoidIngredients),
        });
        return $"guide:{Digest(identity)}";
    }

    private static string[] Ordered(IEnumerable<string> values) => values
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim().ToLowerInvariant())
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
