using System.Globalization;
using System.Text.Json;

namespace PaRuX.Contracts;

public enum ComicPanelField { None, Caption, ImagePrompt }

/// <summary>One reviewed text-only change set. Null leaves that story field unchanged.</summary>
public sealed record ComicStoryTextChanges(string? Title, string? Narrative, string? Continuity)
{
    public const int TitleField = 1;
    public const int NarrativeField = 2;
    public const int ContinuityField = 4;
    public int FieldMask => Mask(Title is not null, Narrative is not null, Continuity is not null);

    public static int Mask(bool title, bool narrative, bool continuity) =>
        (title ? TitleField : 0) | (narrative ? NarrativeField : 0) | (continuity ? ContinuityField : 0);

    public static bool IsBatchMask(int mask) =>
        mask is (TitleField | NarrativeField) or (TitleField | ContinuityField)
            or (NarrativeField | ContinuityField) or (TitleField | NarrativeField | ContinuityField);

    public ComicStoryDraft? ApplyTo(ComicStoryDraft? draft)
    {
        if (FieldMask == 0) return null;
        if (Title is not null) draft = draft?.EditStoryText(ComicStoryTextField.Title, Title);
        if (Narrative is not null) draft = draft?.EditStoryText(ComicStoryTextField.Narrative, Narrative);
        if (Continuity is not null) draft = draft?.EditStoryText(ComicStoryTextField.Continuity, Continuity);
        return draft;
    }
}

public enum ComicStoryTextField { Title, Narrative, Continuity }

public sealed record ComicRoutingRefusal(string RequestId, string Reason)
{
    public const string AlternateLane = "alternate_lane";
    public const string LaneUnavailable = "lane_unavailable";
    public const string ManualSelection = "manual_selection";
    public const string ReviewedCaptionUnavailable = "reviewed_caption_unavailable";
    public const string ReviewedDescriptionUnavailable = "reviewed_description_unavailable";
    public const string ReviewedDraftUnavailable = "reviewed_draft_unavailable";
    public const string ReviewedEndingUnavailable = "reviewed_ending_unavailable";
    public const string ReviewedNarrativeUnavailable = "reviewed_narrative_unavailable";
    public const string ReviewedStoryDiscussionUnavailable = "reviewed_story_discussion_unavailable";
    public const string ReviewedPanelDiscussionUnavailable = "reviewed_panel_discussion_unavailable";
    public const string ProfileUnavailable = "profile_unavailable";
    public const string RoutingChanged = "routing_changed";
    public const string OperationNotFresh = "operation_not_fresh";

    public string? GetExactReason(string requestId) => RequestId == requestId
        && Reason is AlternateLane or LaneUnavailable or ManualSelection or ReviewedCaptionUnavailable or ReviewedDescriptionUnavailable
            or ReviewedPanelDiscussionUnavailable or ReviewedStoryDiscussionUnavailable or ReviewedDraftUnavailable
            or ReviewedEndingUnavailable or ReviewedNarrativeUnavailable or ProfileUnavailable or RoutingChanged or OperationNotFresh
        ? Reason : null;
}

public sealed record ComicStoryPanel(int Number, string Caption, string ImagePrompt);

/// <summary>Two exact saved text rows, with the after-state implied by their exchange.</summary>
public sealed record ComicPanelImageSwapReview(ComicStoryPanel First, ComicStoryPanel Second)
{
    public string Format(bool italian)
    {
        string Row(ComicStoryPanel before, ComicStoryPanel after) =>
            FormattableString.Invariant($"{(italian ? "Vignetta" : "Panel")} {before.Number}: {before.Caption}")
            + "\n" + (italian ? "Descrizione attuale: " : "Current description: ") + before.ImagePrompt
            + "\n" + (italian ? "Dopo lo scambio: " : "After the swap: ") + after.ImagePrompt;
        return Row(First, Second) + "\n\n" + Row(Second, First);
    }
}

public sealed record ComicStoryDraft(string Title, string Narrative, string Continuity, ComicStoryPanel[] Panels)
{
    public const int MaximumPanels = 12;
    public const int MaximumQuestionLength = 600;
    public const int MaximumTitleLength = 96;
    public const int MaximumContinuityLength = 400;
    public const int MaximumNarrativeLength = 2200;
    public const int MaximumDiscussionReplyLength = 1600;
    public const int MaximumDiscussionTurns = 3;
    public const int MaximumJsonBytes = 72 * 1024;
    internal const string LocalDraftTurn = "story-comic-draft";
    internal const string LocalDiscussionTurn = "story-comic-discussion";
    internal static bool IsLocalStoryTurn(string? action) => action is LocalDraftTurn or LocalDiscussionTurn;

