using Recipe.Api.Services;

namespace Recipe.Api.Tests;

/// <summary>
/// Reading an ingredient out of a publisher's own line.
///
/// This is not cosmetic. The name extracted here is what decides whether the customer has the ingredient,
/// so a line read wrongly moves the availability percentage on the card, and a line read so badly that it
/// leaves no food at all can cost the recipe its place: ranking drops a recipe whose main ingredient it
/// cannot find in the ingredient list.
///
/// Every case below is a real line from a real publisher, measured against live search output on 25 and
/// 26 November 2026.
/// </summary>
public sealed class IngredientExtractionTests
{
    [Theory]
    // Dual units. BBC Good Food states metric and imperial in one line, and stripping the first quantity
    // used to leave the second as the ingredient's name: "/5½oz small mushrooms".
    [InlineData("150g/5½oz small mushrooms", "small mushrooms", "mushroom")]
    // "whole milk" stays whole: the concept table has no milk entry, so the normalized form is the words
    // themselves and the descriptor is part of them.
    [InlineData("1 cup (240ml) whole milk", "whole milk", "whole milk")]
    [InlineData("500g/1lb 2oz beef mince", "beef mince", "beef")]
    // Preparation descriptors before the food. Cutting at the first comma used to give "bone-in", and
    // "boneless" -- which is a noise word, so it normalized to nothing and the chicken disappeared.
    [InlineData("4 bone-in, skin-on chicken thighs", "skin-on chicken thighs", "chicken")]
    [InlineData("4 boneless, skinless chicken breasts", "skinless chicken breasts", "chicken")]
    [InlineData("2 large, ripe avocados", "ripe avocados", "avocado")]
    // Descriptors after the food, which were always handled and must stay handled.
    [InlineData("2 chicken breasts, finely sliced", "chicken breasts", "chicken")]
    [InlineData("1 onion, peeled and diced", "onion", "onion")]
    // Ordinary lines, unchanged.
    [InlineData("500 g beef brisket", "beef brisket", "beef")]
    [InlineData("3 cloves garlic", "garlic", "garlic")]
    public void A_publisher_line_yields_the_food_it_is_about(
        string line,
        string expectedName,
        string expectedConcept)
    {
        var ingredient = Assert.Single(Extraction.Names(line));

        Assert.Equal(expectedName, ingredient.Name);
        Assert.Equal(expectedConcept, new IngredientNormalizer().Normalize(ingredient.Name));
        // The publisher's own words are kept whatever the extraction makes of them, because they are the
        // fallback everything downstream uses when a name carries nothing.
        Assert.Equal(line, ingredient.OriginalText);
    }

    [Theory]
    // A spice whose preparation is part of what it is. Stripping "ground" would turn the seed into the
    // fresh herb, which is a different ingredient and a different shopping trip -- so descriptors are
    // never stripped from a part of the line that already names a food.
    [InlineData("1 tsp ground coriander", "coriander seed")]
    [InlineData("2 tbsp fresh coriander", "coriander")]
    [InlineData("400 g ground beef", "beef")]
    [InlineData("1 whole chicken", "chicken")]
    public void A_descriptor_that_changes_what_the_ingredient_is_stays(string line, string expectedConcept)
    {
        var ingredient = Assert.Single(Extraction.Names(line));

        Assert.Equal(expectedConcept, new IngredientNormalizer().Normalize(ingredient.Name));
    }

    [Theory]
    // Mixed numbers. American publishers write "1 1/2 cups" constantly, and matching the whole number
    // alone left "1/2 cups cucumber (chopped" as the name. Measured on 26 November 2026 over three runs
    // of the seventeen baskets, this one pattern was every unreadable ingredient name in the run: 49 of
    // 1,902 missing-ingredient lines across twelve distinct names, all of this shape.
    [InlineData("1 1/2 cups cucumber (chopped)", "cucumber")]
    [InlineData("1 1/2 teaspoons fresh ginger (grated)", "fresh ginger")]
    [InlineData("2 1/2 oz shiitake mushroom (sliced)", "shiitake mushroom")]
    [InlineData("1½ tbsp oyster sauce", "oyster sauce")]
    [InlineData("1 1/4 lb beef brisket", "beef brisket")]
    // And a publisher's aside about preparation is not part of what the ingredient is -- including when
    // the line was truncated before the bracket closed, which is where the dangling one came from.
    [InlineData("2 cups tomatoes (chopped", "tomatoes")]
    [InlineData("500 g beef (grass fed) mince", "beef mince")]
    public void An_amount_written_as_a_mixed_number_is_still_an_amount(string line, string expectedName)
    {
        var ingredient = Assert.Single(Extraction.Names(line));

        Assert.Equal(expectedName, ingredient.Name);
    }

    [Fact]
    public void A_line_that_names_no_food_keeps_the_publishers_words_rather_than_a_descriptor()
    {
        // There is nothing to find here, and the honest answer is the line. Returning "chopped" would be
        // worse than useless: it normalizes to the empty string, so the ingredient would vanish from the
        // arithmetic entirely rather than merely being unmatched.
        var ingredient = Assert.Single(Extraction.Names("2 large, finely chopped"));

        Assert.Contains("chopped", ingredient.Name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_extracted_name_never_starts_with_a_quantity_or_a_separator()
    {
        // The shape of the bug, as a rule: whatever the line, the name must not begin with punctuation or
        // a digit. "/5½oz small mushrooms" and "(240ml) milk" both failed this.
        string[] lines =
        [
            "150g/5½oz small mushrooms",
            "1 cup (240ml) whole milk",
            "2 x 400g tins chopped tomatoes",
            "1-2 tbsp olive oil",
            "about 1 kg potatoes, peeled",
            "¼ tsp smoked paprika",
            "500g/1lb 2oz beef mince",
        ];

        foreach (var ingredient in Extraction.Names(lines))
        {
            Assert.False(
                char.IsDigit(ingredient.Name[0]) || char.IsPunctuation(ingredient.Name[0]),
                $"'{ingredient.Name}' from '{ingredient.OriginalText}'");
        }
    }

}
