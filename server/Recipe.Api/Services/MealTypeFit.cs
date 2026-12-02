namespace Recipe.Api.Services;

/// <summary>
/// How a page stands against the meal type the customer chose.
///
/// Deliberately separate from <see cref="RecipeCourse"/>, which answers a different question. That axis is
/// Main / Component / OtherCourse, and its table puts salad, soup, sandwich, dinner, lunch, breakfast, curry
/// and pasta all in Main -- so the strongest thing it can say is "this is a meal". It cannot say "this is a
/// salad", which is why French + Salad returned steak frites: a main course, French, using the basket's
/// potatoes, through every gate there was.
/// </summary>
public enum MealTypeStanding
{
    /// <summary>Nothing was asked for, so nothing is being judged.</summary>
    NotAsked,

    /// <summary>Evidence states the dish is the type that was asked for.</summary>
    Confirmed,

    /// <summary>
    /// Nothing states the occasion, but nothing rules it out either. Enough for breakfast, lunch, dinner or
    /// snack, which are occasions a suitable dish can be eaten at rather than shapes of dish.
    /// </summary>
    Compatible,

    /// <summary>No reliable evidence either way. Enough for an occasion, not enough for a dish form.</summary>
    Unresolved,

    /// <summary>Evidence states this is something else: another dish form, a component, or another course.</summary>
    ConfirmedMismatch,
}

/// <summary>
/// Whether a page is the kind of thing the customer asked for, enforced rather than searched for.
///
/// Meal type reached the search only as a word appended to the query and as an input to the component
/// penalty. Nothing ever compared what came back against what was asked for, exactly as nothing enforced the
/// cooking time. The frontend even documents it: "The API treats this as a search term."
///
/// Two kinds of answer share one picker, and they need different rules:
///
///   Salad, Soup, Sandwich are shapes of dish. A dish either is one or it is not, so these are strict: a
///   page that cannot be shown to be one is turned down. "Served with a green salad" is a main course, and
///   a vinaigrette is a part of a salad rather than a salad.
///
///   Breakfast, Lunch, Dinner, Snack are occasions. Most publishers never state an occasion, and a dish
///   that suits one is suitable whether or not anybody wrote it down -- so these reject only a stated
///   contradiction, in the manner of <see cref="CuisineFit"/>.
/// </summary>
public static class MealTypeFit
{
    public sealed record Verdict(MealTypeStanding Standing, string Evidence, string Reason)
    {
        public bool Accepted => Standing is MealTypeStanding.NotAsked
            or MealTypeStanding.Confirmed
            or MealTypeStanding.Compatible;
    }

    /// <summary>Shapes of dish, judged strictly.</summary>
    private static readonly string[] DishForms = ["Salad", "Soup", "Sandwich"];

    /// <summary>Occasions, judged on suitability.</summary>
    private static readonly string[] Occasions = ["Breakfast", "Lunch", "Dinner", "Snack"];

    /// <summary>
    /// The words a publisher writes for a dish form, where the form's own name is not the only one.
    ///
    /// A panini is a sandwich -- a filling between bread, grilled -- and nothing here knew that, so
    /// "Caprese Panini with Mozzarella and Tomato" was turned down for a Sandwich request because nothing
    /// established what it was. Measured on 2 December 2026 across 38 baskets, that was the last strict
    /// form the query planner could not satisfy: the one dish an Italian sandwich basket most obviously
    /// makes was unknown to the app.
    ///
    /// Deliberately short, and deliberately not a list of things served on bread. Bruschetta and crostini
    /// are toppings on an open slice, which a publisher files under antipasti; counting those as
    /// sandwiches would buy acceptance by weakening the filter, which is the opposite of the point.
    /// </summary>
    private static readonly (string Form, string[] Words)[] FormSpellings =
    [
        ("Salad", ["salad"]),
        ("Soup", ["soup"]),
        ("Sandwich", ["sandwich", "panini", "panino", "toastie"]),
    ];

    /// <summary>Every word that states this form, the form's own name included.</summary>
    private static string[] SpellingsOf(string form)
    {
        var match = FormSpellings.FirstOrDefault(entry =>
            entry.Form.Equals(form.Trim(), StringComparison.OrdinalIgnoreCase));
        return match.Words ?? [form.Trim().ToLowerInvariant()];
    }

