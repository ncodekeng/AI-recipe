namespace Recipe.Api.Services;

/// <summary>How well a recipe belongs to the kitchen the customer asked for.</summary>
public enum CuisineStanding
{
    /// <summary>Nothing was asked for, so nothing is being judged.</summary>
    NotAsked,

    /// <summary>
    /// The publisher's own recipeCuisine names the kitchen that was asked for, and nothing contradicts it.
    /// This is the only standing backed by the publisher stating the cuisine themselves.
    /// </summary>
    CuisineMatch,

    /// <summary>
    /// The dish itself belongs to that kitchen -- a quesadilla is Mexican -- but the publisher states no
    /// cuisine, so nobody has confirmed it. In the style of that kitchen, on the evidence of the dish name.
    /// </summary>
    InStyle,

    /// <summary>
    /// No evidence in either direction: the publisher states nothing and the dish is not one the table
    /// recognises. Most pages. Deliberately kept apart from <see cref="InStyle"/>, because "we checked and
    /// it is that kitchen's dish" and "we have no idea" are not the same claim.
    /// </summary>
    Unknown,

    /// <summary>Evidence for that kitchen and for another one at the same time: a borrowed dish or a twist.</summary>
    Fusion,

    /// <summary>The publisher names a different kitchen and nothing supports the one asked for.</summary>
    Mismatch,
}

/// <summary>
/// Whether a recipe is the cuisine the customer chose, from the evidence the page actually carries.
///
/// This exists because ranking had no cuisine term at all. Measured on 26 November 2026, a Mexican basket
/// returned a page the publisher called American above one the publisher called Mexican, and the client's
/// own test put an Indian-spiced taco second, because the score was ingredients alone: basket utilisation,
/// recipe completeness and dish suitability, and nothing about the kitchen.
///
/// Three pieces of evidence, all free and all the publisher's own words:
///
///   - recipeCuisine, where the page states one. Canonicalised, because the raw field is full of things
///     that are not cuisines.
///   - the dish the title names, where one kitchen alone cooks it. A page called "Vinegret" is Eastern
///     European whatever the page says.
///   - another kitchen named in the title. "Indian Spiced ... Tacos" is a Mexican dish with an Indian
///     twist, and the customer who picked Mexican asked for neither half of that.
///
/// The standings are deliberately not one confidence number. A page whose publisher states "Mexican" has
/// been confirmed; a page called "Quesadillas" that states nothing is a Mexican dish nobody has confirmed;
/// a page that states nothing and is called "Grandma's Skillet Supper" is simply unknown. The first two
/// were previously reported identically as "Authentic", which claimed more than the evidence supported, and
/// the third was reported as "InStyle", which claimed a style nobody had checked.
///
/// Silence is still not a miss. Unknown sits below both confirmed standings and above a page that names a
/// different kitchen, because counting silence as a mismatch would bury most of the web.
/// </summary>
public static class CuisineFit
{
    /// <summary>
    /// Broader labels and what they cover. A publisher calling a Korean dish "Asian" is being vague rather
    /// than wrong, so it counts as agreement; a publisher calling it "Italian" is not.
    /// </summary>
    private static readonly (string Broad, string[] Covers)[] BroaderLabels =
    [
        ("Asian", ["Thai", "Korean", "Japanese", "Chinese", "Indian"]),
        ("African", ["Ghanaian"]),
        ("European", ["Italian", "French", "British", "Eastern European", "Swedish", "Mediterranean"]),
        ("Latin American", ["Mexican", "Caribbean"]),
    ];

    /// <param name="Standing">What the evidence says.</param>
    /// <param name="Score">0 to 1, for the ranking formula.</param>
    /// <param name="Reason">Why, for the logs and the match reason. Empty when nothing was asked for.</param>
    public sealed record Verdict(CuisineStanding Standing, double Score, string Reason);

    /// <summary>
    /// Is this a recipe the publisher has placed in a different kitchen from the one the customer chose?
    ///
    /// Only this standing is a confirmed mismatch: somebody stated a cuisine and it was not the one asked
    /// for. Unknown is not a mismatch and must never be treated as one -- it is the commonest case on the
    /// web, and excluding it would empty most baskets.
    /// </summary>
    public static bool IsConfirmedMismatch(CuisineStanding standing) =>
        standing == CuisineStanding.Mismatch;