    /// <summary>A portable plain-text brief, without Chat instructions or media metadata.</summary>
    public string? BuildTextBrief(bool italian)
    {
        if (Panels is not { } panels || !IsValid(panels.Length)) return null;
        var text = new System.Text.StringBuilder();
        AppendBriefLine(text, Title).Append("\n\n");
        AppendBriefLine(text, Narrative).Append("\n\n")
            .Append(italian ? "Continuità visiva: " : "Visual continuity: ");
        AppendBriefLine(text, Continuity);
        foreach (var panel in panels)
            AppendBriefPanel(text, panel, italian);
        return text.ToString();
    }

    /// <summary>A text-only brief for one exact panel, excluding unrelated story prose and panels.</summary>
    public string? BuildPanelTextBrief(int number, bool italian)
    {
        if (Panels is not { } panels || !IsValid(panels.Length) || number < 1 || number > panels.Length)
            return null;
        var text = new System.Text.StringBuilder();
        AppendBriefLine(text, Title).Append("\n\n")
            .Append(italian ? "Continuità visiva: " : "Visual continuity: ");
        AppendBriefLine(text, Continuity);
        AppendBriefPanel(text, panels[number - 1], italian);
        return text.ToString();
    }

    /// <summary>The exact chosen text slice for preview/export; a single field omits all other story content.</summary>
    public string? BuildSelectedTextBrief(bool italian, int? number, ComicPanelField field)
    {
        if (field == ComicPanelField.None)
            return number is int panelNumber ? BuildPanelTextBrief(panelNumber, italian) : BuildTextBrief(italian);
        if (Panels is not { } panels || !IsValid(panels.Length)
            || number is not int ordinal || ordinal < 1 || ordinal > panels.Length) return null;
        string? value = field switch
        {
            ComicPanelField.Caption => panels[ordinal - 1].Caption,
            ComicPanelField.ImagePrompt => panels[ordinal - 1].ImagePrompt,
            _ => null
        };
        return value is null ? null : AppendBriefLine(new System.Text.StringBuilder(), value).ToString();
    }