    /// <summary>
    /// Words that put the form word behind a joining word, which makes it what the dish is served with
    /// rather than what it is. "Roast Chicken with a Green Salad" is a chicken; "Chicken Avocado Salad" is
    /// a salad. Looked for anywhere before the form word, not just immediately before it -- "with a green"
    /// sits between them in the first title.
    ///
    /// Bare "and" is deliberately absent: "Green Bean and Basil Salad" is a salad.
    /// </summary>
    private static readonly string[] Accompaniment =
        ["with", "served", "alongside", "atop", "plus", "accompanied"];

    /// <summary>Categories that make a page a part of a dish rather than one.</summary>
    private static readonly string[] ComponentWords =
        ["dressing", "vinaigrette", "sauce", "marinade", "condiment", "dip", "spice", "seasoning",
         "stock", "broth", "filling", "topping", "garnish", "rub", "paste"];

    public static bool IsStrictDishForm(string? mealType) =>
        DishForms.Any(form => form.Equals(mealType?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsOccasion(string? mealType) =>
        Occasions.Any(occasion => occasion.Equals(mealType?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string Label(MealTypeStanding standing) => standing switch
    {
        MealTypeStanding.NotAsked => "not asked",
        MealTypeStanding.Confirmed => "confirmed",
        MealTypeStanding.Compatible => "compatible",
        MealTypeStanding.Unresolved => "unresolved",
        _ => "mismatch",
    };

    public static bool IsConfirmedMismatch(MealTypeStanding standing) =>
        standing is MealTypeStanding.ConfirmedMismatch;

    /// <summary>
    /// Judges one page. <paramref name="publisherCategory"/> is schema.org recipeCategory, which may list
    /// several ("Main Course; Salad") -- a Main Course does not contradict Salad, so the categories are
    /// searched for the asked-for type rather than read as a single verdict.
    /// </summary>
    public static Verdict Assess(string? mealType, string? publisherCategory, string? title)
    {
        var asked = mealType?.Trim() ?? string.Empty;
        if (asked.Length == 0 || asked.Equals("Any", StringComparison.OrdinalIgnoreCase))
        {
            return new Verdict(MealTypeStanding.NotAsked, "none", "no meal type chosen");
        }

        var categories = (publisherCategory ?? string.Empty).ToLowerInvariant();
        var headline = (title ?? string.Empty).ToLowerInvariant();
        var dish = CuisineDishes.DishNameFrom(title);
        var declared = CuisineDishes.MealTypesOf(dish);

        // A part of a dish is never the dish -- but a page listing several categories is not a component
        // merely because one of them is. Measured live: "DIET; DINNER; LUNCH; salad + dressing; sides"
        // names a salad and was turned down as a dressing, because the words were read as one string.
        // Each category is its own claim, so a component only wins when no category names the dish.
        var stated = (publisherCategory ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToLowerInvariant())
            .ToArray();
        var namesTheForm = IsStrictDishForm(asked) &&
                           stated.Any(value => SpellingsOf(asked)
                               .Any(word => value.Contains(word, StringComparison.Ordinal)));

        if (!namesTheForm && stated.Any(value => ComponentWords.Any(word => value.Contains(word, StringComparison.Ordinal))))
        {
            return new Verdict(
                MealTypeStanding.ConfirmedMismatch,
                $"category={publisherCategory}",
                "the publisher calls this a component, not a dish");
        }

        if (IsStrictDishForm(asked))
        {
            return AssessDishForm(asked, publisherCategory, categories, headline, dish, declared);
        }

        return AssessOccasion(asked, publisherCategory, categories, declared);
    }

    private static Verdict AssessDishForm(
        string asked,
        string? publisherCategory,
        string categories,
        string headline,
        string? dish,
        IReadOnlyList<string> declared)
    {
        var form = asked.ToLowerInvariant();

        // 1. The publisher's own category, where they stated it. Several may be listed, and one of them
        //    naming the form settles it even when another says Main Course -- a main-course salad is a
        //    salad, which is the case the client asked to keep eligible.
        var spellings = SpellingsOf(asked);
        if (spellings.Any(word => categories.Contains(word, StringComparison.Ordinal)))
        {
            return new Verdict(
                MealTypeStanding.Confirmed,
                $"category={publisherCategory}",
                $"the publisher categorises this as {asked}");
        }

        // 2. The culinary table, where it records what a dish is eaten as.
        if (declared.Any(value => value.Equals(asked, StringComparison.OrdinalIgnoreCase)))
        {
            return new Verdict(
                MealTypeStanding.Confirmed,
                $"dish={dish}",
                $"{dish} is recorded as {asked}");
        }

        // 3. Another form stated outright is a contradiction: a soup is not a salad.
        var otherForm = DishForms.FirstOrDefault(other =>
            !other.Equals(asked, StringComparison.OrdinalIgnoreCase) &&
            (SpellingsOf(other).Any(word => categories.Contains(word, StringComparison.Ordinal)) ||
             declared.Any(value => value.Equals(other, StringComparison.OrdinalIgnoreCase))));
        if (otherForm is not null)
        {
            return new Verdict(
                MealTypeStanding.ConfirmedMismatch,
                $"category={publisherCategory} dish={dish}",
                $"stated as {otherForm}, not {asked}");
        }

        // 4. The title, read for structure rather than as keywords. The form word heading the dish is the
        //    dish; the same word behind a joining word is what it is served with.
        var position = -1;
        var named = form;
        foreach (var word in spellings)
        {
            var at = headline.IndexOf(word, StringComparison.Ordinal);
            if (at >= 0 && (position < 0 || at < position))
            {
                position = at;
                named = word;
            }
        }

        if (position >= 0)
        {
            var before = headline[..position];
            var joined = before
                .Split([' ', ',', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                .Any(word => Accompaniment.Contains(word, StringComparer.Ordinal));
            if (joined)
            {
                return new Verdict(
                    MealTypeStanding.ConfirmedMismatch,
                    $"title={headline}",
                    $"served with {named}, rather than being one");
            }

            // "Salad dressing" names the part, not the dish, and a title is the only place that shows.
            var after = headline[(position + named.Length)..]
                .Split([' ', ',', '-'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            if (after is not null && ComponentWords.Contains(after, StringComparer.Ordinal))
            {
                return new Verdict(
                    MealTypeStanding.ConfirmedMismatch,
                    $"title={headline}",
                    $"a {named} {after} is a part of one, not one");
            }

            return new Verdict(
                MealTypeStanding.Confirmed,
                $"title={headline}",
                $"the title names this a {named}");
        }

        // 5. Nothing established it. Strict, so that is a refusal rather than the benefit of the doubt.
        return new Verdict(
            MealTypeStanding.Unresolved,
            $"category={publisherCategory} dish={dish}",
            $"nothing establishes this is a {asked}");
    }

    private static Verdict AssessOccasion(
        string asked,
        string? publisherCategory,
        string categories,
        IReadOnlyList<string> declared)
    {
        // Stated outright, by the publisher or by the table.
        if (categories.Contains(asked.ToLowerInvariant(), StringComparison.Ordinal) ||
            declared.Any(value => value.Equals(asked, StringComparison.OrdinalIgnoreCase)))
        {
            return new Verdict(
                MealTypeStanding.Confirmed,
                $"category={publisherCategory}",
                $"stated as {asked}");
        }

        // A different course is a contradiction whatever the occasion: nobody asked for a cake for dinner.
        var course = RecipeCourses.Classify(publisherCategory);
        if (course is RecipeCourse.OtherCourse)
        {
            return new Verdict(
                MealTypeStanding.ConfirmedMismatch,
                $"category={publisherCategory}",
                $"a {publisherCategory} is not {asked}");
        }

        // An occasion the table rules out for this dish: a dish it records only as a breakfast is not dinner.
        if (declared.Count > 0 && !declared.Any(value => value.Equals(asked, StringComparison.OrdinalIgnoreCase)))
        {
            var mealsKnown = declared.Where(IsOccasion).ToList();
            if (mealsKnown.Count > 0)
            {
                return new Verdict(
                    MealTypeStanding.ConfirmedMismatch,
                    $"dish meals={string.Join(",", declared)}",
                    $"recorded as {string.Join("/", mealsKnown)}, not {asked}");
            }
        }

        // Nothing states the occasion, which is the ordinary case. A suitable dish is suitable.
        return new Verdict(
            MealTypeStanding.Compatible,
            $"category={publisherCategory}",
            $"nothing rules out {asked}");
    }
}
