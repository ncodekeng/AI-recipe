using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// What the cooking guide endpoint is allowed to write about.
///
/// Moving the guide out of the search left an endpoint that took a dish description and returned prose
/// about it -- a model with a public front door. These are the rules that close it: a guide is only ever
/// written for a recipe a search returned to this client, the facts come from what that search recorded
/// rather than from the caller, and the same guide is neither written twice nor written twice at once.
/// </summary>
public sealed class CookingGuideStoreTests
{
    private static readonly Guid Found = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid NeverFound = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void A_recipe_a_search_returned_can_have_a_guide_written_for_it()
    {
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);

        var subject = store.Find("client-a", Found);

        Assert.NotNull(subject);
        Assert.Equal("Beef Brisket Tacos", subject.Title);
    }

    [Fact]
    public void A_recipe_no_search_returned_is_not_found()
    {
        // The whole of the old vulnerability in one line: any id, any title, any ingredients would do.
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);

        Assert.Null(store.Find("client-a", NeverFound));
        Assert.Null(store.Find("client-a", Guid.Empty));
    }

    [Fact]
    public void Another_clients_recipe_is_not_found_either()
    {
        // Access, and the id is not a secret: it is the SHA-256 of the publisher's URL, so anybody who
        // can find the same recipe page can compute it. Being issued it is what counts.
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);

        Assert.Null(store.Find("client-b", Found));
    }

    [Fact]
    public void The_restrictions_are_the_ones_the_search_ran_under()
    {
        // Not the ones the next request happens to carry. A caller could otherwise ask for a guide with
        // the allergens left out and have it screened against nothing.
        var store = Store();
        store.Issue(
            "client-a",
            Request() with
            {
                Allergens = ["peanuts"],
                AvoidIngredients = ["coriander"],
                DietaryPreference = "Vegetarian",
            },
            [Recipe(Found, "Beef Brisket Tacos")]);

        var subject = store.Find("client-a", Found);

        Assert.NotNull(subject);
        Assert.Equal(["peanuts"], subject.Allergens);
        Assert.Equal(["coriander"], subject.AvoidIngredients);
        Assert.Equal("Vegetarian", subject.DietaryPreference);
    }

    [Fact]
    public async Task A_guide_already_written_is_served_again_without_writing_it()
    {
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);
        var subject = store.Find("client-a", Found)!;

        var writes = 0;
        var first = await store.WriteOnceAsync(subject, Write(() => writes++), CancellationToken.None);
        var second = await store.WriteOnceAsync(subject, Write(() => writes++), CancellationToken.None);

        Assert.Equal(["Step one.", "Step two."], first);
        Assert.Equal(first, second);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task A_guide_for_different_restrictions_is_a_different_guide()
    {
        // The same dish written for somebody avoiding dairy is not the same guide, and serving one for
        // the other would hand them a method mentioning what they asked to avoid.
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);
        store.Issue(
            "client-b",
            Request() with { Allergens = ["dairy"] },
            [Recipe(Found, "Beef Brisket Tacos")]);

        var writes = 0;
        await store.WriteOnceAsync(store.Find("client-a", Found)!, Write(() => writes++), CancellationToken.None);
        await store.WriteOnceAsync(store.Find("client-b", Found)!, Write(() => writes++), CancellationToken.None);

        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task Two_requests_for_one_guide_arriving_together_write_it_once()
    {
        // Single flight. Without it, two customers opening the same recipe at the same moment pay for two
        // model calls and get two different guides.
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);
        var subject = store.Find("client-a", Found)!;

        var writes = 0;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        async Task<IReadOnlyList<string>> SlowWrite(CancellationToken token)
        {
            Interlocked.Increment(ref writes);
            started.TrySetResult();
            await release.Task;
            return ["Step one.", "Step two."];
        }

        var first = store.WriteOnceAsync(subject, SlowWrite, CancellationToken.None);
        await started.Task;
        var second = store.WriteOnceAsync(subject, SlowWrite, CancellationToken.None);
        release.SetResult();

        Assert.Equal(await first, await second);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task A_guide_that_came_back_empty_is_not_remembered_as_the_answer()
    {
        // A failed model call must not poison the recipe for a day. The next request gets a real attempt.
        var store = Store();
        store.Issue("client-a", Request(), [Recipe(Found, "Beef Brisket Tacos")]);
        var subject = store.Find("client-a", Found)!;

        var writes = 0;
        await store.WriteOnceAsync(
            subject,
            _ => { writes++; return Task.FromResult<IReadOnlyList<string>>([]); },
            CancellationToken.None);
        var second = await store.WriteOnceAsync(subject, Write(() => writes++), CancellationToken.None);

        Assert.Equal(2, writes);
        Assert.Equal(["Step one.", "Step two."], second);
    }

    private static Func<CancellationToken, Task<IReadOnlyList<string>>> Write(Action count) =>
        _ =>
        {
            count();
            return Task.FromResult<IReadOnlyList<string>>(["Step one.", "Step two."]);
        };

    private static CookingGuideStore Store() =>
        new(
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }),
            NullLogger<CookingGuideStore>.Instance);

    private static GenerateRecipesRequest Request() => new()
    {
        Ingredients = [new IngredientInput("beef brisket", "1 kg")],
        MainIngredient = "beef brisket",
    };

    private static RecipeSuggestion Recipe(Guid id, string title) => new(
        id,
        title,
        "Published by a.test.",
        45,
        "Medium",
        "Mexican",
        4,
        IngredientMatch: 0,
        Tags: [],
        Ingredients: [new RecipeIngredient("1 kg", "beef brisket", OriginalText: "1 kg beef brisket")],
        Steps: [],
        Accent: "coral");
}
