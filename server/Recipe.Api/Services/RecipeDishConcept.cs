using System.Text.RegularExpressions;

namespace Recipe.Api.Services;

/// <summary>
/// Tells one dish from another, and a recipe from a page that merely lists recipes.
///
/// Both exist because a search for one basket kept coming back as the same dinner several times over.
/// Measured on 24 November 2026, asking for four recipes from chicken, rice and tomato returned
/// "Garlic and Tomato Chicken with Rice", "One pot tomato basil chicken rice", "One Pot Chicken and
/// Tomato Rice" and "One Pot Italian Chicken and Rice" -- four publishers, one dish. Deduplication ran on
/// the source URL alone, so four pages about one dinner counted as four results.
///
/// The same measurement turned up a second fault: "41 Best Brisket Recipes &amp; Ideas" and a bare
/// "Beef brisket recipes" were returned as if they were recipes. They are category indexes. Someone who
/// taps one gets a list of links rather than something to cook.
/// </summary>
public static class RecipeDishConcept
{
    // Words that describe how a recipe is written up rather than what the dish is. Removing them lets
    // "One Pot Chicken and Tomato Rice" and "Garlic and Tomato Chicken with Rice" be recognised as the
    // same dinner, which is the whole point.
    //
    // Deliberately conservative about cooking methods. "slow" and "roast" are here, but "barbecue",
    // "curry" and "stew" are not: they change what the dish IS, and merging them would hide real variety
    // rather than reveal duplication.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "with", "in", "of", "for", "on", "to", "from", "your", "my", "our",
        "easy", "best", "quick", "simple", "perfect", "ultimate", "classic", "authentic", "homemade",
        "delicious", "amazing", "favourite", "favorite", "great", "super", "real", "proper", "traditional",
        "recipe", "recipes", "style", "styled", "make", "makes", "made", "making", "how",
        "minute", "minutes", "min", "mins", "hour", "hours",
        "one", "two", "1", "2", "pot", "pan", "tray", "sheet", "dish", "bowl", "skillet",
        "oven", "slow", "cooker", "instant", "air", "fryer", "pressure", "batch", "cook", "cooked",
        "cooking", "bake", "baked", "fashioned", "old", "new",
        "weeknight", "night", "dinner", "lunch", "supper", "meal", "serves", "serving", "servings",
        "ever", "ideas", "idea", "guide", "simply", "really", "very", "so",
    };

    // Words that decide what a dish IS rather than how it is written up. Two titles that disagree on
    // these are different dinners however much else they share, which is what separates "Barbecue Beef
    // Brisket" from "Slow-Roast Beef Brisket" -- two words apart, but nobody would call them one recipe.
    //
    // Overlap scoring alone cannot make that call: those two share "beef" and "brisket" and differ by one
    // token, scoring higher than "Garlic and Tomato Chicken with Rice" against "One pot tomato basil
    // chicken rice", which genuinely IS one dinner. Method and form have to be compared separately.
    /// <summary>
    /// How the dish was cooked. Two titles that disagree here are different dinners, always: a barbecue
    /// brisket and a slow-roast brisket are two words apart and nobody would call them one recipe.
    /// </summary>
    private static readonly HashSet<string> Methods = new(StringComparer.OrdinalIgnoreCase)
    {
        "barbecue", "bbq", "grill", "grilled", "fried", "fry", "stir", "roast", "roasted", "smoked",
        "braised", "poached", "steamed", "pickled", "marinated", "stuffed", "battered", "crumbed",
    };

    /// <summary>
    /// What the dish is served as. Normally this separates dinners too -- a chicken rice and a chicken
    /// rice soup are not one recipe -- but unlike a cooking method it can be redundant, because a dish
    /// name often carries its own form. Fajitas come in tortillas by definition, so "Ground Beef Fajitas"
    /// and "Ground Beef Fajita Tacos" are one dinner written up twice even though only the second says
    /// taco. That exception is allowed in IsSameDish, and only when the table recognises both titles as
    /// the same dish; a form word is otherwise treated exactly as a method word.
    /// </summary>
    /// <summary>
    /// Forms grouped by the dinner they name, in a fixed order, with every spelling that names it. The
    /// grouping is what <see cref="FormWord"/> needs: "lasagne" and "lasagna" are one kind of dinner, and
    /// no stemmer brings them together because they differ before any suffix. The order is fixed so that
    /// one title always yields one answer.
    /// </summary>
    private static readonly (string Family, string[] Spellings)[] FormFamilies =
    [
        // A casserole and a hotpot are a stew. They were three families, which made a lamb hotpot and a
        // beef casserole two different dinners in the same batch; a diner would call both of them stew.
        ("curry", ["curry"]), ("stew", ["stew", "casserole", "hotpot"]),
        ("soup", ["soup", "broth"]), ("salad", ["salad"]),
        ("sandwich", ["sandwich", "toastie", "panini", "panino"]), ("burger", ["burger"]), ("wrap", ["wrap"]),
        ("taco", ["taco"]), ("burrito", ["burrito"]), ("pie", ["pie", "pasty"]), ("tart", ["tart"]),
        ("quiche", ["quiche"]), ("frittata", ["frittata", "omelette"]), ("pancake", ["pancake"]),
        ("fritter", ["fritter"]), ("risotto", ["risotto"]), ("paella", ["paella"]),
        ("lasagne", ["lasagne", "lasagna"]), ("pizza", ["pizza"]),
        ("kebab", ["kebab", "skewer"]), ("noodles", ["noodle", "noodles"]), ("ramen", ["ramen"]),
        ("pho", ["pho"]), ("sushi", ["sushi"]), ("dumpling", ["dumpling"]), ("chilli", ["chilli", "chili"]),
        ("ragu", ["ragu", "bolognese"]), ("carbonara", ["carbonara"]), ("tagine", ["tagine"]),
        ("biryani", ["biryani"]), ("pilaf", ["pilaf", "pilau"]), ("stroganoff", ["stroganoff"]),
        ("schnitzel", ["schnitzel"]), ("meatballs", ["meatball", "meatballs"]),
        ("nuggets", ["nugget", "nuggets"]), ("wellington", ["wellington"]), ("crumble", ["crumble"]),
        ("gratin", ["gratin"]), ("parmigiana", ["parmigiana"]),
    ];

    private static readonly HashSet<string> Forms =
        FormFamilies.SelectMany(entry => entry.Spellings).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Distinguishers =
        Methods.Concat(Forms).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Tokens are stemmed before comparison, so the lookup set has to be stemmed the same way or
    // "barbecue" would never match the "barbecu" a title reduces to.
    private static readonly HashSet<string> DistinguisherStems =
        Distinguishers.Select(Stem).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MethodStems =
        Methods.Select(Stem).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // A title that is a list of recipes rather than one. Checked after the publisher suffix is removed,
    // so "Beef brisket recipes - Jamie Oliver" is caught by the same rule as a bare "Beef brisket recipes".
    private static readonly Regex CountedRoundup = new(@"^\s*\d+\s", RegexOptions.Compiled);
    private static readonly Regex RoundupPhrase = new(
        @"\b(best|top|favourite|favorite)\b[^.]*\brecipes\b|\brecipe\s+(ideas|collection|roundup)\b|\bcollection\b|\bround[\s-]?up\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EndsInRecipesPlural = new(@"\brecipes\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NonWord = new(@"[^\p{L}\p{N}\s]+", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.Compiled);

    // Category, tag and search paths. A real recipe lives at a path of its own; these are indexes.
    private static readonly string[] IndexPathMarkers =
    [
        "/search", "/tag/", "/tags/", "/category/", "/categories/", "/collection", "/topics/", "/cuisine/",
    ];

    // Hosts that never carry a publisher recipe with schema.org data, grouped by why they turn up.
    //
    // This exists for the image search. Searching Google Images for "rack of lamb" surfaces the picture
    // wherever it was posted, and a great deal of food photography lives on pinboards, social feeds, stock
    // libraries and supermarket product pages. Every one of those costs a publisher fetch to discover it
    // holds no recipe, and a Pinterest board in particular looks exactly like a recipe until it is read.
    // The web search returns these far less often, which is why the filter arrived with image search.
    private static readonly string[] UnsuitableHosts =
    [
        // Pinboards and social feeds: a photograph with a caption, and the recipe somewhere else entirely.
        "pinterest.", "instagram.com", "facebook.com", "twitter.com", "x.com", "tiktok.com",
        "youtube.com", "youtu.be", "reddit.com", "tumblr.com", "flickr.com", "threads.net",
        // Stock photo libraries: a picture of a dinner for sale, never a recipe.
        "shutterstock.com", "gettyimages.", "istockphoto.com", "alamy.com", "dreamstime.com",
        "123rf.com", "depositphotos.com", "unsplash.com", "pexels.com", "stock.adobe.com",
        // Shopping and groceries: an ingredient to buy, not a dinner to cook.
        "amazon.", "ebay.", "etsy.com", "tesco.com", "sainsburys.co.uk", "asda.com", "waitrose.com",
        "morrisons.com", "ocado.com", "aldi.co.uk", "lidl.co.uk", "walmart.com", "instacart.com",
        // Question-and-answer and wikis: prose about food rather than a recipe with ingredients.
        "quora.com", "wikipedia.org", "wikihow.com", "tripadvisor.",
    ];

    /// <summary>
    /// Is this host one that cannot hold a publisher recipe, whatever the page is called?
    ///
    /// Separate from <see cref="IsListingPage"/> so the two stay countable apart in the logs: one is a page
    /// that lists recipes, this is a site that does not publish them.
    /// </summary>
    public static bool IsUnsuitableSource(string? sourceUrl)
    {
        if (!Uri.TryCreate(sourceUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return UnsuitableHosts.Any(unsuitable =>
            unsuitable.EndsWith('.')
                // "pinterest." matches pinterest.com, pinterest.co.uk and the rest of the country domains.
                ? host.Contains(unsuitable, StringComparison.Ordinal)
                : host == unsuitable || host.EndsWith("." + unsuitable, StringComparison.Ordinal));
    }

    /// <summary>
    /// Is this a roundup, category index or search-results page rather than a single recipe?
    /// </summary>
    public static bool IsListingPage(string? title, string? sourceUrl)
    {
        var dish = StripPublisherSuffix(title);

        if (!string.IsNullOrWhiteSpace(dish))
        {
            // "41 Best Brisket Recipes & Ideas"
            if (CountedRoundup.IsMatch(dish) && dish.Contains("recipe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // "Best brisket recipes", "Recipe ideas", "Our favourite chicken recipes"
            if (RoundupPhrase.IsMatch(dish))
            {
                return true;
            }

            // A bare plural: "Beef brisket recipes". A single recipe is titled "... Recipe", not "... Recipes".
            if (EndsInRecipesPlural.IsMatch(dish))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(sourceUrl) || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');

        // A query string on a recipe page is usually a search: /recipes?q=brisket
        if (!string.IsNullOrEmpty(uri.Query))
        {
            return true;
        }

        if (IndexPathMarkers.Any(marker => path.Contains(marker, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // The section root itself -- /recipes, /recipes/beef -- rather than a page beneath it. A real
        // recipe URL carries a slug naming the dish, which is longer than one short segment.
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        return segments.Length <= 2
            && segments[0].Equals("recipes", StringComparison.OrdinalIgnoreCase)
            && (segments.Length == 1 || segments[1].Length <= 12);
    }

    /// <summary>
    /// The kind of dinner this title names, where it names one: a soup, a curry, a taco, a pizza. The
    /// family name rather than the spelling found, so that a lasagne and a lasagna are one answer.
    ///
    /// For <see cref="DishFamily"/>, which needs a family for the titles the culinary table does not hold.
    /// </summary>
    /// <summary>
    /// Words that turn the form word in front of them into a flavour rather than the dish. "Taco Stuffed
    /// Peppers" is stuffed peppers that taste of tacos; the diner is eating a pepper. The same shape covers
    /// "taco seasoned chicken", "curry spiced cauliflower", "katsu style chicken" -- a form word modifying
    /// a dish is not that dish, in any kitchen.
    /// </summary>
    private static readonly HashSet<string> FlavourModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "stuffed", "seasoned", "spiced", "flavoured", "flavored", "style", "styled", "inspired",
        "crusted", "rubbed", "marinated", "dusted", "topped",
    };

    /// <summary>
    /// The kind of dinner a title names, or null when it names none.
    ///
    /// Position decides, because English puts the head of a dish name last: "beef tacos" is tacos, "beef
    /// taco salad" is a salad. The first match used to win, which made both of those tacos and let "Taco
    /// Stuffed Peppers" be counted as an actual taco -- the fault the Mexican basket was written to catch.
    /// </summary>
    public static string? FormWord(string? title)
    {
        var ordered = OrderedTokens(title);
        if (ordered.Count == 0)
        {
            return null;
        }

        string? head = null;
        for (var i = 0; i < ordered.Count; i++)
        {
            var family = FormFamilies
                .FirstOrDefault(entry => entry.Spellings.Any(spelling => Stem(spelling) == ordered[i]))
                .Family;
            if (family is null)
            {
                continue;
            }

            // A form word followed by a flavour modifier is describing what comes after it, not itself.
            if (ordered.Skip(i + 1).Any(FlavourModifiers.Contains))
            {
                continue;
            }

            head = family;
        }

        return head;
    }

    /// <summary>
    /// The title's content words in the order the publisher wrote them, stemmed the same way Tokens stems
    /// them. Tokens itself is a set, because overlap scoring does not care about order; this does.
    /// </summary>
    private static List<string> OrderedTokens(string? title)
    {
        var dish = StripPublisherSuffix(title);
        if (string.IsNullOrWhiteSpace(dish))
        {
            return [];
        }

        var cleaned = WhitespaceRun.Replace(NonWord.Replace(dish, " "), " ").Trim();
        var ordered = new List<string>();
        foreach (var token in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Everything after a joining word is an accompaniment: "steak with a green salad" is a steak.
            if (token.Equals("with", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("served", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (token.Length > 1 && !Filler.Contains(token))
            {
                ordered.Add(Stem(token));
            }
        }

        return ordered;
    }

    /// <summary>
    /// The dish a title describes, reduced to its content words so that two write-ups of one dinner match.
    /// Returns an empty string when a title says nothing identifying.
    /// </summary>
    public static string Normalize(string? title)
    {
        var tokens = Tokens(title);
        return tokens.Count == 0 ? string.Empty : string.Join(' ', tokens);
    }

    /// <summary>
    /// Are these two titles the same dish?
    ///
    /// Two tests, because one does not work. First the dish must agree on method and form: a barbecue and
    /// a roast are different dinners even when every other word matches. Only then does word overlap
    /// decide, at 0.55, a threshold measured against real search output rather than picked -- "Garlic and
    /// Tomato Chicken with Rice" against "One pot tomato basil chicken rice" scores 0.6 and is one dinner
    /// written up twice, which is exactly the duplication worth removing.
    /// </summary>
    public static bool IsSameDish(string? first, string? second)
    {
        var a = Tokens(first);
        var b = Tokens(second);
        if (a.Count == 0 || b.Count == 0)
        {
            // Nothing identifying to compare. Treating that as "same" would silently drop recipes.
            return false;
        }

        // The culinary table's own answer first, where it has one, because word overlap cannot reach these.
        //
        // Measured on 26 November 2026, three of the four results for a Korean basket were bibimbap --
        // "Easy Bibimbap Bowl Recipe", "Bibimbap (Korean Mixed Rice Bowl)" and "Simple Veggie Bibimbap" --
        // and an Italian basket returned "Cheesy Lasagna" and "Classic lasagne". Overlap scores those pairs
        // at a third or less, and stemming cannot bring "lasagna" and "lasagne" together, because the two
        // spellings differ before any suffix a stemmer would trim. The table already holds both spellings
        // as one dish, so it is asked.
        var dish = CuisineDishes.DishNameFrom(first);
        var agreedDish = dish is not null &&
                         dish.Equals(CuisineDishes.DishNameFrom(second), StringComparison.OrdinalIgnoreCase);

        // A method or form the dish already implies is the publisher describing it, not a different dinner.
        // Fajitas come in tortillas and pad see ew is stir-fried, so "Ground Beef Fajitas" against "Ground
        // Beef Fajita Tacos", and "Shrimp Pad See Ew" against "Pad See Ew (Thai Stir-Fried Noodles)", are
        // each one dish described at two lengths. Only excused when the table agrees both titles are that
        // dish, and only for the method the table itself declares -- a grill and a fry are still two
        // dinners whatever the dish is called.
        var implied = agreedDish ? ImpliedWords(dish!) : [];

        var methodsA = Distinguishing(a, MethodStems, implied);
        var methodsB = Distinguishing(b, MethodStems, implied);
        if (!methodsA.SetEquals(methodsB))
        {
            return false;
        }

        if (agreedDish)
        {
            // Unless the two titles name different main ingredients, which a broad dish name cannot settle:
            // beef tacos and chicken tacos are both tacos and are not one dinner. Only ingredients the
            // normalizer recognises count, so that "Simple Veggie Bibimbap" against "Easy Bibimbap Bowl"
            // -- which differ by adjectives -- still reads as one dish.
            return !NameDifferentIngredients(a, b);
        }

        // No agreed dish, so a form word separates the two titles exactly as a method word does: a chicken
        // rice and a chicken rice soup are different dinners, and so are a beef brisket and beef brisket
        // tacos, where the brisket is a cut of meat rather than a dish that already comes in a tortilla.
        var formsA = Distinguishing(a, DistinguisherStems, implied);
        var formsB = Distinguishing(b, DistinguisherStems, implied);
        if (!formsA.SetEquals(formsB))
        {
            return false;
        }

        if (a.SetEquals(b))
        {
            return true;
        }

        var shared = a.Count(token => b.Contains(token));

        // One title's content words all appearing in the other is one dinner written up at greater length:
        // "Easy chicken curry" inside "Best Indian Chicken Curry With Yoghurt", "Aubergine parmigiana"
        // inside "Aubergine Parmigiana (Melanzane alla Parmigiana)". Overlap scoring cannot catch those,
        // because every extra word the fuller title carries counts against the score: both pairs land on
        // 0.50 against the 0.55 threshold, and each took two of four slots in a measured search.
        //
        // Two content words at least, so a title that reduces to a single ingredient cannot absorb
        // everything mentioning it -- "Quick Baked Potatoes" is just "potato" once filler is dropped. The
        // method and form test above has already run, which is what still keeps "Beef Brisket" apart from
        // "Beef Brisket Tacos" even though one contains the other.
        var smaller = Math.Min(a.Count, b.Count);
        if (smaller >= 2 && shared == smaller)
        {
            return true;
        }

        var union = a.Count + b.Count - shared;
        return union > 0 && (double)shared / union >= 0.55;
    }

    /// <summary>
    /// The method and form words of one title, minus any the dish itself implies. Stemmed, because the
    /// tokens they are compared against are.
    /// </summary>
    private static HashSet<string> Distinguishing(
        HashSet<string> tokens, HashSet<string> vocabulary, HashSet<string> implied) =>
        tokens
            .Where(vocabulary.Contains)
            .Where(token => !implied.Contains(token))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What a dish name already says about itself: the words of the name, and the cooking method the table
    /// records for it. A publisher who repeats either is not describing a second dinner.
    /// </summary>
    private static HashSet<string> ImpliedWords(string dishName)
    {
        var implied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in dishName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            implied.Add(Stem(word));
        }

        // Every spelling of the method the table declares, because a title writes "stir-fried" where the
        // table writes "fry" and no suffix rule connects the two.
        foreach (var spelling in CulinaryWords.SpellingsOf(CuisineDishes.DeclaredMethod(dishName)))
        {
            implied.Add(spelling);
        }

        // The forms the dish's own carrier accounts for -- a tortilla dish is served wrapped whether or not
        // the publisher writes the word. The table derives these from the dish's core ingredients.
        foreach (var form in CuisineDishes.ImpliedForms(dishName))
        {
            implied.Add(Stem(form));
        }

        return implied;
    }

    /// <summary>
    /// Do these two titles name different main ingredients? Only ingredients the normalizer recognises
    /// count, and only where each title names one the other does not -- a title that merely says less is
    /// the same dinner written up more briefly, not a different one.
    /// </summary>
    private static bool NameDifferentIngredients(HashSet<string> a, HashSet<string> b)
    {
        var onlyA = Ingredients(a.Except(b, StringComparer.OrdinalIgnoreCase));
        var onlyB = Ingredients(b.Except(a, StringComparer.OrdinalIgnoreCase));
        return onlyA.Count > 0 && onlyB.Count > 0 && !onlyA.Overlaps(onlyB);
    }

    private static HashSet<string> Ingredients(IEnumerable<string> tokens) =>
        tokens
            .Where(token => IngredientNormalizer.Shared.IsKnownConcept(token))
            .Select(token => IngredientNormalizer.Shared.Normalize(token))
            .Where(concept => concept.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> Tokens(string? title)
    {
        var dish = StripPublisherSuffix(title);
        if (string.IsNullOrWhiteSpace(dish))
        {
            return [];
        }

        var cleaned = WhitespaceRun.Replace(NonWord.Replace(dish, " "), " ").Trim();
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Single letters carry no dish identity and would inflate the overlap score.
            if (token.Length > 1 && !Filler.Contains(token))
            {
                tokens.Add(Stem(token));
            }
        }

        return tokens;
    }

    /// <summary>
    /// Enough stemming to match the forms one word actually takes across recipe titles: "cheese" and
    /// "cheesy", "tomato" and "tomatoes", "egg" and "eggy". Without it, "Bread with Egg and Cheese" and
    /// "Cheesy Egg Bread Bake" -- which a live search returned as two of its three results -- score as
    /// different dishes on a word they share.
    ///
    /// Deliberately crude. A real stemmer would be a dependency and a source of surprises; this only has
    /// to make two spellings of one ingredient meet, and it never shortens a word below three letters,
    /// where trimming starts merging words that have nothing to do with each other.
    /// </summary>
    private static string Stem(string token) => CulinaryWords.Stem(token);

    /// <summary>
    /// Drops a trailing publisher credit -- "... - Jamie Oliver", "... | BBC Good Food" -- which names the
    /// site rather than the dish and would otherwise make two write-ups of one dinner look different.
    /// </summary>
    private static string StripPublisherSuffix(string? title)
    {
        var value = (title ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var cut = value.LastIndexOfAny(['|', '–', '—']);
        if (cut > 0)
        {
            value = value[..cut];
        }

        // " - " only with spaces around it: hyphenated dishes such as "Slow-Roast Beef" must survive.
        var dash = value.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            value = value[..dash];
        }

        return value.Trim();
    }
}
