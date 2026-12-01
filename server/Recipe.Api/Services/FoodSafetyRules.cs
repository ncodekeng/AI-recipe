using System.Text.RegularExpressions;

namespace Recipe.Api.Services;

internal static partial class FoodSafetyRules
{
    private static readonly IReadOnlyDictionary<string, string[]> AllergenTerms =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Peanuts"] = ["peanut", "peanuts", "groundnut", "groundnuts", "satay sauce"],
            ["Tree nuts"] =
            [
                "almond", "almonds", "walnut", "walnuts", "cashew", "cashews", "pistachio",
                "pistachios", "pecan", "pecans", "hazelnut", "hazelnuts", "macadamia",
                "macadamias", "brazil nut", "brazil nuts", "marzipan", "praline", "pesto"
            ],
            ["Milk"] =
            [
                "milk", "cheese", "cream", "butter", "ghee", "yogurt", "yoghurt", "whey",
                "casein", "caseinate", "lactose", "buttermilk", "creme fraiche", "custard"
            ],
            ["Eggs"] =
            [
                "egg", "eggs", "albumen", "mayonnaise", "mayo", "aioli", "meringue",
                "hollandaise"
            ],
            ["Gluten cereals"] =
            [
                "wheat", "flour", "bread", "breadcrumbs", "pasta", "couscous", "semolina",
                "barley", "rye", "spelt", "seitan", "bulgur", "soy sauce"
            ],
            ["Soy"] = ["soy", "soya", "tofu", "tempeh", "edamame", "miso", "soy sauce"],
            ["Fish"] =
            [
                "fish", "salmon", "tuna", "cod", "anchovy", "anchovies", "sardine", "sardines",
                "fish sauce", "worcestershire sauce"
            ],
            ["Crustaceans"] = ["shrimp", "shrimps", "prawn", "prawns", "crab", "crabs", "lobster", "lobsters", "crayfish"],
            ["Molluscs"] = ["mussel", "mussels", "oyster", "oysters", "scallop", "scallops", "squid", "octopus", "clam", "clams"],
            ["Sesame"] = ["sesame", "tahini"],
            ["Celery"] = ["celery", "celeriac"],
            ["Mustard"] = ["mustard"],
            ["Lupin"] = ["lupin", "lupine"],
            ["Sulphites"] = ["sulphite", "sulphites", "sulfite", "sulfites", "sulphur dioxide", "sulfur dioxide"]
        };

    private static readonly string[] MeatTerms =
    [
        "chicken", "beef", "pork", "lamb", "turkey", "duck", "bacon", "ham", "prosciutto",
        "pancetta", "sausage", "sausages", "gelatin", "gelatine", "lard",
        // A publisher names the cut far more often than the animal, and the list named only animals. A
        // live search for a vegetarian returned "Steak, courgette & summer bean salad" whose ingredients
        // read "250g sirloin or rump steaks": no word in the list above appears in that line.
        "steak", "steaks", "sirloin", "rump", "ribeye", "rib eye", "brisket", "mince", "minced meat",
        "veal", "venison", "rabbit", "goose", "goat meat", "mutton", "oxtail", "liver", "kidneys",
        "chorizo", "salami", "pepperoni", "pastrami", "meatball", "meatballs", "poultry"
    ];

    private static readonly string[] FishAndSeafoodTerms =
        AllergenTerms["Fish"]
            .Concat(AllergenTerms["Crustaceans"])
            .Concat(AllergenTerms["Molluscs"])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static readonly string[] AnimalProductTerms =
        MeatTerms
            .Concat(FishAndSeafoodTerms)
            .Concat(AllergenTerms["Milk"])
            .Concat(AllergenTerms["Eggs"])
            .Concat(["honey"])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static readonly string[] HalalStyleExclusions =
    [
        "pork", "bacon", "ham", "prosciutto", "pancetta", "lard", "gelatin", "gelatine",
        "alcohol", "wine", "beer", "lager", "ale", "cider", "brandy", "rum", "liqueur",
        "mirin", "sake", "cooking wine"
    ];

    public static bool IsExcluded(
        string ingredient,
        IReadOnlyList<string> allergens,
        string dietaryPreference) =>
        FindConflicts([ingredient], allergens, dietaryPreference, []).Count > 0;

    public static IReadOnlyList<string> FindConflicts(
        IEnumerable<string> recipeText,
        IReadOnlyList<string> allergens,
        string dietaryPreference,
        IReadOnlyList<string> avoidIngredients)
    {
        var normalizedText = recipeText
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(Normalize)
            .ToList();
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var allergen in allergens.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var canonical = CanonicalAllergen(allergen);
            var terms = AllergenTerms.TryGetValue(canonical, out var mapped)
                ? mapped
                : [allergen.Trim()];
            AddMatches(normalizedText, terms, canonical, conflicts, FreeOfSubjects(canonical));
        }

        var preference = dietaryPreference.Trim();
        if (preference.Equals("Vegan", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, AnimalProductTerms, "Vegan", conflicts, "animal", "meat", "dairy");
        }
        else if (preference.Equals("Vegetarian", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, MeatTerms.Concat(FishAndSeafoodTerms), "Vegetarian", conflicts, "meat");
        }
        else if (preference.Equals("Pescatarian", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, MeatTerms, "Pescatarian", conflicts, "meat");
        }
        else if (preference.Equals("Gluten-free", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, AllergenTerms["Gluten cereals"], "Gluten-free", conflicts, "gluten", "wheat");
        }
        else if (preference.Equals("Dairy-free", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, AllergenTerms["Milk"], "Dairy-free", conflicts, "dairy", "milk");
        }
        else if (preference.Equals("Halal-style", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(normalizedText, HalalStyleExclusions, "Halal-style", conflicts);
        }
        else if (preference.Equals("Kosher-style", StringComparison.OrdinalIgnoreCase))
        {
            AddMatches(
                normalizedText,
                HalalStyleExclusions.Take(7).Concat(FishAndSeafoodTerms),
                "Kosher-style",
                conflicts);

            var containsMeat = normalizedText.Any(text => MeatTerms.Any(term => ContainsPhrase(text, term)));
            var containsDairy = normalizedText.Any(text => AllergenTerms["Milk"].Any(term => ContainsPhrase(text, term)));
            if (containsMeat && containsDairy)
            {
                conflicts.Add("Kosher-style: meat and dairy combination");
            }
        }

        foreach (var avoided in avoidIngredients.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            AddMatches(normalizedText, [avoided.Trim()], "Avoid", conflicts);
        }

        return conflicts.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// What a publisher writes when a line is deliberately free of something: "gluten-free pasta",
    /// "dairy free spread", "no egg", "meat-free mince". Normalisation has already turned the hyphen into
    /// a space, so these are plain phrases.
    ///
    /// Read per line and never across the recipe, which is what keeps it safe: "gluten-free pasta" on one
    /// line does not excuse plain flour on the next, so a recipe carrying both still conflicts. A line
    /// that says "not gluten free" is not a claim of freedom and is left alone.
    /// </summary>
    private static bool DeclaresFreeOf(string normalizedLine, string subject)
    {
        foreach (var phrase in new[]
                 {
                     $"{subject} free", $"free from {subject}", $"free of {subject}",
                     $"no {subject}", $"without {subject}",
                 })
        {
            if (!ContainsPhrase(normalizedLine, phrase))
            {
                continue;
            }

            // "not gluten free" and "contains gluten" are the opposite claim.
            if (ContainsPhrase(normalizedLine, $"not {phrase}") || ContainsPhrase(normalizedLine, $"contains {subject}"))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// A term counts as a conflict unless the very line it appears on says the line is free of the thing.
    ///
    /// "pasta" is in the gluten list, correctly -- ordinary pasta is wheat. Without this, a recipe calling
    /// for gluten-free pasta was judged a gluten conflict and the whole batch was dropped for the person
    /// who most needed it. Removing pasta from the list would have been the wrong repair: it would let
    /// ordinary pasta through for everyone.
    /// </summary>
    private static void AddMatches(
        IReadOnlyList<string> normalizedText,
        IEnumerable<string> terms,
        string restriction,
        ISet<string> conflicts,
        params string[] freeOfSubjects)
    {
        foreach (var term in terms)
        {
            foreach (var text in normalizedText)
            {
                if (!ContainsPhrase(text, term))
                {
                    continue;
                }

                if (freeOfSubjects.Any(subject => DeclaresFreeOf(text, subject)))
                {
                    continue;
                }

                conflicts.Add($"{restriction}: {term}");
                break;
            }
        }
    }

    /// <summary>
    /// The word a publisher would use to declare a line free of this allergen. Deliberately narrow: a
    /// "nut free" claim must not excuse peanuts, so peanuts answer to "peanut" alone.
    /// </summary>
    private static string[] FreeOfSubjects(string canonicalAllergen) => canonicalAllergen switch
    {
        "Gluten cereals" => ["gluten", "wheat"],
        "Milk" => ["dairy", "milk", "lactose"],
        "Eggs" => ["egg"],
        "Peanuts" => ["peanut"],
        "Tree nuts" => ["tree nut"],
        "Soya" => ["soya", "soy"],
        "Fish" => ["fish"],
        "Crustaceans" => ["shellfish", "crustacean"],
        "Molluscs" => ["shellfish", "mollusc"],
        "Sesame" => ["sesame"],
        "Mustard" => ["mustard"],
        "Celery" => ["celery"],
        "Sulphites" => ["sulphite", "sulfite"],
        "Lupin" => ["lupin"],
        _ => [],
    };

    private static string CanonicalAllergen(string value) => value.Trim().ToLowerInvariant() switch
    {
        "tree nut" or "tree nuts" => "Tree nuts",
        "milk" or "dairy" => "Milk",
        "egg" or "eggs" => "Eggs",
        "wheat" or "gluten" or "gluten cereals" => "Gluten cereals",
        "peanut" or "peanuts" => "Peanuts",
        "soy" or "soya" => "Soy",
        "fish" => "Fish",
        "shellfish" or "crustacean" or "crustaceans" => "Crustaceans",
        "mollusc" or "molluscs" => "Molluscs",
        "sesame" => "Sesame",
        "celery" => "Celery",
        "mustard" => "Mustard",
        "lupin" or "lupine" => "Lupin",
        "sulphites" or "sulfites" => "Sulphites",
        _ => value.Trim()
    };

    private static bool ContainsPhrase(string normalizedText, string phrase)
    {
        var normalizedPhrase = Normalize(phrase);
        return normalizedPhrase.Length > 0 &&
               $" {normalizedText} ".Contains($" {normalizedPhrase} ", StringComparison.Ordinal);
    }

    private static string Normalize(string value) =>
        WhitespaceRegex().Replace(NonAlphaNumericRegex().Replace(value.ToLowerInvariant(), " "), " ").Trim();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
