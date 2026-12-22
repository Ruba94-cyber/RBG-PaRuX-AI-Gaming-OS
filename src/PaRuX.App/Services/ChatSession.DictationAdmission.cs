using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record DictationRow(Conversation Owner, string OwnerId, long Revision,
        ChatMessage Request, ChatMessage Message);

    internal event Action<DictationRow>? DictationRowAdded;

    internal bool OwnsDictationRow(DictationRow row)
    {
        lock (_persistGate)
        {
            return ReferenceEquals(Conversation, row.Owner) && ConversationRevision == row.Revision
                && row.Owner.Id == row.OwnerId && !row.Owner.IsIncognito
                && row.Owner.Messages.Exists(message => ReferenceEquals(message, row.Request))
                && row.Owner.Messages.Exists(message => ReferenceEquals(message, row.Message));
        }
    }

    private bool TryAppendDictationReply(DictationRow row, Func<bool> ownsTurn)
    {
        lock (_persistGate)
        {
            if (!ownsTurn()) return false;
            row.Owner.Messages.Add(row.Message);
            return true;
        }
    }

    private void PublishDictationRow(DictationRow row)
    {
        try { DictationRowAdded?.Invoke(row); }
        catch (Exception ex) { Log.Write("Dictation message observer failed: " + ex.GetType().Name); }
    }

    /// <summary>Admits only reviewed ordinary text. No composer state is changed on refusal.</summary>
    internal bool TryAdmitDictation(Conversation owner, string ownerId, long ownerRevision, string composed,
        Func<bool> ownsExactDraft, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || string.IsNullOrEmpty(ownerId) || string.IsNullOrWhiteSpace(composed)) return false;
        string text = composed.Trim();
        RouteKind route = RouterService.Classify(text);
        // Do not jump over any specialized, confirmation, attachment or
        // directional workflow by treating it as an ordinary automatic turn.
        if (text.StartsWith('/') || route is not (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning))
            return false;
        ChatMessage request;
        lock (_persistGate)
        {
            bool IsCurrent() => ownsExactDraft() && !ct.IsCancellationRequested
                && ReferenceEquals(Conversation, owner) && owner.Id == ownerId && ConversationRevision == ownerRevision && !owner.IsIncognito
                && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
            if (!IsCurrent() || _comicDiscussion is not null
                || ChatCharacterReferencePolicy.IsReferenceReview(text)
                || CharacterReferenceFileReview.CheckReferenceNumber(text) is not null
                || StoryboardStillComparison.Parse(composed) is { PreviewReference: true } or { PreviewAdoptedStart: true } or { PreviousRevision: true } or { ReferenceSlot: not null } or { AdoptInto: not null }
                || ChatCharacterReferencePolicy.TrySceneDirectionCopyFollowUp(text) is not null
                || ComicStoryChat.Parse(text) is not null
                || ChatCharacterReferencePolicy.Parse(text, route, ChatCharacterReferencePolicy.HasPin(owner),
                    ChatCharacterReferencePolicy.ReadTextStoryboard(owner).Active is not null).Action is not null
                || ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action is not null
                || ModalityIntent.Classify(text) is not null
                || PrintableHoleRevision.IsRemoveLatestBore(text)
                || PrintableHoleRevision.IsLatestBoreResizeIntent(text)
                || PrintableHoleRevision.IsLatestBoreMoveIntent(text)
                || PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text)
                || PrintableReferencePhrasing.IsClipRefitIntent(text)
                || PrintableReferencePhrasing.IsStandRefitIntent(text)
                || ChatPrintableRevisionPolicy.InspectFollowUp(owner, text).Target is not null) return false;

            request = new ChatMessage { Role = "user", Content = text, Route = RouterService.Label(route) };
            if (!IsCurrent()) return false;
            LastRoute = route;
            owner.Messages.Add(request);
        }

        // Do not invoke view events, run a provider, or await while holding
        // the conversation gate. The admitted row already belongs to owner.
        PublishDictationRow(new(owner, ownerId, ownerRevision, request, request));
        _ = StartDictatedTurnAsync(owner, ownerId, ownerRevision, request, text, route, ct);
        return true;
    }

    private async Task StartDictatedTurnAsync(Conversation owner, string ownerId, long ownerRevision, ChatMessage request, string text,
        RouteKind route, CancellationToken ct)
    {
        try
        {
            RouteRequest? forced;
            lock (_persistGate)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(owner, Conversation) || ConversationRevision != ownerRevision
                    || owner.Id != ownerId || owner.IsIncognito || IsBusy || GamingManager.Current.IsActive
                    || !ReferenceEquals(owner.Messages.LastOrDefault(), request) || request.Content != text) return;
                bool eligibleForForcedModelRoute = !owner.Messages.Any(message => !ChatCharacterReferencePolicy.IsLocalTurn(message)
                    && message.Attachments is { Count: > 0 });
                forced = eligibleForForcedModelRoute ? ModelRoutingClient.Current.TakeForcedNextChatRoute() : null;
            }
            await RunTurnAsync(route, oneShotSkillId: null, forcedModelRoute: forced, storyCancellation: ct,
                dictationOwner: owner, dictatedRequest: request, dictationOwnerId: ownerId,
                dictationRevision: ownerRevision, dictatedText: text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
