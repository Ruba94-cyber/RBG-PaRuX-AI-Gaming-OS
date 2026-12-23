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
                Role = "user", Content = ChatCharacterReferencePolicy.PinCommandText, Attachments = [source],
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

    private async Task PinAttachedCharacterSetAsync(Conversation owner, string prompt, IReadOnlyList<ChatAttachment>? input)
    {
        var gaming = GamingManager.Current;
        long visit = ConversationRevision;
        long limit = CharacterImageLimit;
        string ownerId = owner.Id;
        bool VisitCurrent() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !IsBusy && !gaming.IsActive;
        if (!VisitCurrent() || _characterIntake) return;
        if (HasPin(owner))
        {
            ShowNotice(T("Clear this chat's existing reference before pinning a set.",
                "Rimuovi il riferimento di questa chat prima di fissarne un gruppo."));
            return;
        }

        string InvalidSources() => T("Choose two or three distinct supported local image attachments in this message.",
            "Scegli due o tre immagini locali distinte e supportate tra gli allegati di questo messaggio.");
        if (CaptureIncomingReferenceSet(prompt, input, limit) is not { } review)
        {
            ShowNotice(InvalidSources());
            return;
        }
        ChatMessage? ReferenceEvent() => owner.Messages.LastOrDefault(m => m.Role == "user" && IsOwnedBy(owner, m)
            && m.CharacterReferenceAction is Pin or Clear);
        ChatMessage? observed = ReferenceEvent();
        string? observedId = observed?.MessageId;
        using var lifetime = new CancellationTokenSource();
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        bool Current() => VisitCurrent() && !lifetime.IsCancellationRequested && limit == CharacterImageLimit
            && !HasPin(owner) && ReferenceEquals(observed, ReferenceEvent()) && observed?.MessageId == observedId
            && review.Matches(prompt, input, limit);
        var sources = review.Entries.Select(entry => entry.Snapshot).ToList();
        var leases = new List<FileStream>(sources.Count);
        var digests = new List<string>(sources.Count);
        _characterIntake = true;
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        try
        {
            foreach (ChatAttachment source in sources)
            {
                if (!Current()) return;
                if (!IsManagedCharacterImage(source)) { ShowNotice(InvalidSources()); return; }
                if (!Current()) return;
                FileStream lease = OpenViewerPinSource(source, limit);
                leases.Add(lease);
                if (!Current()) return;
                digests.Add(await CaptureViewerPinDigestAsync(lease, source, limit, lifetime.Token));
            }
            if (!Current()) return;
            if (digests.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Count)
            {
                ShowNotice(InvalidSources());
                return;
            }
            var pin = new ChatMessage
            {
                Role = "user", Content = ChatCharacterReferencePolicy.ReferencesCommandText, Attachments = sources,
                CharacterReferenceOwnerId = ownerId, CharacterReferenceAction = Pin,
                CharacterReferenceDigest = digests[0], CharacterReferenceDigests = digests, CharacterReferenceIndex = 1
            };
            ConversationBranching.EnsureMessageId(pin);
            var notice = NoticeRow(T(
                FormattableString.Invariant($"Saved {sources.Count} references for this chat. Reference 1 is active; PaRuX uses one image at a time. Say Show character references to review the saved order, or Use character reference 2 to switch before creating a storyboard."),
                FormattableString.Invariant($"Salvati {sources.Count} riferimenti per questa chat. Il riferimento 1 è attivo: PaRuX usa un’immagine alla volta. Scrivi Mostra i riferimenti del personaggio per rivedere l’ordine salvato o Usa il riferimento 2 del personaggio per cambiarlo prima di creare uno storyboard.")));
            bool saved = false, localCheckpoint;
            lock (_persistGate)
            {
                if (!Current() || !sources.All(IsManagedCharacterImage) || !Current()) return;
                string previousTitle = owner.Title;
                string? previousProject = owner.ProjectId;
                owner.Messages.Add(pin);
                owner.Messages.Add(notice);
                if (string.IsNullOrWhiteSpace(owner.ProjectId) && !string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId))
                    owner.ProjectId = ProjectWorkspaceSession.Current.ProjectId;
                if (owner.Title == "New chat" || string.IsNullOrWhiteSpace(owner.Title)) owner.Title = HistoryStore.DeriveTitle(owner);
                string stagedTitle = owner.Title;
                string? stagedProject = owner.ProjectId;
                localCheckpoint = owner.Messages.Any(m => m.IsStreaming && m.TextGenerationId is not null);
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
                if (Current()) ShowNotice(T("The reference set could not be saved. No reference was changed.",
                    "Non è stato possibile salvare il gruppo di riferimenti. Nessun riferimento è cambiato."));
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
            catch (Exception) { } // A view observer cannot undo the committed set.
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            if (Current()) ShowNotice(InvalidSources());
        }
        finally
        {
            foreach (FileStream lease in leases) lease.Dispose();
            gaming.StateChanged -= RetireForGaming;
            ConversationChanged -= Retire;
            _characterIntake = false;
        }

        ChatMessage NoticeRow(string content, bool error = false) => new()
        {
            Role = "assistant", CharacterReferenceOwnerId = ownerId, CharacterReferenceAction = Notice, Content = content, IsError = error
        };
        void ShowNotice(string text)
        {
            var row = NoticeRow(text, error: true);
            lock (_persistGate)
            {
                if (!VisitCurrent()) return;
                owner.Messages.Add(row);
            }
            PublishWholeSceneEditRow(new(owner, ownerId, visit, row, null));
        }
    }
}
