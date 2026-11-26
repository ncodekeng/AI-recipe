namespace Recipe.Api.Services;

/// <summary>
/// The word handling that comparing dish names needs, in one place because three callers need the same
/// answers and two of them disagreeing would be a silent bug.
///
/// It exists because matching a publisher's title against a table of dish names is not string equality.
/// A title says "Fajita Tacos" where the table says "fajitas", and says "Stir-Fried" where the table says
/// the method is "fry". Neither gap closes by itself.
/// </summary>
public static class CulinaryWords
{
    /// <summary>
    /// Enough stemming to match the forms one word actually takes across recipe titles: "cheese" and
    /// "cheesy", "tomato" and "tomatoes", "fajitas" and "fajita".
    ///
    /// Deliberately crude. A real stemmer would be a dependency and a source of surprises; this only has
    /// to make two spellings of one word meet, and it never shortens a word below three letters, where
    /// trimming starts merging words that have nothing to do with each other.
    /// </summary>
    public static string Stem(string token)
    {
        var value = token.ToLowerInvariant();
        if (value.Length > 3 && value.EndsWith("es", StringComparison.Ordinal))
        {
            value = value[..^2];
        }
        else if (value.Length > 3 && value.EndsWith('s'))
        {
            value = value[..^1];
        }

        if (value.Length > 3 && (value.EndsWith('e') || value.EndsWith('y')))
        {
            value = value[..^1];
        }

        return value;
    }

    /// <summary>Every word of a phrase, stemmed, with punctuation and single letters dropped.</summary>
    public static IEnumerable<string> StemAll(string? phrase) =>
        (phrase ?? string.Empty)
            .Split([' ', '-', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length > 1)
            .Select(Stem);

    /// <summary>
    /// How a publisher writes the cooking method the table records in one word. The table says "fry"; a
    /// title says "fried", "stir-fried" or "pan-fried", and no suffix rule connects "fry" to "fried",
    /// because the y became an i before the suffix was added.
    ///
    /// Only the methods the table actually uses, and only the spellings that mean the same thing. A braise
    /// is listed under stew because a publisher calling one the other is describing the same dinner, while
    /// a grill is its own method and shares nothing.
    /// </summary>
    private static readonly (string Declared, string[] Written)[] MethodSpellings =
    [
        ("fry", ["fry", "fried", "fries", "stir", "pan", "sear", "seared", "saute", "sauteed"]),
        ("bake", ["bake", "baked", "baking", "oven", "traybake"]),
        ("roast", ["roast", "roasted", "roasting"]),
        ("grill", ["grill", "grilled", "griddle", "griddled", "barbecue", "bbq"]),
        ("boil", ["boil", "boiled", "simmer", "simmered", "poach", "poached"]),
        ("steam", ["steam", "steamed"]),
        ("stew", ["stew", "stewed", "braise", "braised", "casserole"]),
        ("smoke", ["smoke", "smoked"]),
        ("raw", ["raw", "nocook", "chilled"]),
        ("assemble", ["assemble", "assembled", "layer", "layered"]),
    ];

    /// <summary>
    /// Every stemmed spelling of one declared method, or nothing when the method is unknown here. Returning
    /// nothing is the safe answer: an unrecognised method excuses no word, so two titles that disagree on it
    /// stay two dinners.
    /// </summary>
    public static IReadOnlyCollection<string> SpellingsOf(string? declaredMethod)
    {
        if (string.IsNullOrWhiteSpace(declaredMethod))
        {
            return [];
        }

        var match = MethodSpellings.FirstOrDefault(entry =>
            entry.Declared.Equals(declaredMethod.Trim(), StringComparison.OrdinalIgnoreCase));

        return match.Written is null
            ? []
            : match.Written.Select(Stem).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
