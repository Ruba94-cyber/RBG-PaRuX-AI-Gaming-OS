using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ComicPanelSplit
{
    internal sealed record Edit(int Panel, string FirstCaption, string SecondCaption, string NewImagePrompt)
    {
        internal string Command(bool italian) =>
            (italian ? $"Dividi la vignetta {Panel.ToString(CultureInfo.InvariantCulture)} del fumetto: "
                : $"Split comic panel {Panel.ToString(CultureInfo.InvariantCulture)}: ")
            + FirstCaption + " | " + SecondCaption + " | " + NewImagePrompt;
    }

    private static readonly Regex Target = new(
        @"\A(?:split comic panel (?<panel>[1-9][0-9]?)|dividi la vignetta (?<panel>[1-9][0-9]?) del fumetto)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Edit Invalid = new(0, "", "", "");

    internal static Edit? Parse(string raw)
    {
        string text = raw.Trim();
        if (!Begins("Split comic panel") && !(Begins("Dividi la vignetta")
            && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase))) return null;

        const int maximumCommandLength = 1000;
        int colon = text.IndexOf(':');
        if (raw.Length > maximumCommandLength || colon <= 0 || raw.Any(VerticalOrControl)) return Invalid;
        Match match = Target.Match(text[..colon]);
        if (!match.Success) return Invalid;
        int number = int.Parse(match.Groups["panel"].Value, CultureInfo.InvariantCulture);
        string[] fields = text[(colon + 1)..].Split('|', StringSplitOptions.TrimEntries);
        if (fields.Length != 3) return Invalid;
        var edit = new Edit(number, fields[0], fields[1], fields[2]);
        return Valid(edit) ? edit : Invalid;

        bool Begins(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (text.Length == prefix.Length || text[prefix.Length] is ' ' or ':' or '.' or '?');
    }

    internal static bool Valid(Edit edit) => edit.Panel is >= 1 and <= ComicStoryDraft.MaximumPanels
        && Literal(edit.FirstCaption, ComicPanelField.Caption) && Literal(edit.SecondCaption, ComicPanelField.Caption)
        && Literal(edit.NewImagePrompt, ComicPanelField.ImagePrompt)
        && !string.Equals(edit.FirstCaption, edit.SecondCaption, StringComparison.OrdinalIgnoreCase);

    internal static ComicStoryDraft? Prepare(ComicStoryDraft? draft, Edit edit)
    {
        if (!Valid(edit) || draft?.Panels is not { } panels || !draft.IsValid(panels.Length)
            || edit.Panel > panels.Length) return null;
        return draft.EditPanel(edit.Panel, ComicPanelField.Caption, edit.FirstCaption)
            ?.InsertPanelAfter(edit.Panel, edit.SecondCaption, edit.NewImagePrompt);
    }

    internal static ComicStoryDraft? FromSaved(Conversation owner, string draftId, Edit edit) =>
        Latest(owner) is { } prior && prior.MessageId == draftId && TextDraft(owner, prior)
            ? Prepare(prior.ComicStory, edit) : null;

    // Identify this special compound edit by its exact adjacent local request,
    // not by relaxing the generic revision-shape rules for other history.
    internal static bool HasSplitRequest(Conversation owner, ChatMessage revision)
    {
        int position = owner.Messages.IndexOf(revision);
        return position > 0
            && owner.Messages[position - 1] is { Role: "user", CharacterReferenceAction: ChatCharacterReferencePolicy.StoryComicDiscussion }
            && Parse(owner.Messages[position - 1].Content) is not null;
    }

    internal static bool MatchesRecordedSplit(Conversation owner, ChatMessage prior, ChatMessage revision)
    {
        if (!TextDraft(owner, prior) || !TextDraft(owner, revision) || !SameLineage(prior, revision)) return false;
        int at = owner.Messages.IndexOf(revision);
        int start = owner.Messages.IndexOf(prior);
        if (start < 0 || at <= start + 1 || !ReadSplitRequest(owner, owner.Messages[at - 1], out var edit)) return false;
        for (int i = start + 1; i < at - 1; i++)
            if (IsDraft(owner, owner.Messages[i]) || (ChatCharacterReferencePolicy.IsOwnedBy(owner, owner.Messages[i])
                && owner.Messages[i].Role == "user"
                && owner.Messages[i].CharacterReferenceAction is ChatCharacterReferencePolicy.Pin or ChatCharacterReferencePolicy.Clear))
                return false;
        return ComicStoryChat.MatchesRequestDraft(revision.ComicStory, Prepare(prior.ComicStory, edit!));
    }

    internal static bool MatchesSuffix(Conversation candidate, Conversation durable, string sourceId,
        Edit edit, string requestId, string revisionId)
    {
        if (Latest(durable) is not { } prior || prior.MessageId != sourceId || !TextDraft(durable, prior)
            || !Suffix(candidate, durable, prior, requestId, revisionId, out var request, out var revision)
            || !ReadSplitRequest(candidate, request!, out var requestedEdit) || requestedEdit != edit)
            return false;
        return ComicStoryChat.MatchesRequestDraft(revision!.ComicStory, Prepare(prior.ComicStory, edit));
    }

    internal static bool MatchesRestoreSuffix(Conversation candidate, Conversation durable, string sourceId,
        string requestId, string revisionId)
    {
        if (Latest(durable) is not { } split || split.MessageId != sourceId
            || ComicPreviousDraft.ResolveMarker(durable, split, requireUnchangedPinEvent: true) is not { } prior
            || !MatchesRecordedSplit(durable, prior, split)
            || !Suffix(candidate, durable, split, requestId, revisionId, out var request, out var revision)
            || request?.Content is not ("Restore previous comic draft text." or "Ripristina il testo della bozza precedente."))
            return false;
        return ComicStoryChat.MatchesRequestDraft(revision!.ComicStory, prior.ComicStory);
    }

    private static bool Suffix(Conversation candidate, Conversation durable, ChatMessage prior,
        string requestId, string revisionId, out ChatMessage? request, out ChatMessage? revision)
    {
        request = revision = null;
        if (candidate.IsIncognito || candidate.Id != durable.Id || requestId == revisionId
            || requestId == prior.MessageId || revisionId == prior.MessageId
            || candidate.Messages is not { Count: >= 2 } rows || !Unique(candidate, prior.MessageId)
            || rows[^2].MessageId != requestId || !TextRequest(candidate, rows[^2])
            || rows[^1].MessageId != revisionId || !TextDraft(candidate, rows[^1])
            || !SameLineage(prior, rows[^1])) return false;
        request = rows[^2];
        revision = rows[^1];
        return true;
    }

    private static bool ReadSplitRequest(Conversation owner, ChatMessage request, out Edit? edit)
    {
        edit = TextRequest(owner, request) ? Parse(request.Content) : null;
        return edit is not null && Valid(edit)
            && (request.Content == edit.Command(italian: false) || request.Content == edit.Command(italian: true));
    }

    private static bool SameLineage(ChatMessage prior, ChatMessage revision) =>
        revision.CharacterStoryPromptEditId == prior.MessageId
        && revision.CharacterStoryLifecycleParentId == prior.CharacterStoryLifecycleParentId
        && revision.CharacterReferenceDigest == prior.CharacterReferenceDigest
        && revision.ComicStoryBatchFields is null;

    private static bool TextRequest(Conversation owner, ChatMessage marker) => !owner.IsIncognito
        && marker is { Role: "user", IsStreaming: false, IsError: false, TextInterruption: null, Attachments.Count: 0 }
        && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDiscussion
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, marker) && Unique(owner, marker.MessageId);

    private static bool TextDraft(Conversation owner, ChatMessage marker) => !owner.IsIncognito && IsDraft(owner, marker)
        && marker is { IsStreaming: false, IsError: false, TextInterruption: null, Attachments.Count: 0 }
        && Unique(owner, marker.MessageId)
        && marker.ComicStory is { Panels: { } panels } draft && draft.IsValid(panels.Length);

    private static ChatMessage? Latest(Conversation owner) => owner.Messages.LastOrDefault(row => IsDraft(owner, row));

    private static bool IsDraft(Conversation owner, ChatMessage marker) => marker.Role == "assistant"
        && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, marker);

    private static bool Unique(Conversation owner, string? id) => LocalStoryboardRenderArchive.IsCanonicalId(id)
        && owner.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;

    private static bool Literal(string text, ComicPanelField field) =>
        ComicStoryDraft.ValidLine(text, ComicStoryDraft.PanelFieldLimit(field))
        && !text.Contains('|') && !text.Any(VerticalOrControl);

    private static bool VerticalOrControl(char ch) => char.IsControl(ch) || ch is '\u2028' or '\u2029';
}
