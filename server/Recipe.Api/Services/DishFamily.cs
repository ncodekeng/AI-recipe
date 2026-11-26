namespace Recipe.Api.Services;

/// <summary>
/// The family of dinners a recipe belongs to, so that a batch of four can be four different dinners rather
/// than four write-ups of two.
///
/// This exists because deduplication is pairwise and conservative, and that is not the same question as
/// diversity. Deduplication asks "are these two the same recipe?", and it answers no as soon as the titles
/// disagree on how the dish was cooked -- which is right, because a barbecue brisket and a slow-roast
/// brisket are two different dinners nobody would call one recipe. Diversity asks a different question:
/// "is this batch four different things to cook tonight?" Measured on 26 November 2026, the client's own
/// basket came back as
///
///   Ground Beef Quesadillas 86, Spiced BBQ Beef Quesadillas Rapidas 83,
///   Sheet Pan Steak Fajitas 81, Beef Fajitas 79
///
/// which deduplication passed -- one title says BBQ and the other does not, one says sheet pan and the
/// other does not -- and which is two dinners, not four. The client was right that a cooking method alone
/// should not buy a slot in the batch.
///
/// So the family is what a diner would name: quesadillas, fajitas, curry, soup. One per batch, and the
/// constraint relaxes rather than returning fewer recipes, because three dinners is a worse answer to the
/// customer than two quesadillas.
///
/// Two sources, in order:
///
///   - the culinary table's own dish name, where it recognises the title. The table's names are already
///     bare families -- "tacos", "fajitas", "quesadillas" -- which is exactly the grouping wanted.
///   - the form word in the title otherwise: a soup, a curry, a stew, a pizza. This catches dishes the
///     table does not hold, where the title still says plainly what kind of dinner it is.
///
/// A title that gives neither has no family and is never constrained. That is deliberate: "Grandma's
/// Weeknight Skillet" tells us nothing, and guessing would cost real variety to remove imagined
/// duplication.
/// </summary>
public static class DishFamily
{
    /// <summary>
    /// The family this title belongs to, or null when the title does not say. Comparable with ordinal
    /// case-insensitive equality.
    /// </summary>
    public static string? Of(string? title)
    {
        // The dish the table recognises, reduced to the kind of dinner it is where the table says what
        // kind that is. Köttbullar and Spanish albondigas are both meatballs, and a Lancashire hotpot is
        // a stew, so a batch holding two of them is not holding two dinners. See CuisineDishes.Dish.Form.
        var dish = CuisineDishes.FamilyOf(CuisineDishes.DishNameFrom(title));
        if (!string.IsNullOrWhiteSpace(dish))
        {
            return dish;
        }

        // The table does not know this dish, but the title may still name the kind of dinner it is.
        return RecipeDishConcept.FormWord(title);
    }

    /// <summary>
    /// Is this recipe's family already represented among the titles in hand?
    ///
    /// False whenever the title has no family, so an unrecognised dish is never excluded by this rule.
    /// </summary>
    public static bool AlreadyRepresented(string? title, IEnumerable<string?> titlesInHand)
    {
        var family = Of(title);
        if (family is null)
        {
            return false;
        }

        return titlesInHand.Any(existing =>
            family.Equals(Of(existing), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Would putting <paramref name="title"/> in place of the result at <paramref name="replacing"/> leave
    /// the batch holding at least as many different dinners as it holds now?
    ///
    /// This is the test a quality-floor replacement has to pass, and counting is the only way to get it
    /// right. The obvious rule -- "refuse a candidate whose family is already in the batch" -- refuses
    /// swapping a weak gratin for a strong one, which changes nothing about the batch's variety and is
    /// exactly the improvement the floor exists to make. The equally obvious opposite -- "exempt the
    /// result being displaced" -- lets a second gratin in whenever the weakest result happens to be
    /// something else, which is how a French basket still came back with two gratins on 26 November 2026
    /// after the diversity rule was in place.
    ///
    /// So the question is asked of the batch rather than of the candidate: count the dinners before, count
    /// them after, and refuse only a swap that loses one.
    /// </summary>
    public static bool KeepsBatchAsDiverse(IEnumerable<string?> titlesInHand, int replacing, string? title)
    {
        var before = titlesInHand.ToArray();
        if (replacing < 0 || replacing >= before.Length)
        {
            return false;
        }

        var after = before.ToArray();
        after[replacing] = title;
        return DistinctFamilies(after) >= DistinctFamilies(before);
    }

    /// <summary>
    /// How many distinct dinners a batch of titles actually contains: one per family, plus one for each
    /// title whose family is unknown, since nothing says those are the same as anything else.
    ///
    /// This is the diversity figure to report. Counting titles reports four for two quesadillas and two
    /// fajitas, which is the number the client objected to.
    /// </summary>
    public static int DistinctFamilies(IEnumerable<string?> titles)
    {
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknown = 0;
        foreach (var title in titles)
        {
            var family = Of(title);
            if (family is null)
            {
                unknown++;
            }
            else
            {
                families.Add(family);
            }
        }

        return families.Count + unknown;
    }
}
