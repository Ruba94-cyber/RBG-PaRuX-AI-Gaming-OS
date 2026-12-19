using System;
using System.Linq;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private ComicDiscussionMode? _comicDiscussion;
    internal bool IsComicDiscussionActive => _comicDiscussion is { } mode && MatchesComicDiscussion(mode);

    private static ChatMessage? LatestComicDraft(Conversation owner) => owner.Messages.LastOrDefault(message =>
        message.Role == "assistant" && message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, message));

    private bool MatchesComicDiscussion(ComicDiscussionMode mode)
    {
        var owner = Conversation;
        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
        return ReferenceEquals(mode, _comicDiscussion) && mode.Matches(owner, LatestComicDraft(owner), pin, image?.Id, digest);
    }

    private ComicDiscussionMode? CaptureComicDraft(ChatMessage target, ComicDiscussionMode? expected = null)
    {
        Conversation owner = Conversation;
        if (owner.IsIncognito || IsBusy || _characterIntake || GamingManager.Current.IsActive
            || !ReferenceEquals(target, LatestComicDraft(owner))
            || target.ComicStory is not { } draft || !LocalStoryboardRenderArchive.IsCanonicalId(target.MessageId)
            || !draft.IsValid(draft.Panels?.Length ?? 0))
            return null;

        ChatMessage? pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
        if ((pin is not null && (image is null || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)
                || !ChatCharacterReferencePolicy.IsDigest(digest)))
            || target.CharacterStoryLifecycleParentId != image?.Id || target.CharacterReferenceDigest != digest
            || (expected is not null && !expected.Matches(owner, target, pin, image?.Id, digest)))
            return null;

        return new(owner, target, draft, pin, image?.Id, digest);
    }

    // Read-only preparation for the owning desktop composer. No transcript rows,
    // persisted notices, or model requests are created, including in private Chat.
    internal ComicPreviousDraft.PanelTextComparison? ReadPreviouslySavedComicPanel(Conversation owner, int number)
    {
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
            && ConversationRevision == revision && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        lock (_persistGate)
        {
            if (!Current() || number < 1 || number > ComicStoryDraft.MaximumPanels
                || LatestComicDraft(owner) is not { } target || CaptureComicDraft(target) is null
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || LatestComicDraft(checkpoint.Conversation) is not { } saved || saved.MessageId != target.MessageId)
                return null;
            var previous = ComicPreviousDraft.Resolve(checkpoint.Conversation, saved, requireUnchangedPinEvent: true);
            var comparison = ComicPreviousDraft.ComparePanelText(saved.ComicStory, previous, number);
            return Current() && CaptureComicDraft(target) is not null ? comparison : null;
        }
    }

    internal ComicSavedPanelReview.StoryReading? ReadCurrentSavedComicStory(Conversation owner) =>
        ReadSavedComicStory(owner, ComicSavedPanelReview.ReadStory);

    internal ComicSavedPanelReview.StoryTextChange[]? CompareCurrentSavedComicStory(Conversation owner) =>
        ReadSavedComicStory(owner, ComicSavedPanelReview.CompareStoryText);

    private T? ReadSavedComicStory<T>(Conversation owner, Func<Conversation, Conversation, ChatMessage, T?> read)
        where T : class
    {
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
            && ConversationRevision == revision && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        lock (_persistGate)
        {
            if (!Current()
                || LatestComicDraft(owner) is not { } target || CaptureComicDraft(target) is not { } selection
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return null;
            var draft = read(owner, checkpoint.Conversation, target);
            return Current() && CaptureComicDraft(target, selection) is not null ? draft : null;
        }
    }

    internal ComicStoryPanel? ReadCurrentSavedComicPanel(Conversation owner, int number)
    {
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
            && ConversationRevision == revision && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        lock (_persistGate)
        {
            if (!Current() || number < 1 || number > ComicStoryDraft.MaximumPanels
                || LatestComicDraft(owner) is not { } target || CaptureComicDraft(target) is not { } selection
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return null;
            var panel = ComicSavedPanelReview.ReadCurrent(owner, checkpoint.Conversation, target, number);
            return Current() && CaptureComicDraft(target, selection) is not null ? panel : null;
        }
    }

    internal (ComicStoryPanel First, ComicStoryPanel Second)? ReadCurrentSavedComicPanels(Conversation owner, int first, int second)
    {
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
            && ConversationRevision == revision && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        lock (_persistGate)
        {
            if (!Current() || first == second || first is < 1 or > ComicStoryDraft.MaximumPanels
                || second is < 1 or > ComicStoryDraft.MaximumPanels
                || LatestComicDraft(owner) is not { } target || CaptureComicDraft(target) is not { } selection
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return null;
            var pair = ComicSavedPanelReview.ReadPair(owner, checkpoint.Conversation, target, first, second);
            return Current() && CaptureComicDraft(target, selection) is not null ? pair : null;
        }
    }

    internal ComicDraftRouteReview? ReadSavedComicDraftRouting(Conversation owner)
    {
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
            && ConversationRevision == revision && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        lock (_persistGate)
        {
            if (!Current() || LatestComicDraft(owner) is not { } target || CaptureComicDraft(target) is null
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || LatestComicDraft(checkpoint.Conversation) is not { } saved || saved.MessageId != target.MessageId)
                return null;
            var review = ComicDraftRouteReview.FromSaved(checkpoint.Conversation, saved);
            return Current() && CaptureComicDraft(target) is not null ? review : null;
        }
    }

    internal string? BuildCurrentComicTextBrief(ChatMessage target, ComicDiscussionMode selection,
        bool italian, int? panelNumber, ComicPanelField field)
    {
        lock (_persistGate)
        {
            // Revalidate the exact draft and reference after the preview, before copying.
            if (CaptureComicDraft(target, selection) is null || target.ComicStory is not { } draft) return null;
            return draft.BuildSelectedTextBrief(italian, panelNumber, field);
        }
    }

    internal bool TryBeginComicDiscussion(ChatMessage target)
    {
        if (CaptureComicDraft(target) is not { } captured) return false;
        if (!IsComicDiscussionActive)
        {
            _comicDiscussion = captured;
            RaiseState();
        }
        return true;
    }

    internal string? PrepareComicNarrativeRevision(ChatMessage target, string composer)
    {
        if (!string.IsNullOrEmpty(composer) || !TryBeginComicDiscussion(target) || !IsComicDiscussionActive)
            return null;
        return T(ComicStoryChat.RewriteNarrativeEnglish, ComicStoryChat.RewriteNarrativeItalian) + " ";
    }

    internal void EndComicDiscussion()
    {
        if (_comicDiscussion is null || IsBusy || _characterIntake) return;
        _comicDiscussion = null;
        RaiseState();
    }

    private Task? TryHandleComicDiscussion(string text, bool incompatibleInput)
    {
        string trimmed = (text ?? string.Empty).Trim();
        var command = ComicStoryChat.DiscussionControl(trimmed);
        if (command != ComicDiscussionControl.None && incompatibleInput)
        {
            RecordStoryNotice(T("Enter or exit comic discussion without attachments or a one-time skill.",
                "Entra o esci dalla discussione del fumetto senza allegati né skill per il singolo invio."), error: true);
            return Task.CompletedTask;
        }
        if (command == ComicDiscussionControl.Exit)
        {
            EndComicDiscussion();
            return Task.CompletedTask;
        }
        if (command == ComicDiscussionControl.Enter)
        {
            if (LatestComicDraft(Conversation) is not { } latest || !TryBeginComicDiscussion(latest))
                RecordStoryNotice(T("Open a saved chat with a current comic draft and its original reference first.",
                    "Apri prima una chat salvata con una bozza di fumetto corrente e il suo riferimento originale."), error: true);
            return Task.CompletedTask;
        }

        if (_comicDiscussion is not { } mode) return null;
        if (!MatchesComicDiscussion(mode))
        {
            _comicDiscussion = null;
            RecordStoryNotice(T("The previous comic discussion no longer matches this draft or reference. Nothing was sent. Reopen comic discussion for the current draft, or resend normally.",
                "La discussione non corrisponde più alla bozza o al riferimento attuale. Non è stato inviato nulla. Riapri la discussione sulla bozza corrente oppure invia di nuovo normalmente."), error: true);
            RaiseState();
            return Task.CompletedTask;
        }

        if (GamingManager.Current.IsActive)
        {
            RecordStoryNotice(T("Comic discussion is paused during Gaming Mode. Nothing was sent.",
                "La discussione del fumetto è sospesa durante la modalità Gaming. Non è stato inviato nulla."), error: true);
            return Task.CompletedTask;
        }
        var explicitComic = ComicStoryChat.Parse(trimmed);
        if (incompatibleInput || trimmed.StartsWith("/", StringComparison.Ordinal)
            || (explicitComic is not null && !explicitComic.Discuss && !explicitComic.RevisesSavedDraft)
            || ChatCharacterReferencePolicy.Parse(trimmed, RouteKind.ChatNormal, ChatCharacterReferencePolicy.HasPin(Conversation),
                ChatCharacterReferencePolicy.ReadTextStoryboard(Conversation).Active is not null).Action is not null)
        {
            RecordStoryNotice(T("Exit comic discussion before using other Chat actions. Nothing was sent.",
                "Esci dalla discussione del fumetto prima di usare altre azioni della chat. Non è stato inviato nulla."), error: true);
            return Task.CompletedTask;
        }

        ComicStoryCommand question = explicitComic ?? new(trimmed, 0, Discuss: true,
            Valid: ComicStoryDraft.ValidLine(trimmed, ComicStoryDraft.MaximumQuestionLength));
        return RunComicStoryAsync(question, incompatibleInput: false, discussionMode: mode);
    }
}
