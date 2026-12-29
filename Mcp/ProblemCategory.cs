using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace CsiMcp;

/// <summary>What kind of problem a report is about, so its text only needs the specifics.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProblemCategory>))]
public enum ProblemCategory
{
    [JsonStringEnumMemberName("missing_feature")] MissingFeature,
    [JsonStringEnumMemberName("still_fails_after_retry")] StillFailsAfterRetry,
    [JsonStringEnumMemberName("session_blocked")] SessionBlocked,
    [JsonStringEnumMemberName("no_effect")] NoEffect,
    [JsonStringEnumMemberName("unexpected_change")] UnexpectedChange,
    [JsonStringEnumMemberName("how_to_unclear")] HowToUnclear,
    [JsonStringEnumMemberName("other")] Other
}

internal static class ProblemCategories
{
    internal static readonly (ProblemCategory Category, string Code, string Label)[] All =
    [
        (ProblemCategory.MissingFeature, "missing_feature", "A feature is missing"),
        (ProblemCategory.StillFailsAfterRetry, "still_fails_after_retry", "I tried again, but it still fails"),
        (ProblemCategory.SessionBlocked, "session_blocked", "It worked, but I could not continue afterwards"),
        (ProblemCategory.NoEffect, "no_effect", "It reported success, but nothing changed"),
        (ProblemCategory.UnexpectedChange, "unexpected_change", "The model changed in a way nobody asked for"),
        (ProblemCategory.HowToUnclear, "how_to_unclear", "I could not find out how to do it"),
        (ProblemCategory.Other, "other", "Something else")
    ];

    internal static string Code(this ProblemCategory category) => Find(category).Code;
    internal static string Label(this ProblemCategory category) => Find(category).Label;

    internal static ProblemCategory Parse(string code) =>
        All.FirstOrDefault(c => c.Code == code) is { Code: not null } known ? known.Category : throw Unknown();

    // JSON also accepts a number for an enum, so a value can be outside the list.
    private static (ProblemCategory Category, string Code, string Label) Find(ProblemCategory category) =>
        All.FirstOrDefault(c => c.Category == category) is { Code: not null } known ? known : throw Unknown();

    private static McpException Unknown() => new($"invalid_input: Unknown category. Use one of: {string.Join(", ", All.Select(c => c.Code))}.");
}
