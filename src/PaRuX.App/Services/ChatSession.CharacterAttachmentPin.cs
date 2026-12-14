using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private async Task PinAttachedCharacterAsync(Conversation owner, string prompt, IReadOnlyList<ChatAttachment>? input)
    {
        var gaming = GamingManager.Current;
        long visit = ConversationRevision;
        long imageLimit = CharacterImageLimit;
        string ownerId = owner.Id;
        bool VisitCurrent() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !gaming.IsActive && !IsBusy;
        if (!VisitCurrent() || _characterIntake) return;
        if (!MaySetReference(owner, prompt))
        {
            RecordCharacterNotice(T("This chat already has a character reference. Use /character pin explicitly if you want to replace it.",
                "Questa chat ha già un riferimento per il personaggio. Se vuoi sostituirlo, usa esplicitamente /character pin."), error: true);
            return;
        }

        string InvalidSource() => IsNumberedAttachmentPin(prompt)
            ? T("Choose the number of a supported local image in this message's attachments.",
                "Indica il numero di un’immagine locale supportata tra gli allegati di questo messaggio.")
            : T("Attach exactly one supported local image to use as the character reference.",
                "Allega una sola immagine locale supportata da usare come riferimento del personaggio.");

        if (SelectPinAttachment(prompt, input) is not { } selected || SingleImage([selected], imageLimit) is not { } source)
        {
            RecordCharacterNotice(InvalidSource(), error: true);
            return;
        }
        ChatMessage? ReferenceEvent() => owner.Messages.LastOrDefault(m => m.Role == "user" && IsOwnedBy(owner, m)
            && m.CharacterReferenceAction is Pin or Clear);
        ChatMessage? marker = ReferenceEvent();
        string? markerId = marker?.MessageId, markerAction = marker?.CharacterReferenceAction, markerDigest = marker?.CharacterReferenceDigest;
        int? markerIndex = marker?.CharacterReferenceIndex;
        string[]? markerDigests = marker?.CharacterReferenceDigests?.ToArray();
        using var lifetime = new CancellationTokenSource();
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        bool Current() => !lifetime.IsCancellationRequested && VisitCurrent() && CharacterImageLimit == imageLimit
            && ReferenceEquals(marker, ReferenceEvent()) && marker?.MessageId == markerId
            && marker?.CharacterReferenceAction == markerAction && marker?.CharacterReferenceDigest == markerDigest
            && marker?.CharacterReferenceIndex == markerIndex
            && (markerDigests is null ? marker?.CharacterReferenceDigests is null
                : marker?.CharacterReferenceDigests?.SequenceEqual(markerDigests) == true)
            && ReferenceEquals(selected, SelectPinAttachment(prompt, input))
            && selected.Id == source.Id && selected.FileName == source.FileName && selected.LocalPath == source.LocalPath
            && selected.SizeBytes == source.SizeBytes && selected.MediaType == source.MediaType && selected.MediaJobId == source.MediaJobId;

        _characterIntake = true;
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        try
        {
            if (!Current()) return;
            if (!IsManagedCharacterImage(source))
            {
                if (Current()) RecordCharacterNotice(InvalidSource(), error: true);
                return;
            }
            string digest;
            try { digest = await CaptureDigestAsync(source, imageLimit, lifetime.Token); }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                if (Current()) RecordCharacterNotice(InvalidSource(), error: true);
                return;
            }

            var pin = new ChatMessage
            {
                Role = "user", Content = "/character pin", Attachments = [source],
                CharacterReferenceOwnerId = ownerId, CharacterReferenceAction = Pin, CharacterReferenceDigest = digest
            };
            ConversationBranching.EnsureMessageId(pin);
            ChatMessage NoticeRow(string content, bool error = false) => new()
            {
                Role = "assistant", CharacterReferenceOwnerId = ownerId, CharacterReferenceAction = Notice, Content = content, IsError = error
            };
            var notice = NoticeRow(T(
                "Character reference pinned for this chat. Use /character followed by a new scene, or ask to draw the same character. For an exact pinned edit, say Edit the pinned character reference: followed by the change. To animate the scene, use /character video followed by the movement. To animate the pinned image itself, say Animate the pinned character reference: followed by the movement. Say Show character references to review it or use /character clear to remove it.",
                "Riferimento fissato per questa chat. Usa /character seguito da una nuova scena, oppure chiedi di disegnare lo stesso personaggio. Per una modifica da questo riferimento esatto, scrivi Modifica il riferimento fissato del personaggio: seguito dalla modifica. Per animare la scena, usa /character video seguito dal movimento. Per animare direttamente l’immagine fissata, scrivi Anima il riferimento fissato del personaggio: seguito dal movimento. Scrivi Mostra i riferimenti del personaggio per rivederlo o usa /character clear per rimuoverlo."));

            bool saved = false, localCheckpoint;
            lock (_persistGate)
            {
                if (!Current() || !MaySetReference(owner, prompt) || !IsDigest(digest) || !IsManagedCharacterImage(source)
                    || !Current()) return;
                owner.Messages.Add(pin);
                owner.Messages.Add(notice);

                // Keep the ordinary title, project and sync handling of the former Persist path.
                string previousTitle = owner.Title;
                string? previousProject = owner.ProjectId;
                if (string.IsNullOrWhiteSpace(owner.ProjectId) && !string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId))
                    owner.ProjectId = ProjectWorkspaceSession.Current.ProjectId;
                if (owner.Title == "New chat" || string.IsNullOrWhiteSpace(owner.Title)) owner.Title = HistoryStore.DeriveTitle(owner);
                string stagedTitle = owner.Title;
                string? stagedProject = owner.ProjectId;
                localCheckpoint = owner.Messages.Any(m => m.IsStreaming && m.TextGenerationId != null);
                try { saved = HistoryStore.Save(owner, localCheckpoint); }
                finally
                {
                    if (!saved)
                    {
                        owner.Messages.Remove(notice);
                        owner.Messages.Remove(pin);
                        if (owner.Title == stagedTitle) owner.Title = previousTitle;
                        if (owner.ProjectId == stagedProject) owner.ProjectId = previousProject;
                    }
                }
            }

            if (!saved)
            {
                if (Current()) ShowPinFailure();
                return;
            }

            bool Publishable() => VisitCurrent() && !lifetime.IsCancellationRequested
                && ReferenceEquals(pin, ReferenceEvent()) && owner.Messages.Contains(notice);
            if (!Publishable()) return;
            try
            {
                MessageAdded?.Invoke(pin);
                if (Publishable()) MessageAdded?.Invoke(notice);
                if (!localCheckpoint && Publishable()) ConversationPersisted?.Invoke();
            }
            catch (Exception) { } // A view observer cannot undo the committed pin.

            void ShowPinFailure()
            {
                var error = NoticeRow(T("The character reference could not be saved. Nothing was changed.",
                    "Impossibile salvare il riferimento del personaggio. Nessuna modifica effettuata."), true);
                owner.Messages.Add(error);
                MessageAdded?.Invoke(error);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            gaming.StateChanged -= RetireForGaming;
            ConversationChanged -= Retire;
            _characterIntake = false;
        }
    }
}
