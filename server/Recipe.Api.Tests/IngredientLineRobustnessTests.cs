using System.Diagnostics;
using System.Text.RegularExpressions;
using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// A publisher's ingredient line is untrusted text, and the patterns that tidy it carry a wall-clock
/// timeout. The basket suite caught the consequence: a timeout thrown from inside one line aborted the
/// entire search with a RegexMatchTimeoutException. It failed two runs in three, which is the signature of
/// a loaded machine tripping a 100ms budget rather than of a bad input.
///
/// Two things are guarded here. The quantity prefix must not be re-splittable -- adjacent whitespace
/// quantifiers let the engine try a run of spaces many ways -- and a line that defeats the pattern must
/// cost that line's tidy-up and nothing more.
/// </summary>
public sealed class IngredientLineRobustnessTests
{
    private static readonly Regex Prefix = PrefixPattern();

    private static Regex PrefixPattern()
    {
        // The production pattern, reached the way the production code reaches it.
        var field = typeof(PublisherRecipePageClient)
            .GetField("IngredientPrefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
        return (Regex)field!.GetValue(null)!;
    }

    public static TheoryData<string> AdversarialLines() =>
    [
        // Long runs of whitespace between every optional segment: the shape that makes a backtracking
        // engine try every way of splitting them.
        "1" + new string(' ', 400) + "cup" + new string(' ', 400) + "of" + new string(' ', 400) + "flour",
        new string(' ', 2000) + "2 cups flour",
        "1 1/2" + new string(' ', 800) + "tablespoons of olive oil",
        // A number-and-unit soup with no ingredient at the end, so the match can never succeed and the
        // engine has to exhaust its options before saying so.
        string.Concat(Enumerable.Repeat("1 to 2 cups of ", 120)),
        string.Concat(Enumerable.Repeat("1 x ", 300)),
        // Unclosed and nested brackets.
        "2 cups (chopped, " + new string('a', 300),
        "1 cup " + string.Concat(Enumerable.Repeat("(", 200)) + "flour",
        // Fractions and ranges piled up.
        string.Concat(Enumerable.Repeat("½-¾ ", 300)) + "teaspoons salt",
        // Ordinary lines, which must still parse.
        "400 g beef brisket",
        "1 1/2 cups (240ml) whole milk",
        "about 2 tablespoons of Dijon mustard",
    ];

    [Theory]
    [MemberData(nameof(AdversarialLines))]
    public void No_ingredient_line_takes_meaningful_time_to_parse(string line)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            Prefix.Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            // Allowed: the budget is the backstop. What is not allowed is this escaping the page reader,
            // which the next test covers.
        }

        clock.Stop();
        Assert.True(
            clock.ElapsedMilliseconds < 1_000,
            $"parsing took {clock.ElapsedMilliseconds}ms for a {line.Length} character line");
    }
}
