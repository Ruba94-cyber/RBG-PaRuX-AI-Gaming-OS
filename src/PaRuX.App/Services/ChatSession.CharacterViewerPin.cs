using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal async Task<bool> TryPinCharacterImageAsync(Conversation owner, ChatAttachment attachment, Func<bool> ownsView)
    {
        var gaming = GamingManager.Current;
        if (IsBusy || _characterIntake || gaming.IsActive || !ReferenceEquals(owner, Conversation) || !ownsView()
            || ChatCharacterReferencePolicy.CaptureViewerPin(owner, attachment, CharacterImageLimit) is not { } review)
            return false;
        ChatAttachment source = review.CopySource();
        if (!IsManagedCharacterImage(source)) return false;

        using var lifetime = new CancellationTokenSource();
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        bool Current() => !lifetime.IsCancellationRequested && !gaming.IsActive && !IsBusy
            && ReferenceEquals(owner, Conversation) && ownsView()
            && review == ChatCharacterReferencePolicy.CaptureViewerPin(owner, attachment, CharacterImageLimit);

        _characterIntake = true;
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        try
        {
            if (!Current()) return false;
            string digest = await ChatCharacterReferencePolicy.CaptureDigestAsync(source, CharacterImageLimit, lifetime.Token);
            if (!review.ConfirmsDigest(digest) || !Current() || !IsManagedCharacterImage(source)) return false;

            var pin = new ChatMessage
            {
                Role = "user", Content = "/character pin", Attachments = [source],
                CharacterReferenceOwnerId = review.OwnerId, CharacterReferenceAction = ChatCharacterReferencePolicy.Pin,
                CharacterReferenceDigest = digest
            };
            ConversationBranching.EnsureMessageId(pin);
            var notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceOwnerId = review.OwnerId,
                CharacterReferenceAction = ChatCharacterReferencePolicy.Notice,
                Content = T("Character reference pinned for this chat. Say Edit the pinned character reference: followed by a change, or Animate the pinned character reference: followed by a movement.",
                    "Riferimento fissato per questa chat. Scrivi Modifica il riferimento fissato del personaggio: seguito dalla modifica, oppure Anima il riferimento fissato del personaggio: seguito dal movimento.")
            };
            lock (_persistGate)
            {
                if (!Current()) return false;
                owner.Messages.Add(pin);
                owner.Messages.Add(notice);
                bool saved = false;
                try { saved = HistoryStore.Save(owner); }
                finally
                {
                    if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(pin); }
                }
                if (!saved) return false;
            }
            if (ReferenceEquals(owner, Conversation))
            {
                try { MessageAdded?.Invoke(pin); MessageAdded?.Invoke(notice); ConversationPersisted?.Invoke(); }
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
