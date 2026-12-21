using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private async Task RecoverStoryboardClipAsync(Conversation owner, long visit,
        ChatCharacterReferencePolicy.Storyboard board, int sceneNumber)
    {
        bool CurrentVisit() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit && !owner.IsIncognito;
        if (!CurrentVisit() || IsBusy || _characterIntake || GamingManager.Current.IsActive) return;
        var dispatch = ChatCharacterReferencePolicy.CaptureInterruptedStoryboardClip(owner, board, sceneNumber, CharacterImageLimit);
        if (dispatch?.Reply.MediaJobId is not { } jobId)
        {
            Status = T("No exact interrupted clip is available for this scene in the saved chat. Nothing was restarted.",
                "Nella chat salvata non c’è una clip interrotta verificabile per questa scena. Nessun lavoro è stato riavviato.");
            RaiseState();
            return;
        }
        WorkflowQueueIdentity? peer = PaRuXServerController.TryReadReviewedCoreIdentity();
        if (peer is null)
        {
            Status = T("The existing local Core cannot be verified. No clip was attached or restarted.",
                "Non è possibile verificare il Core locale già in esecuzione. Nessuna clip è stata allegata né riavviata.");
            RaiseState();
            return;
        }
        string? recordedModel = dispatch.Reply.ModelId;
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _cts = cts;
        IsBusy = true;
        Status = T("Checking the exact completed clip…", "Verifica della clip completata in corso…");
        bool OwnsVisit() => CurrentVisit() && ReferenceEquals(_cts, cts) && !cts.IsCancellationRequested
            && !GamingManager.Current.IsActive && PaRuXServerController.TryReadReviewedCoreIdentity() == peer
            && dispatch.Reply.MediaJobId == jobId && dispatch.Reply.ModelId == recordedModel
            && dispatch == ChatCharacterReferencePolicy.CaptureInterruptedStoryboardClip(owner, board, sceneNumber, CharacterImageLimit);
        void CancelForGaming(object? sender, EventArgs args)
        {
            if (GamingManager.Current.IsActive)
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        bool success = false;
        GamingManager.Current.StateChanged += CancelForGaming;
        try
        {
            RaiseState();
            if (!OwnsVisit()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
            ChatAttachment still = dispatch.Source.CopyStill();
            if (!IsManagedCharacterImage(still)) return;
            await using var heldStill = StoryNarrationWav.OpenOrdinaryWindowsStageRead(still.LocalPath);
            string startHash = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(
                heldStill, still, CharacterImageLimit, cts.Token).ConfigureAwait(false);
            if (!string.Equals(startHash, dispatch.Source.Digest, StringComparison.OrdinalIgnoreCase) || !OwnsVisit()) return;
            string note = T("Recovered the exact clip already completed by the local engine. No new video was generated.",
                "Recuperata la clip esatta già completata dal motore locale. Non è stato generato un nuovo video.");

            HistoryStore.TrackedStoryboardClipCommit? saved = null;
            // Do not start Core or attach through generic job polling. Only its completed durable receipt
            // and existing owned output can answer this request; missing/running/old Core remains unconfirmed.
            success = await StoryMediaClient.RecoverClipAsync(peer,
                new StoryClipRecoveryRequest(dispatch.Binding.ScopeId, jobId, dispatch.Binding.RevisionId, startHash),
                (clip, digest) =>
                {
                    lock (_persistGate)
                    {
                        if (!OwnsVisit()) return false;
                        saved = HistoryStore.SaveTrackedStoryboardClip(owner, checkpoint, board,
                            dispatch.RequestId, dispatch.ReplyId, jobId, CharacterImageLimit, clip, digest, note, OwnsVisit,
                            recovering: true);
                        return saved is not null;
                    }
                }, OwnsVisit, cts.Token).ConfigureAwait(false);
            if (!success || saved is null) return;
            lock (_persistGate)
            {
                if (!CurrentVisit() || PaRuXServerController.TryReadReviewedCoreIdentity() != peer
                    || dispatch.Reply.MediaJobId != jobId || dispatch.Reply.ModelId != recordedModel
                    || dispatch != ChatCharacterReferencePolicy.CaptureInterruptedStoryboardClip(owner, board, sceneNumber, CharacterImageLimit))
                    return;
                dispatch.Reply.CharacterReferenceDigest = saved.Reply.CharacterReferenceDigest;
                dispatch.Reply.IsStreaming = false;
                ChatMediaJobReconciler.ApplyCompleted(dispatch.Reply, saved.Reply.Attachments.Single(), jobId, note);
                owner.UpdatedUtc = saved.UpdatedUtc;
            }
            NotifyMediaChanged(dispatch.Reply);
            if (CurrentVisit()) ConversationPersisted?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException
            or ArgumentException or FormatException or NotSupportedException or InvalidOperationException or LocalAiException
            or System.Security.SecurityException) { }
        finally
        {
            GamingManager.Current.StateChanged -= CancelForGaming;
            lock (_persistGate)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    IsBusy = false;
                    Status = CurrentVisit() && !success && !cts.IsCancellationRequested
                        ? T("The exact completed clip could not be recovered. Nothing was attached or restarted.",
                            "Non è stato possibile recuperare la clip completata. Nessun risultato è stato allegato né riavviato.")
                        : null;
                }
            }
            cts.Dispose();
            RaiseState();
        }
    }

    private async Task RestoreMissingStoryboardCopyAsync(Conversation owner, long visit,
        ChatCharacterReferencePolicy.Storyboard board, int ordinal)
    {
        bool CurrentVisit() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit && !owner.IsIncognito;
        if (!CurrentVisit() || IsBusy || _characterIntake || GamingManager.Current.IsActive) return;
        long limit = CharacterImageLimit;
        string folder = AppPaths.GeneratedVideosDir;
        var exact = ChatCharacterReferencePolicy.CaptureCompletedStoryboardCopy(owner, board, ordinal, limit);
        bool Missing() => exact is not null && StoryMissingCopyPath.IsAbsentManagedWindowsLeaf(exact.Path, exact.AssetId, folder);
        if (exact is null || !Missing() || PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
        {
            Status = T("No exact missing copy can be restored. Nothing was changed or restarted.",
                "Nessuna copia mancante verificabile da ripristinare. Nulla è stato modificato né riavviato.");
            RaiseState();
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _cts = cts;
        IsBusy = true;
        Status = T("Restoring the same saved clip…", "Ripristino della stessa clip salvata…");
        bool OwnsReceipt() => CurrentVisit() && !cts.IsCancellationRequested && ReferenceEquals(_cts, cts)
            && !GamingManager.Current.IsActive && CharacterImageLimit == limit
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer
            && ChatCharacterReferencePolicy.CaptureCompletedStoryboardCopy(owner, board, ordinal, limit) == exact;
        bool Owns() => OwnsReceipt() && Missing();
        void Retire()
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        void RetireForGaming(object? sender, EventArgs args)
        {
            if (GamingManager.Current.IsActive) Retire();
        }
        bool success = false;
        ConversationChanged += Retire;
        GamingManager.Current.StateChanged += RetireForGaming;
        try
        {
            RaiseState();
            if (!Owns() || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || ChatCharacterReferencePolicy.CaptureCompletedStoryboardCopy(checkpoint.Conversation, board, ordinal, limit) != exact)
                return;
            var archivedStart = exact.Start.CopyStill();
            if (!IsManagedCharacterImage(archivedStart) || !Owns()) return;
            await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(archivedStart.LocalPath);
            string startHash = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(held, archivedStart, limit, cts.Token)
                .ConfigureAwait(false);
            if (!string.Equals(startHash, exact.Start.Digest, StringComparison.OrdinalIgnoreCase) || !Owns()) return;

            HistoryStore.TrackedStoryboardClipCommit? saved = null;
            success = await StoryMediaClient.RecoverClipAsync(peer, exact.Request,
                (copy, digest) =>
                {
                    lock (_persistGate)
                    {
                        if (!Owns()) return false;
                        saved = HistoryStore.SaveRestoredStoryboardCopy(owner, checkpoint, board, ordinal, limit, exact, copy, digest, Owns);
                        return saved is not null;
                    }
                }, Owns, cts.Token, restoreExact: new(exact.Size, exact.Digest)).ConfigureAwait(false);
            if (!success || saved is null) return;
            ChatMessage updated;
            lock (_persistGate)
            {
                if (!OwnsReceipt()) return;
                updated = owner.Messages.Single(row => row.MessageId == exact.ReplyId);
                updated.Attachments[0].Id = saved.Reply.Attachments[0].Id;
                updated.Attachments[0].LocalPath = saved.Reply.Attachments[0].LocalPath;
                owner.UpdatedUtc = saved.UpdatedUtc;
            }
            NotifyMediaChanged(updated);
            if (CurrentVisit()) ConversationPersisted?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException
            or ArgumentException or FormatException or NotSupportedException or InvalidOperationException or LocalAiException
            or System.Security.SecurityException) { }
        finally
        {
            ConversationChanged -= Retire;
            GamingManager.Current.StateChanged -= RetireForGaming;
            lock (_persistGate)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    IsBusy = false;
                    Status = CurrentVisit() && !cts.IsCancellationRequested
                        ? success ? T("The same clip bytes were restored to a new local copy. No generation started.",
                            "Gli stessi dati della clip sono stati ripristinati in una nuova copia locale. Nessuna generazione avviata.")
                        : T("The exact copy could not be restored. Nothing was attached or restarted.",
                            "Non è stato possibile ripristinare la copia esatta. Nessuna clip allegata né riavviata.")
                        : null;
                }
            }
            RaiseState();
        }
    }
}
