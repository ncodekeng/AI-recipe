namespace Recipe.Api.Services;

/// <summary>
/// The part of a customer's own words that is a constraint rather than a wish.
///
/// Custom instructions reached the search only as text appended to the query, so "Fajitas, not tacos"
/// returned tacos: the words went to Google, and Google is not bound by them. Most of what people write
/// here is a preference -- "something warming", "not too spicy" -- and cannot be enforced by any rule.
/// A few phrases are unambiguous, and those are worth honouring exactly.
///
/// The test for unambiguous is deliberately mechanical and needs no model: the excluded words have to name
/// a dish this codebase already recognises. "not tacos" resolves to the taco family and is enforced; "not
/// too spicy" resolves to nothing and is left as a search hint, which is all it ever was. That keeps the
/// promise honest -- arbitrary natural language is not enforceable, and nothing here pretends otherwise.
/// </summary>
public static class CustomInstructionRules
{
    /// <summary>
    /// Words that introduce something the customer does not want. "instead of" and "rather than" are the
    /// two that read as a replacement: "fajitas instead of tacos" rules out tacos.
    /// </summary>
    private static readonly string[] ExclusionMarkers =
        ["not", "no", "without", "avoid", "exclude", "instead of", "rather than", "never"];

    /// <summary>
    /// The dish families the instructions rule out. Empty whenever the words name nothing recognisable,
    /// which is the ordinary case.
    /// </summary>
    public static IReadOnlyList<string> ExcludedDishFamilies(string? customInstructions)
    {
        var text = (customInstructions ?? string.Empty).ToLowerInvariant();
        if (text.Trim().Length == 0)
        {
            return [];
        }

        var excluded = new List<string>();
        foreach (var marker in ExclusionMarkers)
        {
            var from = 0;
            while (true)
            {
                var at = text.IndexOf(marker, from, StringComparison.Ordinal);
                if (at < 0)
                {
                    break;
                }

                from = at + marker.Length;

                // The marker has to be a word, not the inside of one: "nothing" is not "no".
                var before = at == 0 ? ' ' : text[at - 1];
                var afterMarker = from < text.Length ? text[from] : ' ';
                if (char.IsLetter(before) || char.IsLetter(afterMarker))
                {
                    continue;
                }

                var family = FamilyOf(text[from..]);
                if (family is not null && !excluded.Contains(family, StringComparer.OrdinalIgnoreCase))
                {
                    excluded.Add(family);
                }
            }
        }

        return excluded;
    }

    /// <summary>Whether a recipe is one the customer ruled out in their own words.</summary>
    public static bool IsExcluded(string? title, IReadOnlyList<string> excludedFamilies)
    {
        if (excludedFamilies.Count == 0)
        {
            return false;
        }

        // Both labels, because they are differently specific. The culinary table names a dish it knows --
        // a katsu curry -- while the form word names the kind of dinner it is. Somebody writing "avoid
        // curry" means the kind, so a title has to be read both ways or the specific dish slips through.
        foreach (var label in new[] { DishFamily.Of(title), RecipeDishConcept.FormWord(title) })
        {
            if (label is not null && excludedFamilies.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The dish named at the start of this fragment, if any. Only the first few words are read: the
    /// customer is naming one thing, and reading on would let a dish mentioned later in the sentence be
    /// mistaken for the thing they ruled out.
    /// </summary>
    private static string? FamilyOf(string fragment)
    {
        var words = fragment
            .Split([' ', ',', '.', ';', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Take(3)
            .ToArray();

        for (var length = words.Length; length > 0; length--)
        {
            var phrase = string.Join(' ', words.Take(length));
            var family = DishFamily.Of(phrase) ?? RecipeDishConcept.FormWord(phrase);
            if (family is not null)
            {
                return family;
            }
        }

        return null;
    }
}
