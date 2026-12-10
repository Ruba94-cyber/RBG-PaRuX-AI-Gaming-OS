using System.Text.Json;

namespace PaRuX.Contracts;

public sealed record ComicStoryPanel(int Number, string Caption, string ImagePrompt);

public sealed record ComicStoryDraft(string Title, string Narrative, string Continuity, ComicStoryPanel[] Panels)
{
    public const int MaximumPanels = 12;
    public const int MaximumJsonBytes = 72 * 1024;
    internal const string LocalDraftTurn = "story-comic-draft";
    internal const string LocalDiscussionTurn = "story-comic-discussion";
    internal static bool IsLocalStoryTurn(string? action) => action is LocalDraftTurn or LocalDiscussionTurn;

    public bool IsValid(int count) =>
        count is >= 1 and <= MaximumPanels && Panels is not null && Panels.Length == count
        && ValidLine(Title, 96) && ValidLine(Narrative, 2200) && ValidLine(Continuity, 400)
        && Panels.Select((panel, index) => panel is not null && panel.Number == index + 1
            && ValidLine(panel.Caption, 280) && ValidLine(panel.ImagePrompt, 360)).All(valid => valid)
        && Panels.Select(panel => panel.ImagePrompt).Distinct(StringComparer.OrdinalIgnoreCase).Count() == count;

    public static bool ValidLine(string? text, int cap)
    {
        if (text is not { Length: > 0 } || text.Length > cap || text.Trim() != text) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsSurrogate(ch))
            {
                if (!char.IsHighSurrogate(ch) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return false;
                i++;
                continue;
            }
            if (char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format) return false;
        }
        return true;
    }

    public static ComicStoryDraft? Read(string? json, int count)
    {
        if (json is null || json.Length is 0 or > 16_384) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 6, AllowDuplicateProperties = false });
            JsonElement root = doc.RootElement;
            if (!ExactObject(root, "title", "narrative", "continuity", "panels") || !root.TryGetProperty("panels", out var panels)
                || panels.ValueKind != JsonValueKind.Array || panels.GetArrayLength() != count
                || !panels.EnumerateArray().All(panel => ExactObject(panel, "number", "caption", "imagePrompt")))
                return null;
            var draft = root.Deserialize<ComicStoryDraft>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return draft?.IsValid(count) == true ? draft : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static bool ExactObject(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length
        && names.All(name => value.TryGetProperty(name, out _));
}

public sealed record ComicStoryRequest(string RequestId, string Subject, int PanelCount, ComicStoryDraft? DiscussDraft = null);
public sealed record ComicStoryResponse(string RequestId, ComicStoryDraft? Draft, string? Reply);