    /// <summary>The customer-facing word for a standing. Short, because it is shown on a card.</summary>
    public static string Label(CuisineStanding standing) => standing switch
    {
        CuisineStanding.CuisineMatch => "Cuisine match",
        CuisineStanding.InStyle => "In style",
        CuisineStanding.Unknown => "Cuisine not stated",
        CuisineStanding.Fusion => "Fusion",
        CuisineStanding.Mismatch => "Different cuisine",
        _ => string.Empty,
    };

    public static Verdict Assess(string? requestedCuisine, string? publisherCuisine, string? title)
    {
        var requested = CuisineDishes.Canonicalise(requestedCuisine);
        if (requested is null)
        {
            // No cuisine chosen, or a picker entry that is not a cuisine. Nothing to judge, and a neutral
            // score so that an unfiltered search is not marked down across the board.
            return new Verdict(CuisineStanding.NotAsked, 1d, string.Empty);
        }

        var stated = CuisineDishes.Canonicalise(publisherCuisine);
        var dishCuisine = CuisineDishes.FromDishName(title);
        var namedInTitle = CuisineDishes.Canonicalise(title);

        var statedAgrees = stated is not null && Agree(requested, stated);
        var statedConflicts = stated is not null && !statedAgrees;
        var dishAgrees = dishCuisine is not null && Agree(requested, dishCuisine);
        var dishConflicts = dishCuisine is not null && !dishAgrees;
        var otherInTitle = namedInTitle is not null && !Agree(requested, namedInTitle);

        // A different kitchen named in the title, on top of something that does belong to the one asked
        // for. That is a twist on the dish rather than the dish, which is a fair result for the basket and
        // not what someone who picked a cuisine was looking for first.
        if (otherInTitle && (statedAgrees || dishAgrees))
        {
            return new Verdict(CuisineStanding.Fusion, 0.45d,
                $"{namedInTitle} twist on a {requested} dish");
        }

        // The publisher names another kitchen and the dish is that kitchen's too, or the title does.
        if (statedConflicts && !dishAgrees)
        {
            return new Verdict(CuisineStanding.Mismatch, 0.15d, $"publisher states {stated}, not {requested}");
        }

        if (dishConflicts && !statedAgrees)
        {
            return new Verdict(CuisineStanding.Mismatch, 0.15d, $"{dishCuisine} dish, not {requested}");
        }

        if (otherInTitle)
        {
            return new Verdict(CuisineStanding.Fusion, 0.45d, $"{namedInTitle} named, not {requested}");
        }

        // The publisher's own field. The strongest evidence a page carries, and the only one that earns the
        // word "match": somebody who wrote the recipe up said which kitchen it belongs to.
        if (statedAgrees)
        {
            var evidence = stated is not null && stated.Equals(requested, StringComparison.OrdinalIgnoreCase)
                ? $"publisher states {requested}"
                : $"publisher states {stated}";
            return new Verdict(CuisineStanding.CuisineMatch, 1d, evidence);
        }

        // The dish is that kitchen's, but no publisher has said so. In its style, on the dish name alone.
        if (dishAgrees)
        {
            return new Verdict(CuisineStanding.InStyle, 0.85d, $"{requested} dish, cuisine not stated");
        }

        // No evidence in either direction, which is most pages.
        return new Verdict(CuisineStanding.Unknown, 0.6d, "cuisine not stated");
    }

    /// <summary>
    /// Do these two cuisine names describe the same kitchen? Either the same name, or one of them a
    /// broader label that covers the other.
    /// </summary>
    private static bool Agree(string requested, string candidate)
    {
        if (requested.Equals(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return BroaderLabels.Any(entry =>
            (entry.Broad.Equals(candidate, StringComparison.OrdinalIgnoreCase) &&
             entry.Covers.Contains(requested, StringComparer.OrdinalIgnoreCase)) ||
            (entry.Broad.Equals(requested, StringComparison.OrdinalIgnoreCase) &&
             entry.Covers.Contains(candidate, StringComparer.OrdinalIgnoreCase)));
    }
}