    private static void AppendBriefPanel(System.Text.StringBuilder text, ComicStoryPanel panel, bool italian)
    {
        text.Append("\n\n").Append(panel.Number.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(". ");
        AppendBriefLine(text, panel.Caption).Append('\n')
            .Append(italian ? "Descrizione immagine: " : "Image description: ");
        AppendBriefLine(text, panel.ImagePrompt);
    }

    private static System.Text.StringBuilder AppendBriefLine(System.Text.StringBuilder text, string value)
    {
        // Legacy drafts can contain Unicode line and paragraph separators. Preserve the
        // saved draft, but do not let an exported field create its own numbered line.
        return text.Append(value.Replace('\u2028', ' ').Replace('\u2029', ' '));
    }

    public bool IsValid(int count) =>
        count is >= 1 and <= MaximumPanels && Panels is not null && Panels.Length == count
        && ValidLine(Title, MaximumTitleLength) && ValidLine(Narrative, MaximumNarrativeLength) && ValidLine(Continuity, MaximumContinuityLength)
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

    public static bool ValidReplacementTitle(string? title) =>
        ValidLine(title, MaximumTitleLength) && title!.IndexOfAny(['\u2028', '\u2029']) < 0
        && title!.Any(char.IsLetterOrDigit);

    /// <summary>Replace only the title in a new text draft.</summary>
    public ComicStoryDraft? RenameTitle(string? title) =>
        IsValid(Panels?.Length ?? 0) && ValidReplacementTitle(title) && title != Title
            ? this with { Title = title!, Panels = Panels!.ToArray() } : null;

    public static bool ValidReplacementContinuity(string? continuity) =>
        ValidLine(continuity, MaximumContinuityLength) && continuity!.IndexOfAny(['\u2028', '\u2029']) < 0;

    /// <summary>Replace only the shared story notes, not the reference attachment or panel descriptions.</summary>
    public ComicStoryDraft? ReplaceContinuity(string? continuity) =>
        IsValid(Panels?.Length ?? 0) && ValidReplacementContinuity(continuity) && continuity != Continuity
            ? this with { Continuity = continuity!, Panels = Panels!.ToArray() } : null;

    public ComicStoryDraft? EditStoryText(ComicStoryTextField field, string? text) => field switch
    {
        ComicStoryTextField.Title => RenameTitle(text),
        ComicStoryTextField.Narrative => RewriteNarrative(text),
        ComicStoryTextField.Continuity => ReplaceContinuity(text),
        _ => null
    };

    public static int PanelFieldLimit(ComicPanelField field) => field switch
    {
        ComicPanelField.Caption => 280,
        ComicPanelField.ImagePrompt => 360,
        _ => 0
    };

    /// <summary>A literal single-field edit. Narrative and every other panel remain unchanged.</summary>
    public ComicStoryDraft? EditPanel(int number, ComicPanelField field, string? text)
    {
        if (!IsValid(Panels?.Length ?? 0) || number < 1 || number > Panels!.Length
            || !ValidLine(text, PanelFieldLimit(field))) return null;
        var before = Panels[number - 1];
        var after = field == ComicPanelField.Caption ? before with { Caption = text! } : before with { ImagePrompt = text! };
        return ReplacePanel(number, before, after);
    }

    /// <summary>Replace the two literal fields in a single draft revision, or leave both unchanged.</summary>
    public ComicStoryDraft? EditPanelText(int number, string? caption, string? imagePrompt)
    {
        if (!IsValid(Panels?.Length ?? 0) || number < 1 || number > Panels!.Length
            || !ValidLine(caption, PanelFieldLimit(ComicPanelField.Caption))
            || !ValidLine(imagePrompt, PanelFieldLimit(ComicPanelField.ImagePrompt))) return null;
        var before = Panels[number - 1];
        var after = before with { Caption = caption!, ImagePrompt = imagePrompt! };
        return ReplacePanel(number, before, after);
    }

    private ComicStoryDraft? ReplacePanel(int number, ComicStoryPanel before, ComicStoryPanel after)
    {
        if (after == before) return null;
        var edited = Panels.ToArray();
        edited[number - 1] = after;
        var draft = this with { Panels = edited };
        return draft.IsValid(edited.Length) ? draft : null;
    }

    /// <summary>Reorder the two text fields together and retain the exact content of every panel.</summary>
    public ComicStoryDraft? MovePanel(int from, int to)
    {
        if (!IsValid(Panels?.Length ?? 0) || from < 1 || from > Panels!.Length
            || to < 1 || to > Panels!.Length || from == to) return null;
        var order = Panels.ToList();
        var panel = order[from - 1];
        order.RemoveAt(from - 1);
        order.Insert(to - 1, panel);
        return this with { Panels = order.Select((row, index) =>
            row.Number == index + 1 ? row : row with { Number = index + 1 }).ToArray() };
    }

    /// <summary>Exchange exactly two text panels without shifting the intervening order.</summary>
    public ComicStoryDraft? SwapPanels(int first, int second)
    {
        if (!IsValid(Panels?.Length ?? 0) || first < 1 || first > Panels!.Length
            || second < 1 || second > Panels.Length || first == second) return null;
        var panels = Panels.ToArray();
        panels[first - 1] = Panels[second - 1] with { Number = first };
        panels[second - 1] = Panels[first - 1] with { Number = second };
        return this with { Panels = panels };
    }

    public ComicPanelImageSwapReview? ReviewPanelImageSwap(int first, int second)
    {
        if (!IsValid(Panels?.Length ?? 0) || first < 1 || first > Panels!.Length
            || second < 1 || second > Panels.Length || first == second)
            return null;
        return new(Panels[first - 1], Panels[second - 1]);
    }

    /// <summary>Exchange exactly two distinct visual prompts while keeping the dialogue in place.</summary>
    public ComicStoryDraft? SwapPanelImagePrompts(int first, int second)
    {
        if (ReviewPanelImageSwap(first, second) is not { } swap) return null;
        var panels = Panels.ToArray();
        panels[first - 1] = swap.First with { ImagePrompt = swap.Second.ImagePrompt };
        panels[second - 1] = swap.Second with { ImagePrompt = swap.First.ImagePrompt };
        return this with { Panels = panels };
    }

    /// <summary>Exchange exactly two captions while keeping the visual prompts in place.</summary>
    public ComicStoryDraft? SwapPanelCaptions(int first, int second)
    {
        if (!IsValid(Panels?.Length ?? 0) || first < 1 || first > Panels!.Length
            || second < 1 || second > Panels.Length || first == second)
            return null;
        var left = Panels[first - 1];
        var right = Panels[second - 1];
        if (string.Equals(left.Caption, right.Caption, StringComparison.Ordinal)) return null;
        var panels = Panels.ToArray();
        panels[first - 1] = left with { Caption = right.Caption };
        panels[second - 1] = right with { Caption = left.Caption };
        return this with { Panels = panels };
    }

    /// <summary>Reuse literal dialogue while keeping the destination's distinct visual prompt.</summary>
    public ComicStoryDraft? CopyPanelCaption(int source, int destination)
    {
        if (!IsValid(Panels?.Length ?? 0) || source < 1 || source > Panels!.Length
            || destination < 1 || destination > Panels.Length || source == destination)
            return null;
        return EditPanel(destination, ComicPanelField.Caption, Panels[source - 1].Caption);
    }

    /// <summary>Create one new text panel with existing dialogue and a distinct visual prompt.</summary>
    public ComicStoryDraft? InsertAfterWithCopiedCaption(int source, int after, string? imagePrompt)
    {
        if (!IsValid(Panels?.Length ?? 0) || source < 1 || source > Panels!.Length)
            return null;
        return InsertPanelAfter(after, Panels[source - 1].Caption, imagePrompt);
    }

    /// <summary>Append a single text panel without modifying the existing story or illustrations.</summary>
    public ComicStoryDraft? AppendPanel(string? caption, string? imagePrompt) =>
        InsertPanelAfter(Panels?.Length ?? 0, caption, imagePrompt);

    /// <summary>Insert one literal text panel immediately after the specified existing panel.</summary>
    public ComicStoryDraft? InsertPanelAfter(int number, string? caption, string? imagePrompt) =>
        number < 1 ? null : InsertPanelAt(number, caption, imagePrompt);

    /// <summary>Insert one literal text panel immediately before the specified existing panel.</summary>
    public ComicStoryDraft? InsertPanelBefore(int number, string? caption, string? imagePrompt) =>
        number < 1 || number > (Panels?.Length ?? 0) ? null : InsertPanelAt(number - 1, caption, imagePrompt);

    private ComicStoryDraft? InsertPanelAt(int precedingCount, string? caption, string? imagePrompt)
    {
        if (!IsValid(Panels?.Length ?? 0) || Panels!.Length >= MaximumPanels
            || precedingCount > Panels.Length
            || !ValidLine(caption, PanelFieldLimit(ComicPanelField.Caption))
            || !ValidLine(imagePrompt, PanelFieldLimit(ComicPanelField.ImagePrompt))
            || Panels.Any(panel => string.Equals(panel.ImagePrompt, imagePrompt, StringComparison.OrdinalIgnoreCase)))
            return null;
        ComicStoryPanel[] next = new ComicStoryPanel[Panels.Length + 1];
        Array.Copy(Panels, next, precedingCount);
        next[precedingCount] = new(precedingCount + 1, caption!, imagePrompt!);
        for (int i = precedingCount; i < Panels.Length; i++)
            next[i + 1] = Panels[i] with { Number = i + 2 };
        return this with { Panels = next };
    }

    /// <summary>Remove one panel from a new text draft without changing its narrative or the original draft.</summary>
    public ComicStoryDraft? RemovePanel(int number)
    {
        if (!IsValid(Panels?.Length ?? 0) || Panels!.Length == 1 || number < 1 || number > Panels.Length)
            return null;
        return this with { Panels = Panels.Where(row => row.Number != number).Select((row, index) =>
            row.Number == index + 1 ? row : row with { Number = index + 1 }).ToArray() };
    }

    public const int MaximumEndingLength = 480;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasEditableEnding => IsValid(Panels?.Length ?? 0) && EndingStart(Narrative) > 0;

    /// <summary>Keep the opening byte-for-byte; a rewrite changes one final sentence, never any panel data.</summary>
    public ComicStoryDraft? RewriteEnding(string? ending)
    {
        if (!HasEditableEnding || !IsSingleSentence(ending)) return null;
        int boundary = EndingStart(Narrative);
        string revised = Narrative[..boundary] + ending;
        return revised.Length <= MaximumNarrativeLength && revised != Narrative
            ? this with { Narrative = revised, Panels = Panels.ToArray() } : null;
    }

    /// <summary>Rewrite the prose only. The prior draft and every panel stay immutable.</summary>
    public ComicStoryDraft? RewriteNarrative(string? narrative) =>
        IsValid(Panels?.Length ?? 0) && ValidLine(narrative, MaximumNarrativeLength)
        && narrative!.Any(char.IsLetterOrDigit) && narrative != Narrative
            ? this with { Narrative = narrative!, Panels = Panels!.ToArray() } : null;

    private static int EndingStart(string narrative)
    {
        // Only an explicit sentence boundary followed by whitespace is usable.
        // Never split a single sentence or silently rewrite the whole narrative.
        if (narrative.Length < 4) return -1;
        int quotedStart = -1;
        char opener = OpeningQuoteFor(narrative[^1]);
        if (opener != '\0')
        {
            quotedStart = narrative.LastIndexOf(opener, narrative.Length - 2);
            if (quotedStart < 1 || !IsSingleSentence(narrative[quotedStart..])) return -1;
        }
        else if (narrative[^1] is not ('.' or '!' or '?')) return -1;
        for (int i = quotedStart >= 0 ? quotedStart - 2 : narrative.Length - 2; i >= 1; i--)
        {
            if (narrative[i] is not ('.' or '!' or '?') || !IsSentenceSpace(narrative[i + 1])) continue;
            int start = i + 2;
            while (start < narrative.Length && IsSentenceSpace(narrative[start])) start++;
            if (start == narrative.Length || (quotedStart >= 0 ? start != quotedStart : !char.IsUpper(narrative[start]))
                || narrative[i - 1] is '.' or '!' or '?')
                return -1;
            if (narrative[i] == '.')
            {
                int wordStart = i - 1;
                while (wordStart > 0 && char.IsLetter(narrative[wordStart - 1])) wordStart--;
                string prior = narrative[wordStart..i].ToLowerInvariant();
                if (prior.Length <= 1 || prior is "mr" or "mrs" or "ms" or "dr" or "st" or "sr" or "vs"
                    or "sig" or "dott" or "prof" or "ecc" or "etc") return -1;
            }
            return start;
        }
        return -1;
    }

    private static bool IsSentenceSpace(char value) =>
        char.GetUnicodeCategory(value) == UnicodeCategory.SpaceSeparator;

    public static bool ValidReplacementEnding(string? value) =>
        IsSingleSentence(value) && value!.IndexOfAny(['\u2028', '\u2029']) < 0;

    private static char OpeningQuoteFor(char closing) => closing switch
    {
        '”' => '“',
        '»' => '«',
        '"' => '"',
        _ => '\0'
    };

    private static bool IsSingleSentence(string? value)
    {
        if (value is null || !ValidLine(value, MaximumEndingLength)) return false;
        ReadOnlySpan<char> sentence = value.AsSpan();
        char opener = OpeningQuoteFor(sentence[^1]);
        if (opener != '\0')
        {
            if (sentence.Length < 4 || sentence[0] != opener) return false;
            sentence = sentence[1..^1];
            if (sentence.IndexOfAny('"', '“', '”') >= 0 || sentence.IndexOfAny('«', '»') >= 0) return false;
        }
        if (!char.IsUpper(sentence[0]) || sentence[^1] is not ('.' or '!' or '?')) return false;
        for (int i = 0; i < sentence.Length - 1; i++)
            if (sentence[i] is '.' or '!' or '?') return false;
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

/// <summary>One reviewed field of a saved comic panel, never the underlying image.</summary>
public sealed record ComicPanelRevision(int Number, ComicPanelField Field)
{
    public bool IsValidFor(ComicStoryDraft? draft) => draft is not null && Number >= 1
        && Number <= (draft.Panels?.Length ?? 0) && ComicStoryDraft.PanelFieldLimit(Field) > 0;

    public ComicStoryDraft? Apply(ComicStoryDraft? draft, string? replacement) =>
        IsValidFor(draft) && replacement is { } text && ComicStoryDraft.ValidLine(text, ComicStoryDraft.PanelFieldLimit(Field))
        && text.Any(char.IsLetterOrDigit) && !text.Any(ch =>
            char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)
            ? draft!.EditPanel(Number, Field, text) : null;
}

public sealed record ComicStoryDiscussionTurn(string Question, string Reply);
public sealed record ComicStoryRequest(string RequestId, string Subject, int PanelCount, ComicStoryDraft? DiscussDraft = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ReviseEnding = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ComicStoryDiscussionTurn[]? RecentDiscussion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ReviseNarrative = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ComicPanelRevision? PanelRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? DiscussPanel = null)
{
    public ComicStoryPanel? SelectedDiscussionPanel() => DiscussPanel is int number
        && !ReviseEnding && !ReviseNarrative && PanelRevision is null
        && (RecentDiscussion is null || (RecentDiscussion.Length > 0 && HasValidRecentDiscussion()))
        && DiscussDraft?.Panels is { } panels && number >= 1 && number <= panels.Length
        && panels[number - 1] is { } panel && panel.Number == number ? panel : null;

    public bool HasValidPanelRevision() => PanelRevision is null || (!ReviseEnding && !ReviseNarrative
        && RecentDiscussion is null && PanelRevision.IsValidFor(DiscussDraft));

    public bool HasValidRecentDiscussion() => RecentDiscussion is null
        || (DiscussDraft is not null && !ReviseEnding && !ReviseNarrative && RecentDiscussion.Length <= ComicStoryDraft.MaximumDiscussionTurns
            && RecentDiscussion.All(turn => turn is not null && ComicStoryDraft.ValidLine(turn.Question, ComicStoryDraft.MaximumQuestionLength)
                && ComicStoryDraft.ValidLine(turn.Reply, ComicStoryDraft.MaximumDiscussionReplyLength)));
}
/// <summary>Display-only role evidence for an admitted comic text stage, not lane or model authority.</summary>
public sealed record ComicTextRoleReceipt(string RequestedRole, string ResolvedRole, bool? UsedStandardFallback)
{
    /// <summary>Observed Automatic settings profile, not a lane grant or performance measurement.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AutomaticProfile { get; init; }

    public bool IsValid() => RequestedRole is "reasoning" or "standard"
        && ResolvedRole is "standard" or "reasoning" or "coding" or "fast"
        && UsedStandardFallback is not null
        && (UsedStandardFallback == false || ResolvedRole == "standard");
}

public sealed record ComicStoryResponse(string RequestId, ComicStoryDraft? Draft, string? Reply,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool EndingRevision = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool NarrativeRevision = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ComicPanelRevision? PanelRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? DiscussPanel = null)
{
    public ComicStoryDraft? ApplyExactPanelRevision(ComicStoryRequest request) =>
        request.RequestId == RequestId && request.PanelRevision is { } target && target == PanelRevision
        && request.HasValidPanelRevision() && Draft is null && !EndingRevision && !NarrativeRevision
            ? target.Apply(request.DiscussDraft, Reply) : null;


    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelFile { get; init; }

    /// <summary>The observed managed text backend for this exact reply. Not device, speed or lane evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RuntimeBackend { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ComicTextRoleReceipt? TextRoleReceipt { get; init; }

    public static ComicTextRoleReceipt? VerifiedDisplayRoles(string? modelFile, string? backend, ComicTextRoleReceipt? receipt,
        string? selection = null)
    {
        if (VerifiedDisplayBackend(modelFile, backend) is null || receipt?.IsValid() != true) return null;
        return receipt.AutomaticProfile is null || (selection is null
            && receipt.AutomaticProfile is (AutoIntelligenceProfile.Responsive or AutoIntelligenceProfile.Balanced
                or AutoIntelligenceProfile.MaxIntelligence or AutoIntelligenceProfile.Custom))
            ? receipt : receipt with { AutomaticProfile = null };
    }

    public const string ReviewedResidentStandard = "reviewed_resident_standard";

    /// <summary>Observed selection for this reply, not role ranking, a file digest or permission to dispatch.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TextSelection { get; init; }

    public static string? VerifiedDisplaySelection(string? modelFile, string? backend, string? selection,
        ComicTextRoleReceipt? roles = null) =>
        selection == ReviewedResidentStandard && roles is null && VerifiedDisplayBackend(modelFile, backend) is not null
            ? ReviewedResidentStandard : null;

    public const string CudaTextBackend = "text-cuda";
    public const string VulkanTextBackend = "text-vulkan";

    public static string? VerifiedDisplayBackend(string? modelFile, string? backend) =>
        IsDisplayModelFile(modelFile) && (backend is CudaTextBackend or VulkanTextBackend) ? backend : null;

    /// <summary>A display-safe basename from the admitted managed local runtime, not a lane or hardware certificate.</summary>
    public static bool IsDisplayModelFile(string? file) => file is { Length: > 5 and <= 240 }
        && file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && ComicStoryDraft.ValidLine(file, 240)
        && !file.Any(ch => ch is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*'
            || char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator);
}
