using System.Text.Json;

namespace PaRuX.UITests.Infrastructure;

/// <summary>One standalone comic with two durable revisions and no reference, attachment, or engine state.</summary>
internal static class SyntheticComicComparisonHistory
{
    internal const string Id = "f1a6328813e34f7fb4d347137ee7823b";
    internal const string Title = "Native comic comparison fixture";
    internal const string PreviousCaption = "The lantern stays dark";
    internal const string CurrentCaption = "The lantern wakes at dawn";
    internal const string PreviousDescription = "An unlit lantern beside the pier";
    internal const string CurrentDescription = "A warm lantern beside the pier";
    internal const string OtherPanel = "A blue boat alone";
    internal const string CurrentMarker = "Current fixture comic revision";
    private const string PreviousId = "0f2fbbb86873473b9d556f546585ac2a";
    private const string CurrentId = "61d2070adae9486cbfcde07763830d3d";

    internal static string Document(DateTime timestamp) => JsonSerializer.Serialize(new
    {
        Id,
        Title,
        CreatedUtc = timestamp,
        UpdatedUtc = timestamp,
        IsIncognito = false,
        Messages = new[]
        {
            Turn(PreviousId, null, "Previous fixture comic revision", PreviousCaption, PreviousDescription, timestamp.AddMinutes(-1)),
            Turn(CurrentId, PreviousId, CurrentMarker, CurrentCaption, CurrentDescription, timestamp)
        },
        Branches = Array.Empty<object>()
    });

    private static object Turn(string id, string? parent, string label, string caption, string imagePrompt, DateTime timestamp) => new
    {
        Role = "assistant",
        Content = label,
        MessageId = id,
        TimestampUtc = timestamp,
        CharacterReferenceAction = "story-comic-draft",
        CharacterReferenceOwnerId = Id,
        CharacterStoryPromptEditId = parent,
        ComicStory = new
        {
            Title = "The midnight harbor",
            Narrative = "A small boat heads for the pier and finds the lighthouse.",
            Continuity = "A lighthouse on a quiet harbor.",
            Panels = new[]
            {
                new { Number = 1, Caption = OtherPanel, ImagePrompt = "A blue boat passes the lighthouse" },
                new { Number = 2, Caption = caption, ImagePrompt = imagePrompt }
            }
        }
    };
}
