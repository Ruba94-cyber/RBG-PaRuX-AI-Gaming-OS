using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal async Task<bool> TrySaveStoredCharacterReferenceSwitchAsync(Conversation owner, ChatMessage marker,
        int index, long visit)
    {
        var gaming = GamingManager.Current;
        long imageLimit = CharacterImageLimit;
        if (IsBusy || _characterIntake || gaming.IsActive || !ReferenceEquals(owner, Conversation)
            || ConversationRevision != visit
            || ChatCharacterReferencePolicy.CaptureStoredReferenceSwitch(owner, marker, index, imageLimit) is not { } review)
            return false;
        ChatAttachment source = review.Selected.CopyAttachment();
        if (!IsManagedCharacterImage(source)) return false;

        using var lifetime = new CancellationTokenSource();
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        bool Current() => !lifetime.IsCancellationRequested && !gaming.IsActive && !IsBusy
            && ReferenceEquals(owner, Conversation) && ConversationRevision == visit && CharacterImageLimit == imageLimit
            && review.Matches(owner);

        _characterIntake = true;
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        try
        {
            if (!Current()) return false;
            using FileStream sourceLease = ChatCharacterReferencePolicy.OpenViewerPinSource(source, imageLimit);
            string digest = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(
                sourceLease, source, imageLimit, lifetime.Token);
            if (!string.Equals(digest, review.Selected.Digest, StringComparison.OrdinalIgnoreCase)
                || !Current() || !IsManagedCharacterImage(source)) return false;

            var pin = new ChatMessage
            {
                Role = "user", Content = ChatCharacterReferencePolicy.ReferencesCommandText, CharacterReferenceAction = ChatCharacterReferencePolicy.Pin,
                CharacterReferenceOwnerId = review.OwnerId, CharacterReferenceDigest = review.Selected.Digest,
                Attachments = review.Entries.Select(entry => entry.CopyAttachment()).ToList(),
                CharacterReferenceDigests = review.Entries.Select(entry => entry.Digest).ToList(), CharacterReferenceIndex = index
            };
            ConversationBranching.EnsureMessageId(pin);
            var notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceOwnerId = review.OwnerId,
                CharacterReferenceAction = ChatCharacterReferencePolicy.Notice,
                Content = T(FormattableString.Invariant($"Reference {index} is now active in this chat. The other references and their order are unchanged."),
                    FormattableString.Invariant($"Il riferimento {index} è ora attivo in questa chat. Gli altri riferimenti e il loro ordine non sono cambiati."))
            };
            bool localCheckpoint;
            lock (_persistGate)
            {
                if (!IsManagedCharacterImage(source) || !Current()) return false;
                localCheckpoint = owner.Messages.Exists(m => m.IsStreaming && m.TextGenerationId != null);
                owner.Messages.Add(pin);
                owner.Messages.Add(notice);
                bool saved = false;
                try { saved = HistoryStore.Save(owner, localCheckpoint); }
                finally
                {
                    if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(pin); }
                }
                if (!saved) return false;
            }

            bool Publishable() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
                && !lifetime.IsCancellationRequested && owner.Messages.Contains(pin) && owner.Messages.Contains(notice);
            if (Publishable())
            {
                try
                {
                    MessageAdded?.Invoke(pin);
                    if (Publishable()) MessageAdded?.Invoke(notice);
                    if (!localCheckpoint && Publishable()) ConversationPersisted?.Invoke();
                }
                catch (Exception) { } // View observers cannot undo a committed switch.
            }
            return true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        { return false; }
        finally
        {
            gaming.StateChanged -= RetireForGaming;
            ConversationChanged -= Retire;
            _characterIntake = false;
        }
    }

    internal static Conversation? ReadSavedPinForVideoInput(string id) =>
        HistoryStore.CaptureNamedStoryboardCheckpoint(id, readOnly: true)?.Conversation;

    internal async Task<bool> TryPinCharacterImageAsync(Conversation owner, ChatAttachment attachment, Func<bool> ownsView, bool append = false)
    {
        var gaming = GamingManager.Current;
        long visit = ConversationRevision;
        long imageLimit = CharacterImageLimit;
        if (IsBusy || _characterIntake || gaming.IsActive || !ReferenceEquals(owner, Conversation) || !ownsView()
            || ChatCharacterReferencePolicy.CaptureViewerPin(owner, attachment, imageLimit) is not { } review)
            return false;
        var addition = append ? ChatCharacterReferencePolicy.CaptureViewerAppend(owner, attachment, imageLimit) : null;
        if (append && (addition is null || addition.Viewer != review)) return false;
        ChatAttachment source = review.CopySource();
        ChatAttachment? primary = addition?.CopyPrimary();
        if (!IsManagedCharacterImage(source) || (primary is not null && !IsManagedCharacterImage(primary))) return false;

        using var lifetime = new CancellationTokenSource();
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        bool Current() => !lifetime.IsCancellationRequested && !gaming.IsActive && !IsBusy
            && ReferenceEquals(owner, Conversation) && ConversationRevision == visit && CharacterImageLimit == imageLimit && ownsView()
            && review == ChatCharacterReferencePolicy.CaptureViewerPin(owner, attachment, imageLimit)
            && (!append || addition == ChatCharacterReferencePolicy.CaptureViewerAppend(owner, attachment, imageLimit));

        _characterIntake = true;
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        try
        {
            if (!Current()) return false;
            using FileStream sourceLease = ChatCharacterReferencePolicy.OpenViewerPinSource(source, imageLimit);
            using FileStream? primaryLease = primary is null ? null
                : ChatCharacterReferencePolicy.OpenViewerPinSource(primary, imageLimit);
            string digest = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(
                sourceLease, source, imageLimit, lifetime.Token);
            if (!review.ConfirmsDigest(digest) || !Current() || !IsManagedCharacterImage(source)) return false;
            if (primary is not null && primaryLease is not null)
            {
                string primaryDigest = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(
                    primaryLease, primary, imageLimit, lifetime.Token);
                if (addition is null || !addition.ConfirmsDigests(primaryDigest, digest) || !Current()
                    || !IsManagedCharacterImage(source) || !IsManagedCharacterImage(primary)) return false;
            }

            var pin = new ChatMessage
            {
                Role = "user", Content = append ? ChatCharacterReferencePolicy.ReferencesCommandText : ChatCharacterReferencePolicy.PinCommandText,
                Attachments = primary is null ? [source] : [primary, source],
                CharacterReferenceOwnerId = review.OwnerId, CharacterReferenceAction = ChatCharacterReferencePolicy.Pin,
                CharacterReferenceDigest = addition?.PrimaryDigest ?? digest,
                CharacterReferenceIndex = append ? 1 : null,
                CharacterReferenceDigests = addition is null ? null : [addition.PrimaryDigest, digest]
            };
            ConversationBranching.EnsureMessageId(pin);
            var notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceOwnerId = review.OwnerId,
                CharacterReferenceAction = ChatCharacterReferencePolicy.Notice,
                Content = append
                    ? T("Second reference saved in this chat. The first remains active. Say Show character references to choose either.",
                        "Secondo riferimento salvato in questa chat. Il primo resta attivo. Scrivi Mostra i riferimenti del personaggio per scegliere l’uno o l’altro.")
                    : T("Character reference pinned for this chat. Say Edit the pinned character reference: followed by a change, or Animate the pinned character reference: followed by a movement.",
                    "Riferimento fissato per questa chat. Scrivi Modifica il riferimento fissato del personaggio: seguito dalla modifica, oppure Anima il riferimento fissato del personaggio: seguito dal movimento.")
            };
            bool localCheckpoint;
            lock (_persistGate)
            {
                if (!Current() || !IsManagedCharacterImage(source)
                    || (primary is not null && !IsManagedCharacterImage(primary))) return false;
                localCheckpoint = owner.Messages.Exists(m => m.IsStreaming && m.TextGenerationId != null);
                owner.Messages.Add(pin);
                owner.Messages.Add(notice);
                bool saved = false;
                try { saved = HistoryStore.Save(owner, localCheckpoint); }
                finally
                {
                    if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(pin); }
                }
                if (!saved) return false;
            }
            bool Publishable() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
                && !lifetime.IsCancellationRequested && ownsView() && owner.Messages.Contains(pin) && owner.Messages.Contains(notice);
            if (Publishable())
            {
                try
                {
                    MessageAdded?.Invoke(pin);
                    if (Publishable()) MessageAdded?.Invoke(notice);
                    if (!localCheckpoint && Publishable()) ConversationPersisted?.Invoke();
                }
                catch (Exception) { } // A view observer cannot undo the committed pin.
            }
            return true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        { return false; }
        finally
        {
            gaming.StateChanged -= RetireForGaming;
            ConversationChanged -= Retire;
            _characterIntake = false;
        }
    }
}
