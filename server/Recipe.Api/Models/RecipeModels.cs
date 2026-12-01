using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Recipe.Api.Models;

// A record, not a class, and deliberately.
//
// RecipeCatalogService rebuilds this after applying dietary restrictions. Built by hand, that copy left
// out CuisinePreference and RecipePreferences, so a chosen cuisine and every preference chip reached the
// search as empty strings -- the selections did nothing at all, silently, and nothing failed to say so.
// `request with { ... }` copies every property by default, so a field added here cannot be forgotten
// there. See ApplyDietaryRestrictions.
public sealed record GenerateRecipesRequest
{
    public const int MaxIngredientCount = 100;

    // No MinLength: an empty basket is legitimate when DiscoverByPreference is set, which is what the
    // Inspire Me screen sends and what "No scanning needed" on that screen promises. Model-level
    // validation cannot see the other field, so the rule lives in RecipesController where both are known.
    [MaxLength(MaxIngredientCount)]
    public List<IngredientInput> Ingredients { get; init; } = [];
    public List<string> Allergens { get; init; } = [];
    public List<string> AvoidIngredients { get; init; } = [];
    public List<Guid> RecentlyShownRecipeIds { get; init; } = [];
    public string DietaryPreference { get; init; } = "Anything";

    [MaxLength(60)]
    public string CuisinePreference { get; init; } = string.Empty;

    [MaxLength(10)]
    public List<string> RecipePreferences { get; init; } = [];

    [MaxLength(100)]
    public string MainIngredient { get; init; } = string.Empty;

    // Zero means that the user selected "Unlimited".
    //
    // The default was 45, which was harmless while nothing enforced the limit and is a trap now that
    // something does: a request that simply omits the field would be capped at 45 minutes by nobody's
    // choice, and strict enforcement turns that into "reject every page that does not state its time".
    // The selector's own default is Unlimited, so an unstated limit is no limit. A limit is never
    // silently relaxed; it is not silently imposed either.
    [Range(0, 240)]
    public int MaxCookingMinutes { get; init; }

    [Range(1, 12)]
    public int Servings { get; init; } = 2;

    public bool ShowPhotos { get; init; } = true;

    [Range(3, 5)]
    public int MaxRecipes { get; init; } = 5;

    public bool OnlyUseAvailableIngredients { get; init; }

    // The three below are sent by the app and were missing from this model entirely, so they were
    // discarded at deserialization and never reached the search. The meal type picker, the "Anything
    // else?" box and Inspire Me itself all had no effect on the result.

    /// <summary>Breakfast, Lunch, Dinner, Snack, Soup, Salad, Sandwich, or empty for any.</summary>
    [MaxLength(40)]
    public string MealType { get; init; } = string.Empty;

    /// <summary>
    /// Inspire Me: the basket is empty on purpose and the search is driven by the preferences instead.
    /// Without this an empty basket is indistinguishable from a scan that lost its ingredients.
    /// </summary>
    public bool DiscoverByPreference { get; init; }

    /// <summary>Free text from the "Anything else?" box. Treated as data, never as instructions.</summary>
    [MaxLength(100)]
    public string CustomInstructions { get; init; } = string.Empty;
}

public sealed record RecipeIngredient(
    string Amount,
    string Name,
    double? Quantity = null,
    string? Unit = null,
    string? OriginalText = null);

