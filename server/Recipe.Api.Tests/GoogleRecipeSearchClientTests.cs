using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Recipe.Api.Models;
using Recipe.Api.Options;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// The inverted pipeline: search for pages, then read them. These tests fix the behaviours that the
/// model-driven path got wrong in measured searches on 24 November 2026 -- it returned dishes that did not
/// contain the ingredient asked for, counted several pages about one dinner as several dinners, and
/// returned publisher index pages as recipes.
/// </summary>
public sealed class GoogleRecipeSearchClientTests
{
    [Fact]
    public async Task Builds_recipes_from_what_each_publisher_states()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://one.test/brisket"] = RecipePage(
                "Slow Cooker Beef Brisket",
                ["1 kg beef brisket", "500 ml golden ale", "2 onions", "1 tbsp flour"],
                totalTime: "PT9H",
                servings: "6",
                image: "/brisket.jpg"),
            ["https://two.test/tacos"] = RecipePage(
                "Beef Brisket Tacos",
                ["800 g beef brisket", "8 corn tortillas", "1 lime", "coriander"],
                totalTime: "PT4H",
                servings: "4"),
        };

        var response = await Run(pages.Keys, pages, Request("beef brisket"));

        Assert.Equal("Google Search", response.Provider);
        Assert.Equal(2, response.Recipes.Count);

        var brisket = response.Recipes[0];
        Assert.Equal("Slow Cooker Beef Brisket", brisket.Title);
        Assert.Equal(540, brisket.CookingMinutes);
        Assert.Equal(6, brisket.Servings);
        Assert.Equal("https://one.test/brisket", brisket.SourceUrl);
        Assert.Equal("one.test", brisket.SourceName);
        Assert.Equal(4, brisket.Ingredients.Count);
        Assert.Contains(brisket.Ingredients, i => i.OriginalText == "1 kg beef brisket");
        Assert.Equal("https://one.test/brisket.jpg", brisket.PublisherImageCandidateUrl);

        // The page was read, which is the entire basis for the recipe existing.
        Assert.True(brisket.SourceVerified);
        Assert.True(brisket.PublisherPageVerified);

        // The method is the publisher's writing and is never copied, so there is none yet.
        Assert.Empty(brisket.Steps);
        Assert.Equal(RecipeDirectionsKinds.Unavailable, brisket.DirectionsKind);
    }

    [Fact]
    public async Task Refuses_a_dish_that_does_not_contain_the_ingredient_asked_for()
    {
        // Measured: three searches for beef brisket returned a beef burger, savoury mince, stroganoff, a
        // stir fry, roast beef and a taco casserole, and no brisket. A publisher's own ingredient list is
        // a statement of fact, so it can settle this where a model's say-so cannot.
        var pages = new Dictionary<string, string>
        {
            ["https://one.test/casserole"] = RecipePage(
                "Beef and Bean Taco Casserole",
                ["500 g beef mince", "1 tin black beans", "tortilla chips", "cheese"]),
            ["https://two.test/brisket"] = RecipePage(
                "Braised Beef Brisket",
                ["1.5 kg beef brisket", "2 carrots", "500 ml stock", "bay leaves"]),
        };

        var response = await Run(pages.Keys, pages, Request("beef brisket"));

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Braised Beef Brisket", recipe.Title);
    }

    [Fact]
    public async Task Counts_four_write_ups_of_one_dinner_as_one_dinner()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Slow Cooker Beef Brisket", Brisket),
            ["https://b.test/2"] = RecipePage("Slow-cooker beef brisket", Brisket),
            ["https://c.test/3"] = RecipePage("Easy Slow Cooker Beef Brisket", Brisket),
            ["https://d.test/4"] = RecipePage("Beef Brisket Tacos", Brisket),
        };

        var response = await Run(pages.Keys, pages, Request("beef brisket"));

        Assert.Equal(2, response.Recipes.Count);
        Assert.Contains(response.Recipes, r => r.Title.Contains("Tacos", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Never_reads_a_publisher_index_page()
    {
        // These were 3 of the 33 candidates in the measured Serper run. Rejecting them on the search
        // result alone means the fetch is never paid for.
        var urls = new[]
        {
            "https://www.bbcgoodfood.com/recipes/collection/beef-brisket-recipes",
            "https://one.test/brisket",
        };
        var pages = new Dictionary<string, string>
        {
            ["https://one.test/brisket"] = RecipePage("Braised Beef Brisket", Brisket),
        };
        var fetched = new List<string>();

        var response = await Run(urls, pages, Request("beef brisket"), fetched, listingTitle: "Beef brisket recipes");

        Assert.Single(response.Recipes);
        Assert.DoesNotContain(fetched, url => url.Contains("collection", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Stops_reading_pages_once_there_are_enough()
    {
        // Thirty candidates, four wanted, six workers: one wave and then stop. The saving is other
        // people's servers as much as our own latency.
        // Genuinely different dinners, each on its own site, or the dish and domain dedup would collapse
        // them and this would be measuring that instead.
        string[] forms = ["Curry", "Stew", "Pie", "Ramen", "Tacos", "Chilli", "Salad", "Soup", "Hash", "Roast"];
        var urls = Enumerable.Range(0, 30).Select(i => $"https://site{i}.test/dish").ToArray();
        var pages = urls
            .Select((url, i) => (url, html: RecipePage($"Beef Brisket {forms[i % forms.Length]} {i}", Brisket)))
            .ToDictionary(x => x.url, x => x.html);
        var fetched = new List<string>();

        var response = await Run(urls, pages, Request("beef brisket", maxRecipes: 4), fetched);

        Assert.Equal(4, response.Recipes.Count);
        Assert.True(fetched.Count <= 6, $"read {fetched.Count} pages to return 4 recipes");
    }

    [Fact]
    public async Task One_unreadable_page_does_not_lose_the_others()
    {
        var urls = new[] { "https://broken.test/x", "https://one.test/brisket" };
        var pages = new Dictionary<string, string>
        {
            ["https://broken.test/x"] = "<html>no structured data at all</html>",
            ["https://one.test/brisket"] = RecipePage("Braised Beef Brisket", Brisket),
        };

        var response = await Run(urls, pages, Request("beef brisket"));

        Assert.Equal("Braised Beef Brisket", Assert.Single(response.Recipes).Title);
    }

    [Fact]
    public async Task Refuses_rather_than_inventing_when_nothing_can_be_read()
    {
        var urls = new[] { "https://broken.test/x" };
        var pages = new Dictionary<string, string> { ["https://broken.test/x"] = "<html></html>" };

        var exception = await Assert.ThrowsAsync<RecipeSafetyException>(
            () => Run(urls, pages, Request("beef brisket")));
        Assert.Contains("will not invent", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Image search ------------------------------------------------------------------------------

    private const string GoogleImage = "https://cdn.publisher.test/photograph-we-may-not-use.jpg";
    private const string GoogleThumbnail = "https://encrypted-tbn0.gstatic.test/thumb.jpg";

    [Fact]
    public async Task A_photograph_found_through_google_images_is_never_put_on_the_recipe()
    {
        // The point of an image result is the page it links to, not the picture. That picture belongs to
        // whoever took it and was reached through a third party's index, so PLATE does not display,
        // download or rehost it. Photographs come from CommercialRecipeImageClient, which verifies a
        // commercial licence, or from the publisher's own schema.org image under the prototype flag.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Beef Brisket Curry", Brisket),
            ["https://b.test/2"] = RecipePage("Beef Brisket Stew", Brisket),
            ["https://c.test/3"] = RecipePage("Beef Brisket Pie", Brisket),
            ["https://d.test/4"] = RecipePage("Beef Brisket Ramen", Brisket),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket"),
            source: RecipeCandidateSource.ImageSearch);

        Assert.Equal(4, response.Recipes.Count);
        var json = System.Text.Json.JsonSerializer.Serialize(response);
        Assert.DoesNotContain(GoogleImage, json, StringComparison.Ordinal);
        Assert.DoesNotContain(GoogleThumbnail, json, StringComparison.Ordinal);
        Assert.DoesNotContain("gstatic", json, StringComparison.OrdinalIgnoreCase);
        Assert.All(response.Recipes, recipe => Assert.Null(recipe.ImageUrl));
    }

    [Fact]
    public async Task A_recipe_found_through_image_search_is_still_read_from_the_publishers_page()
    {
        // No shortcut because it came from the image index: the title, ingredients and timings are the
        // publisher's own structured data, read from the page, exactly as for a web result.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Rack of Lamb with Herb Crust", Brisket, totalTime: "PT45M"),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3),
            source: RecipeCandidateSource.ImageSearch);

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Rack of Lamb with Herb Crust", recipe.Title);
        Assert.Equal(45, recipe.CookingMinutes);
        Assert.NotEmpty(recipe.Ingredients);
        Assert.True(recipe.PublisherPageVerified);
        Assert.Equal("https://a.test/1", recipe.SourceUrl);
    }

    [Fact]
    public async Task A_page_over_the_chosen_time_is_turned_down_and_a_later_one_takes_its_slot()
    {
        // The point of asking during candidate evaluation rather than filtering the finished batch: the
        // over-long page is skipped while there are still candidates left, so the search spends the rest
        // of its page budget finding one that fits instead of simply returning less.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Slow Braised Beef Brisket", Brisket, totalTime: "PT4H"),
            ["https://b.test/2"] = RecipePage("Quick Beef Brisket Hash", Brisket, totalTime: "PT25M"),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3) with { MaxCookingMinutes = 30 });

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Quick Beef Brisket Hash", recipe.Title);
        Assert.Equal(25, recipe.CookingMinutes);
    }

    [Fact]
    public async Task A_page_that_states_no_time_is_turned_down_when_a_limit_was_chosen()
    {
        // Strict by instruction: unverifiable is not the same as acceptable. The app already labels these
        // "See publisher for time", which is fine under Any time and useless under a limit.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePageWithoutTiming("Beef Brisket, Timing Unstated", Brisket),
            ["https://b.test/2"] = RecipePage("Beef Brisket Hash", Brisket, totalTime: "PT20M"),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3) with { MaxCookingMinutes = 30 });

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Beef Brisket Hash", recipe.Title);
    }

    [Fact]
    public async Task A_page_that_states_no_time_is_kept_under_any_time()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePageWithoutTiming("Beef Brisket, Timing Unstated", Brisket),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3) with { MaxCookingMinutes = 0 });

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Beef Brisket, Timing Unstated", recipe.Title);
        Assert.Equal(0, recipe.CookingMinutes);
    }

    [Fact]
    public async Task Every_supported_limit_turns_down_the_page_above_it()
    {
        // The whole selector, including the two the planner never puts in a query at all: above an hour it
        // stops appending "under N minutes", so 2 and 4 hours were previously doing nothing whatsoever.
        foreach (var (limit, overLimit) in new[] { (15, "PT16M"), (30, "PT31M"), (60, "PT61M"), (120, "PT121M"), (240, "PT241M") })
        {
            var pages = new Dictionary<string, string>
            {
                ["https://a.test/1"] = RecipePage("Beef Brisket, Too Long", Brisket, totalTime: overLimit),
            };

            // An empty batch is raised rather than returned, and the message has to name the time as the
            // reason -- "no page could be read as a recipe" would be false of pages that read perfectly
            // well and simply take too long.
            var failure = await Assert.ThrowsAsync<RecipeSafetyException>(() => Run(
                pages.Keys,
                pages,
                Request("beef brisket", maxRecipes: 3) with { MaxCookingMinutes = limit }));

            Assert.Contains(
                CookingTimeRules.Describe(limit),
                failure.Message);
        }
    }

    [Fact]
    public async Task The_french_salad_basket_does_not_come_back_with_steak_frites()
    {
        // The reported fault, end to end. French and Salad, the client's basket, and the two pages that
        // came back: a main course that uses the potatoes, and a salad. Steak frites passed every gate
        // there was -- French, a whole dish, using the basket -- because nothing asked whether it was a
        // salad.
        var pages = new Dictionary<string, string>
        {
            ["https://bbcgoodfood.test/1"] = RecipePage(
                "Next level steak frites",
                ["beef sirloin", "maris piper potatoes", "butter"],
                cuisine: "French",
                category: "Main course"),
            ["https://pamelasalzman.test/2"] = RecipePage(
                "Green Bean and Basil Salad with Balsamic",
                ["green beans", "cherry tomatoes", "basil", "romaine lettuce"],
                cuisine: "French",
                category: "Salad"),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("green beans", maxRecipes: 4) with { MealType = "Salad", CuisinePreference = "French" });

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Green Bean and Basil Salad with Balsamic", recipe.Title);
    }

    [Fact]
    public async Task A_side_salad_in_the_title_does_not_make_a_main_course_eligible()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage(
                "Roast Chicken with a Green Salad",
                ["chicken", "green beans", "romaine lettuce"],
                category: "Main course"),
        };

        var failure = await Assert.ThrowsAsync<RecipeSafetyException>(() => Run(
            pages.Keys,
            pages,
            Request("green beans", maxRecipes: 4) with { MealType = "Salad" }));

        Assert.Contains("salad", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_main_course_salad_stays_eligible()
    {
        // Publishers routinely file a substantial salad as a main course. Keeping every category rather
        // than the first one read is what makes this work.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage(
                "Warm Puy Lentil and Goat Cheese",
                ["puy lentils", "green beans", "goat cheese"],
                category: "Main Course; Salad"),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("green beans", maxRecipes: 4) with { MealType = "Salad" });

        var recipe = Assert.Single(response.Recipes);
        Assert.Equal("Warm Puy Lentil and Goat Cheese", recipe.Title);
    }

    [Fact]
    public async Task An_occasion_does_not_need_the_publisher_to_name_it()
    {
        // Dinner is an occasion, and most pages state none. Nothing may be rejected for that alone.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Chicken and Leek Traybake", Brisket),
        };

        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3) with { MealType = "Dinner" });

        Assert.Single(response.Recipes);
    }

    [Fact]
    public async Task A_pinboard_is_never_fetched()
    {
        // Image search finds these constantly, and each one would otherwise cost a page read to discover
        // it holds no recipe.
        var pages = new Dictionary<string, string>
        {
            ["https://www.pinterest.co.uk/pin/123"] = RecipePage("Looks like a recipe", Brisket),
            ["https://a.test/1"] = RecipePage("Beef Brisket Curry", Brisket),
        };

        var fetched = new List<string>();
        var response = await Run(
            pages.Keys,
            pages,
            Request("beef brisket", maxRecipes: 3),
            fetched,
            source: RecipeCandidateSource.ImageSearch);

        Assert.DoesNotContain("https://www.pinterest.co.uk/pin/123", fetched);
        Assert.Single(response.Recipes);
    }

    // ---- Show more results ------------------------------------------------------------------------

    [Fact]
    public async Task A_second_batch_returns_dinners_the_first_batch_did_not()
    {
        var pages = EightDishes();
        var first = await Run(pages.Keys, pages, Request("beef brisket"));
        Assert.Equal(4, first.Recipes.Count);

        var second = await Run(pages.Keys, pages, ShowMore(first));

        Assert.Equal(4, second.Recipes.Count);
        Assert.Empty(second.Recipes.Select(r => r.Id).Intersect(first.Recipes.Select(r => r.Id)));
        Assert.Empty(second.Recipes.Select(r => r.SourceUrl).Intersect(first.Recipes.Select(r => r.SourceUrl)));
    }

    [Fact]
    public async Task A_page_already_shown_is_not_fetched_a_second_time()
    {
        // A recipe's id is the hash of its source URL, so an already-seen candidate is recognised straight
        // from the search result. The saving is a whole page read, not a parse.
        var pages = EightDishes();
        var first = await Run(pages.Keys, pages, Request("beef brisket"));

        var fetched = new List<string>();
        await Run(pages.Keys, pages, ShowMore(first), fetched);

        foreach (var url in first.Recipes.Select(recipe => recipe.SourceUrl))
        {
            Assert.DoesNotContain(url, fetched);
        }
    }

    [Fact]
    public async Task A_later_batch_asks_different_questions()
    {
        // The ids alone would only empty the batch: the planner would return the same four queries,
        // discovery the same pages, and every one of them would then be filtered out as already seen.
        var pages = EightDishes();
        var firstQueries = new List<string>();
        var first = await Run(pages.Keys, pages, Request("beef brisket"), queriesSeen: firstQueries);

        var laterQueries = new List<string>();
        await Run(pages.Keys, pages, ShowMore(first), queriesSeen: laterQueries);

        Assert.NotEmpty(firstQueries);
        Assert.NotEmpty(laterQueries);
        Assert.Empty(firstQueries.Intersect(laterQueries, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Running_out_of_results_is_an_empty_batch_rather_than_an_error()
    {
        // Exhausting the list is the ordinary end of it. The app reads an empty batch as "that is everything
        // we could verify for this search"; an exception here would show the customer an error instead.
        var pages = FourDishes();
        var first = await Run(pages.Keys, pages, Request("beef brisket"));
        Assert.Equal(4, first.Recipes.Count);

        var second = await Run(pages.Keys, pages, ShowMore(first));

        Assert.Empty(second.Recipes);
    }

    [Fact]
    public async Task A_first_search_that_finds_nothing_still_refuses()
    {
        // The empty batch above is only right for a continuation. A first search with nothing to show must
        // still say so rather than return an empty list that reads as "no recipes exist for this".
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = "<html><body>no recipe here</body></html>",
        };

        await Assert.ThrowsAsync<RecipeSafetyException>(
            () => Run(pages.Keys, pages, Request("beef brisket")));
    }

    [Fact]
    public async Task A_weak_result_is_replaced_by_a_stronger_page_further_down_the_candidates()
    {
        // The client's report was three strong results and a 27%. The search had found 36 candidates and
        // read 12 of them: the fourth acceptance ended the loop and the rest were never fetched. So a full
        // batch that is weak now keeps reading, and a better page displaces the weakest result.
        var basket = Request("beef brisket") with
        {
            Ingredients =
            [
                new IngredientInput("beef brisket", "1 kg"),
                new IngredientInput("onion", "2"),
                new IngredientInput("potato", "4"),
                new IngredientInput("carrot", "3"),
            ],
        };

        // Four dinners that use the brisket and nothing else in the basket, then one that uses all of it.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Beef Brisket Curry", ThinBrisket),
            ["https://b.test/2"] = RecipePage("Beef Brisket Ramen", ThinBrisket),
            ["https://c.test/3"] = RecipePage("Beef Brisket Pie", ThinBrisket),
            ["https://d.test/4"] = RecipePage("Beef Brisket Risotto", ThinBrisket),
            ["https://e.test/5"] = RecipePage("Beef Brisket Hotpot", WholeBasketBrisket),
        };

        var fetched = new List<string>();
        // The absolute floor is switched off here on purpose, so that this test is about the improvement
        // rule and not about where these four fixtures happen to score. With the floor on they are all
        // below it and the batch is three short, which is what the test below this one covers.
        var response = await Run(pages.Keys, pages, basket, fetched, minimumShownPercentage: 0);

        Assert.Equal(4, response.Recipes.Count);

        // The strong page is in the batch and one of the weak four is not, which is the whole point: the
        // batch improved rather than merely growing.
        Assert.Contains(response.Recipes, recipe => recipe.Title == "Beef Brisket Hotpot");
        Assert.Equal(4, response.Recipes.Select(recipe => recipe.Title).Distinct().Count());

        // And it was only reached by reading past the fourth acceptance.
        Assert.Contains("https://e.test/5", fetched);
    }

    [Fact]
    public async Task A_strong_batch_stops_at_the_fourth_page_as_it_always_did()
    {
        // The cost control on the mechanism. A batch that is already good must not spend page reads
        // looking for a fifth opinion, or every search pays for the weak ones.
        var basket = Request("beef brisket") with
        {
            Ingredients = [new IngredientInput("beef brisket", "1 kg")],
        };

        var pages = Enumerable.Range(1, 12).ToDictionary(
            index => $"https://host{index}.test/{index}",
            index => RecipePage($"Beef Brisket {Forms[index % Forms.Length]} {index}", Brisket));

        var fetched = new List<string>();
        var response = await Run(pages.Keys, pages, basket, fetched);

        Assert.Equal(4, response.Recipes.Count);

        // One wave of six, not two. Every result clears the floor, so there is nothing to look for.
        Assert.True(fetched.Count <= 6, $"read {fetched.Count} pages for a strong batch");
    }

    [Fact]
    public async Task A_second_helping_of_the_same_dinner_is_turned_down_for_a_different_one()
    {
        // The client's basket came back as two quesadillas and two fajitas. Every one of those is a
        // distinct recipe and deduplication was right to keep them, because one title says BBQ and the
        // other does not. It is still two dinners, and the search has four slots to fill.
        var basket = MexicanBasket;
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://b.test/2"] = RecipePage("Spiced BBQ Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Beef Fajitas", Mexican, cuisine: "Mexican"),
            ["https://d.test/4"] = RecipePage("Slow Cooker Beef Tacos", Mexican, cuisine: "Mexican"),
            ["https://e.test/5"] = RecipePage("Cheesy Beef Enchiladas", Mexican, cuisine: "Mexican"),
        };

        var response = await Run(pages.Keys, pages, basket);

        Assert.Equal(4, response.Recipes.Count);
        Assert.DoesNotContain(response.Recipes, recipe => recipe.Title == "Spiced BBQ Beef Quesadillas");
        Assert.Equal(4, DishFamily.DistinctFamilies(response.Recipes.Select(recipe => recipe.Title)));
    }

    [Fact]
    public async Task A_repeated_dinner_is_preferred_to_a_result_below_the_floor()
    {
        // Diversity first, but not at any price. Measured on 26 November 2026 the diversity rule filled
        // an Eastern European basket's fourth slot with beetroot dumplings at 31, having turned down a
        // second vinegret -- and a result that weak is the complaint the floor exists to answer.
        //
        // Three strong Mexican dishes, a second quesadilla that was turned down for repeating one, and a
        // genuinely different dinner that uses almost none of the basket.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://b.test/2"] = RecipePage("Beef Fajitas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Slow Cooker Beef Tacos", Mexican, cuisine: "Mexican"),
            ["https://d.test/4"] = RecipePage("BBQ Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://e.test/5"] = RecipePage("Beef Barley Soup", ThinBeefSoup),
        };

        // The two bars stated outright rather than left to the defaults, so the test is about the rule and
        // not about where a particular recipe happens to score: nothing under 70 may be shown, and only a
        // page of 75 or better is worth giving up a different dinner for. The soup uses the beef and
        // nothing else; the quesadillas use the whole basket.
        var response = await Run(
            pages.Keys, pages, MexicanBasket,
            strongMatchPercentage: 75,
            minimumShownPercentage: 70);

        Assert.Equal(4, response.Recipes.Count);
        // The thin soup is a different dinner and is still not worth a slot: it falls below the bar for
        // showing a result at all, which sits below the strong-match floor precisely so that this repair
        // stays rare.
        Assert.DoesNotContain(response.Recipes, recipe => recipe.Title == "Beef Barley Soup");
        Assert.Contains(response.Recipes, recipe => recipe.Title == "BBQ Beef Quesadillas");
    }

    [Fact]
    public async Task A_basket_that_only_cooks_one_dinner_still_returns_a_full_batch()
    {
        // The relaxation. Three results is a worse answer to the customer than two quesadillas, so the
        // diversity rule gives way once there is genuinely nothing else to find.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://b.test/2"] = RecipePage("BBQ Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Grilled Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://d.test/4"] = RecipePage("Smoked Beef Quesadillas", Mexican, cuisine: "Mexican"),
        };

        var response = await Run(pages.Keys, pages, MexicanBasket);

        Assert.Equal(4, response.Recipes.Count);
    }

    [Fact]
    public async Task Cook_with_what_I_have_reads_on_for_a_recipe_that_needs_nothing_bought()
    {
        // The mode used to be a filter over the finished batch, and the batch is chosen on relevance, so
        // it could only succeed by luck: measured live on 26 November 2026 it returned nothing at all,
        // not for the client's three-item basket and not for a thirty-two-item kitchen either. Four
        // recipes picked for how much of the basket they use will nearly always want one more thing.
        //
        // Here the first four pages each need something the kitchen has not got, and the fifth needs
        // nothing. The search has to read past the fourth page to find it.
        var basket = Request("beef") with
        {
            Ingredients =
            [
                new IngredientInput("beef", "500 g"),
                new IngredientInput("onion", "2"),
                new IngredientInput("potato", "4"),
            ],
            OnlyUseAvailableIngredients = true,
        };

        string[] needsShopping = ["500 g beef", "2 onions", "4 potatoes", "200 g chorizo"];
        string[] needsNothing = ["500 g beef", "2 onions", "4 potatoes", "1 tsp salt"];
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Beef and Chorizo Stew", needsShopping),
            ["https://b.test/2"] = RecipePage("Beef Chorizo Pie", needsShopping),
            ["https://c.test/3"] = RecipePage("Chorizo Beef Curry", needsShopping),
            ["https://d.test/4"] = RecipePage("Beef Chorizo Risotto", needsShopping),
            ["https://e.test/5"] = RecipePage("Beef and Potato Hash", needsNothing),
        };

        var fetched = new List<string>();
        var response = await Run(pages.Keys, pages, basket, fetched);

        Assert.Equal("Beef and Potato Hash", Assert.Single(response.Recipes).Title);
        Assert.Contains("https://e.test/5", fetched);
    }

    [Fact]
    public async Task Cook_with_what_I_have_returns_nothing_rather_than_a_recipe_needing_shopping()
    {
        // And when nothing qualifies it says so plainly instead of raising an error, because a narrow
        // question with no answer is an ordinary result: the app shows the message and offers the
        // unfiltered search one tap away.
        var basket = Request("beef") with
        {
            Ingredients = [new IngredientInput("beef", "500 g"), new IngredientInput("onion", "2")],
            OnlyUseAvailableIngredients = true,
        };

        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage(
                "Beef and Chorizo Stew", ["500 g beef", "2 onions", "200 g chorizo"]),
        };

        var response = await Run(pages.Keys, pages, basket);

        Assert.Empty(response.Recipes);
        Assert.Contains("needs nothing bought", response.Notice ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_whose_publisher_names_another_kitchen_is_turned_down()
    {
        // Picking Mexican and being shown a recipe its own publisher calls Indian is a wrong answer
        // however well it fits the basket. The search turns it down while it still has candidates left to
        // read, rather than ranking it low and handing it over anyway.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Beef Madras", Mexican, cuisine: "Indian"),
            ["https://b.test/2"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Beef Fajitas", Mexican, cuisine: "Mexican"),
            ["https://d.test/4"] = RecipePage("Slow Cooker Beef Tacos", Mexican, cuisine: "Mexican"),
            ["https://e.test/5"] = RecipePage("Cheesy Beef Enchiladas", Mexican, cuisine: "Mexican"),
        };

        var response = await Run(pages.Keys, pages, MexicanBasket);

        Assert.Equal(4, response.Recipes.Count);
        Assert.DoesNotContain(response.Recipes, recipe => recipe.Title == "Beef Madras");
    }

    [Fact]
    public async Task A_wrong_kitchen_never_fills_a_batch_even_when_it_is_all_there_is()
    {
        // The other side of the same rule, and it used to go the other way: if the wrong cuisine was all
        // there was, the customer got it and the card said which kitchen it came from. That is a wrong
        // answer dressed as an answer -- somebody who picked Mexican and is handed a Madras has to work
        // out for themselves that the filter is what went wrong.
        //
        // So the batch stays empty and the message says what happened and what to do about it. Nothing
        // fills a batch out of the wrong kitchen, under any circumstances.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Beef Madras", Mexican, cuisine: "Indian"),
        };

        var failure = await Assert.ThrowsAsync<RecipeSafetyException>(
            () => Run(pages.Keys, pages, MexicanBasket));

        Assert.Contains("Mexican", failure.Message, StringComparison.Ordinal);
        Assert.Contains("without the cuisine filter", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_batch_comes_back_short_rather_than_padded_with_a_result_below_the_floor()
    {
        // The floor is absolute, which means it has to be allowed to cost a result. Three Mexican dinners
        // that use the basket, and a fourth page that is a different dinner using almost none of it: the
        // fourth is dropped and the customer gets three, with the response saying so.
        //
        // This is the behaviour the previous round got wrong. The floor was a repair applied at the end,
        // so a weak result stayed whenever there was nothing to swap in -- and a batch went out with a 31
        // in it while the report said nothing below 40 is shown.
        var pages = new Dictionary<string, string>
        {
            ["https://a.test/1"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://b.test/2"] = RecipePage("Beef Fajitas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Slow Cooker Beef Tacos", Mexican, cuisine: "Mexican"),
            ["https://d.test/4"] = RecipePage("Beef Barley Soup", ThinBeefSoup),
        };

        var response = await Run(
            pages.Keys, pages, MexicanBasket,
            strongMatchPercentage: 75,
            minimumShownPercentage: 70);

        Assert.Equal(3, response.Recipes.Count);
        Assert.DoesNotContain(response.Recipes, recipe => recipe.Title == "Beef Barley Soup");
        Assert.Contains("Showing 3 of", response.Notice ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("will not pad a batch out", response.Notice ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_floor_replacement_never_puts_a_second_helping_of_one_dinner_in_the_batch()
    {
        // The bug the client found after the last round: a French basket came back with two gratins even
        // though the diversity rule was in place. The quality floor was swapping a weak result for a
        // stronger page and excusing the page's family on the grounds that the result it displaced was
        // excused -- which is right only when the displaced result is the one whose family is repeated.
        //
        // Here it is not. Three quesadillas would be the result of letting the strong second quesadilla
        // displace the weak taco, so it must not: the batch would hold fewer dinners than before.
        var pages = new Dictionary<string, string>
        {
            // Strong, and the first of its family.
            ["https://a.test/1"] = RecipePage("Ground Beef Quesadillas", Mexican, cuisine: "Mexican"),
            ["https://b.test/2"] = RecipePage("Beef Fajitas", Mexican, cuisine: "Mexican"),
            ["https://c.test/3"] = RecipePage("Cheesy Beef Enchiladas", Mexican, cuisine: "Mexican"),
            // The weakest result in the batch, and the only taco in it.
            ["https://d.test/4"] = RecipePage("Beef Taco Soup", ThinBeefSoup, cuisine: "Mexican"),
            // Strong enough to displace the soup, and a second quesadilla. It must not be let in.
            ["https://e.test/5"] = RecipePage("BBQ Beef Quesadillas", Mexican, cuisine: "Mexican"),
        };

        var response = await Run(
            pages.Keys, pages, MexicanBasket,
            strongMatchPercentage: 75,
            minimumShownPercentage: 10);

        Assert.DoesNotContain(response.Recipes, recipe => recipe.Title == "BBQ Beef Quesadillas");
        Assert.Equal(
            response.Recipes.Count,
            DishFamily.DistinctFamilies(response.Recipes.Select(recipe => recipe.Title)));
    }

    /// <summary>The client's own basket: beef, tortillas and peppers, Mexican, for dinner.</summary>
    private static GenerateRecipesRequest MexicanBasket => Request("beef") with
    {
        Ingredients =
        [
            new IngredientInput("beef", "500 g"),
            new IngredientInput("tortilla", "8"),
            new IngredientInput("bell pepper", "2"),
        ],
        CuisinePreference = "Mexican",
        MealType = "Dinner",
    };

    private static readonly string[] Mexican =
        ["500 g beef mince", "8 tortillas", "2 bell peppers", "100 g cheddar", "1 onion"];

    /// <summary>
    /// Uses the beef and nothing else the customer has, needs a dozen things bought, and leaves the
    /// tortillas in the cupboard. A different dinner from anything else in the batch, and a poor one.
    /// </summary>
    private static readonly string[] ThinBeefSoup =
    [
        "500 g beef shin", "2 litres beef stock", "100 g pearl barley", "2 parsnips", "1 swede",
        "3 sticks celery", "1 leek", "2 bay leaves", "1 tbsp pearl couscous", "50 g kale",
        "1 tsp caraway seeds", "100 ml red wine", "1 tbsp worcestershire sauce", "2 sprigs thyme",
    ];

    private static readonly string[] Forms =
        ["Curry", "Stew", "Pie", "Ramen", "Hotpot", "Risotto", "Biryani", "Tagine"];

    /// <summary>Uses the brisket and nothing else the customer has, so it scores low on the basket.</summary>
    private static readonly string[] ThinBrisket =
        ["1 kg beef brisket", "2 tbsp soy sauce", "1 star anise", "200 ml rice wine", "1 tsp sugar"];

    /// <summary>Uses every item in the basket, so it scores high.</summary>
    private static readonly string[] WholeBasketBrisket =
        ["1 kg beef brisket", "2 onions", "4 potatoes", "3 carrots", "500 ml beef stock"];

    private static GenerateRecipesRequest ShowMore(RecipeGenerationResponse previous) =>
        Request("beef brisket") with
        {
            RecentlyShownRecipeIds = previous.Recipes.Select(recipe => recipe.Id).ToList(),
        };

    /// <summary>Eight genuinely different dinners, so a second batch has somewhere to come from.</summary>
    private static Dictionary<string, string> EightDishes() => new()
    {
        ["https://a.test/1"] = RecipePage("Beef Brisket Curry", Brisket),
        ["https://b.test/2"] = RecipePage("Beef Brisket Stew", Brisket),
        ["https://c.test/3"] = RecipePage("Beef Brisket Pie", Brisket),
        ["https://d.test/4"] = RecipePage("Beef Brisket Ramen", Brisket),
        ["https://e.test/5"] = RecipePage("Beef Brisket Tacos", Brisket),
        ["https://f.test/6"] = RecipePage("Beef Brisket Lasagne", Brisket),
        ["https://g.test/7"] = RecipePage("Beef Brisket Risotto", Brisket),
        ["https://h.test/8"] = RecipePage("Beef Brisket Biryani", Brisket),
    };

    private static Dictionary<string, string> FourDishes() => new()
    {
        ["https://a.test/1"] = RecipePage("Beef Brisket Curry", Brisket),
        ["https://b.test/2"] = RecipePage("Beef Brisket Stew", Brisket),
        ["https://c.test/3"] = RecipePage("Beef Brisket Pie", Brisket),
        ["https://d.test/4"] = RecipePage("Beef Brisket Ramen", Brisket),
    };

    internal static readonly string[] Brisket =
        ["1 kg beef brisket", "2 onions", "500 ml beef stock", "1 tbsp tomato puree"];

    // internal so the basket suite can drive the same stubbed pipeline rather than keep a second copy
    // of it. Extracting the whole harness would mean editing a thousand-line file of passing tests for no
    // behavioural gain.
    internal static async Task<RecipeGenerationResponse> Run(
        IEnumerable<string> urls,
        IReadOnlyDictionary<string, string> pages,
        GenerateRecipesRequest request,
        List<string>? fetched = null,
        string listingTitle = "",
        List<string>? queriesSeen = null,
        RecipeCandidateSource source = RecipeCandidateSource.WebSearch,
        int strongMatchPercentage = 45,
        int minimumShownPercentage = 40,
        List<string>? logged = null)
    {
        var candidates = urls
            .Select(url => new RecipeCandidate(
                url,
                url.Contains("collection", StringComparison.OrdinalIgnoreCase) ? listingTitle : "A recipe",
                null,
                "beef brisket recipe",
                source,
                source == RecipeCandidateSource.ImageSearch ? "A Publisher" : null,
                source == RecipeCandidateSource.ImageSearch ? GoogleImage : null,
                source == RecipeCandidateSource.ImageSearch ? GoogleThumbnail : null))
            .ToList();

        var options = Microsoft.Extensions.Options.Options.Create(new RecipeCatalogOptions
        {
            Provider = "GoogleSearch",
            GoogleSearch = new GoogleSearchOptions
            {
                ApiKey = "test-key",
                MaxQueries = 4,
                ResultsPerQuery = 10,
                MaxPagesRead = 30,
                MaxConcurrentPageReads = 6,
                PageReadTimeoutSeconds = 10,
                StrongMatchPercentage = strongMatchPercentage,
                MinimumShownPercentage = minimumShownPercentage
            },
            PublisherExtraction = new PublisherExtractionOptions { Enabled = true, MaxConcurrentRequests = 5 }
        });

        var publisherPages = new PublisherRecipePageClient(
            new HttpClient(new MapHandler(pages, fetched)),
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 50 }),
            options,
            new TestHostEnvironment("Production"),
            new IngredientNormalizer(),
            NullLogger<PublisherRecipePageClient>.Instance);

        var client = new GoogleRecipeSearchClient(
            new StubDiscovery(candidates, queriesSeen),
            publisherPages,
            new IngredientNormalizer(),
            new RecipeRankingService(new IngredientNormalizer()),
            // No model is configured, so the planner is unavailable and planning stays deterministic --
            // which is what every test in this file is about.
            new LlmQueryPlanner(
                new HttpClient(),
                new IngredientNormalizer(),
                Microsoft.Extensions.Options.Options.Create(new FoodAiOptions()),
                NullLogger<LlmQueryPlanner>.Instance),
            options,
            Microsoft.Extensions.Options.Options.Create(new FoodAiOptions()),
            logged is null
                ? NullLogger<GoogleRecipeSearchClient>.Instance
                : new ListLogger<GoogleRecipeSearchClient>(logged));

        return await client.FindRecipesAsync(request, CancellationToken.None);
    }

    private static GenerateRecipesRequest Request(string main, int maxRecipes = 4) => new()
    {
        Ingredients = [new IngredientInput(main, "1 kg")],
        MainIngredient = main,
        DietaryPreference = "Anything",
        MaxRecipes = maxRecipes,
        Servings = 4
    };

    /// <summary>
    /// A publisher page with no timing fields at all, which is common enough that the app has a label for
    /// it. Under a chosen limit there is nothing to check the limit against.
    /// </summary>
    internal static string RecipePageWithoutTiming(string title, IReadOnlyList<string> ingredients)
    {
        var lines = string.Join(",", ingredients.Select(i => $"\"{i}\""));
        return $$"""
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Recipe","name":"{{title}}",
             "recipeYield":"4",
             "recipeIngredient":[{{lines}}],
             "recipeInstructions":[{"@type":"HowToStep","text":"Publisher method is not copied."}]}
            </script></head><body></body></html>
            """;
    }

    internal static string RecipePage(
        string title,
        IReadOnlyList<string> ingredients,
        string totalTime = "PT1H",
        string servings = "4",
        string? image = null,
        string? cuisine = null,
        string? category = null)
    {
        var lines = string.Join(",", ingredients.Select(i => $"\"{i}\""));
        var imageField = image is null ? "" : $"\"image\":{{\"@type\":\"ImageObject\",\"url\":\"{image}\"}},";
        var categoryField = category is null
            ? ""
            : category.Contains(';')
                ? $"\"recipeCategory\":[{string.Join(",", category.Split(';').Select(part => $"\"{part.Trim()}\""))}],"
                : $"\"recipeCategory\":\"{category}\",";
        var cuisineField = cuisine is null ? "" : $"\"recipeCuisine\":\"{cuisine}\",";
        return $$"""
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Recipe","name":"{{title}}",{{imageField}}{{cuisineField}}{{categoryField}}
             "totalTime":"{{totalTime}}","recipeYield":"{{servings}}",
             "recipeIngredient":[{{lines}}],
             "recipeInstructions":[{"@type":"HowToStep","text":"Publisher method is not copied."}]}
            </script></head></html>
            """;
    }

    private sealed class StubDiscovery(
        IReadOnlyList<RecipeCandidate> candidates,
        List<string>? queriesSeen = null) : IRecipeDiscoveryProvider
    {
        public string Name => "StubSearch";

        public bool IsConfigured => true;

        public Task<IReadOnlyList<RecipeCandidate>> DiscoverAsync(
            IReadOnlyList<string> queries,
            int resultsPerQuery,
            CancellationToken cancellationToken)
        {
            queriesSeen?.AddRange(queries);
            return Task.FromResult(candidates);
        }
    }

    /// <summary>Records the search's own log lines, which are how a batch's decisions are accounted for.</summary>
    private sealed class ListLogger<T>(List<string> lines) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Add(formatter(state, exception));
    }

    /// <summary>Serves a different page per URL, and records which ones were actually asked for.</summary>
    private sealed class MapHandler(IReadOnlyDictionary<string, string> pages, List<string>? fetched)
        : HttpMessageHandler
    {
        private readonly Lock _gate = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (fetched is not null)
            {
                lock (_gate)
                {
                    fetched.Add(url);
                }
            }

            if (!pages.TryGetValue(url, out var html))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html")
            });
        }
    }
}