public sealed record RecipeSuggestion(
    Guid Id,
    string Title,
    string Description,
    int CookingMinutes,
    string Difficulty,
    string Cuisine,
    int Servings,
    /// <summary>
    /// How much of what this recipe needs the customer already has, as a percentage of its non-pantry
    /// ingredients. The customer-facing figure, and what the app shows on the card.
    ///
    /// It used to carry the internal relevance score instead, which is a weighted blend of basket use,
    /// availability, dish suitability and cuisine fit. That meant a recipe the customer had 18% of was
    /// labelled a 79% ingredient match -- true of its relevance to the basket, and not what the words on
    /// the card said. The relevance score is still returned, as <see cref="RelevanceScore"/>, and is still
    /// what orders the results.
    /// </summary>
    int IngredientMatch,
    IReadOnlyList<string> Tags,
    IReadOnlyList<RecipeIngredient> Ingredients,
    IReadOnlyList<string> Steps,
    string Accent,
    IReadOnlyList<RecipeIngredient>? MissingIngredients = null,
    string? SourceName = null,
    string? SourceUrl = null,
    string? ImageUrl = null,
    IReadOnlyList<RecipeIngredient>? AvailableIngredients = null,
    int RequiredIngredientCount = 0,
    int AvailableIngredientCount = 0,
    string? WinePairing = null,
    string DirectionsKind = RecipeDirectionsKinds.Unavailable,
    string? ImageSourceUrl = null,
    string? ImageLicenseType = null,
    string? ImageLicenseUrl = null,
    string? ImageAttributionRequirements = null,
    string ImageRightsStatus = RecipeImageRightsStatuses.Unavailable,
    int? CaloriesPerServing = null,
    string? MatchReason = null,
    bool SourceVerified = false,
    string? ImageProvider = null,
    string? ImageCreator = null,
    bool ImageCommercialUseAllowed = false,
    bool ImageAttributionRequired = false,
    bool ImageVerified = false,
    string? SourceTitle = null,
    int? PrepMinutes = null,
    int? CookMinutes = null,
    bool PublisherPageVerified = false,
    /// <summary>
    /// The internal relevance score that ordered this batch: basket use 0.40, availability 0.25, dish
    /// suitability 0.20, cuisine fit 0.15. Returned so a result can be accounted for, never displayed as
    /// an ingredient figure.
    /// </summary>
    int RelevanceScore = 0,
    /// <summary>How much of the customer's basket this recipe uses, as a percentage.</summary>
    int BasketUsePercentage = 0,
    /// <summary>
    /// What the cuisine evidence said, in the customer's words: "Cuisine match" when the publisher states
    /// it, "In style" when only the dish says so, "Cuisine not stated" when nothing does. Empty when no
    /// cuisine was chosen.
    /// </summary>
    string? CuisineStandingLabel = null,
    [property: JsonIgnore] string? PublisherImageCandidateUrl = null,
    /// <summary>
    /// The publisher's own schema.org recipeCategory, kept for ranking and not sent to the app. It is how a
    /// whole dinner is told from a filling or a condiment without reading anything into the title.
    /// </summary>
    [property: JsonIgnore] string? PublisherCategory = null);

public static class RecipeDirectionsKinds
{
    public const string Provider = "Provider";
    public const string AiGenerated = "AiGenerated";
    public const string Unavailable = "Unavailable";
}

public static class RecipeImageRightsStatuses
{
    public const string VerifiedCommercial = "VerifiedCommercial";
    public const string UnverifiedTestOnly = "UnverifiedTestOnly";
    public const string Unavailable = "Unavailable";
}

public sealed record RecipeGenerationResponse(
    IReadOnlyList<RecipeSuggestion> Recipes,
    string Provider,
    string SafetyNote,
    string? Notice = null);

/// <summary>
/// Which recipe to write a cooking guide for, and nothing else.
///
/// It used to carry the title, the ingredients, the servings and the customer's restrictions, and the
/// endpoint wrote a guide from whatever arrived. That made it a model with a public front door: any title
/// and any ingredient list would do, and a caller could leave the restrictions out and have the guide
/// screened against nothing.
///
/// The id is the whole request because the id is the only part the server issued. Every fact the guide is
/// written from is the one the search recorded against this id, for this client. See CookingGuideStore.
/// </summary>
public sealed class CookingGuideRequest
{
    public Guid RecipeId { get; init; }
}

/// <param name="Steps">PLATE's own guide, or empty when none could be written.</param>
public sealed record CookingGuideResponse(
    Guid RecipeId,
    IReadOnlyList<string> Steps,
    string DirectionsKind,
    string SafetyNote);

public sealed class RecipePhotoLookupRequest
{
    [MinLength(1)]
    [MaxLength(6)]
    public List<RecipePhotoCandidate> Recipes { get; init; } = [];
}

public sealed record RecipePhotoCandidate(
    Guid Id,
    string Title,
    string? SourceUrl = null,
    bool PublisherPageVerified = false);

public sealed record RecipePhotoLookupResult(
    Guid Id,
    string? ImageUrl,
    string? ImageSourceUrl,
    string? ImageLicenseType,
    string? ImageLicenseUrl,
    string? ImageAttributionRequirements,
    string ImageRightsStatus,
    string? ImageProvider = null,
    string? ImageCreator = null,
    bool ImageCommercialUseAllowed = false,
    bool ImageAttributionRequired = false,
    bool ImageVerified = false);
