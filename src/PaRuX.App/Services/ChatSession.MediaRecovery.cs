using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>Inline chat media jobs: tracked start, restart re-attach, cancellation and retry.
    /// Decisions live in <see cref="ChatMediaJobReconciler"/>; this file only does I/O.</summary>
    public sealed partial class ChatSession
    {
        private readonly Dictionary<ChatMessage, CancellationTokenSource> _mediaAttached = new();
        private readonly object _mediaGate = new();
        internal sealed record InlineMediaCancellation(
            Conversation Owner, ChatMessage Reply, CancellationTokenSource Source, bool Reattached);
        private InlineMediaCancellation? _trackedInlineMedia;

        private ChatMessage? _retryingMediaReply;

        private async Task<MediaAsset> RunTrackedMediaJobAsync(ChatMessage reply, string kind, bool chainVideoPending,
            MediaJobRequest request, IProgress<MediaJobStatus> progress, CancellationToken ct, Action? verifyBeforeCreate = null,
            Action<string>? captureJobId = null, bool firstPinnedVideoAttempt = false, Action? verifyBeforeTracking = null,
            WorkflowQueueIdentity? retainedVideoPeer = null, Action? retainedPostAttempted = null,
            Action<string>? retainedKnownNegative = null, Action<Action>? captureInitialDelivery = null)
        {
            Conversation owner = Conversation;
            long ownerVisit = ConversationRevision;
            var initialChainedImage = kind == "video" && chainVideoPending && retainedVideoPeer is null
                ? ChainedVideoImage.CaptureRetry(owner, reply, ownerVisit) : null;
            var initialPeer = initialChainedImage is not null ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
            CancellationTokenSource? source = _cts;
            string? initialAcceptedJob = null, initialNegative = null;
            bool initialTracked = false, initialPostAttempted = false;
            if (initialChainedImage is not null && initialPeer is null)
                reply.ChainedVideoImage = null;
            void RequireInitialImageVideo()
            {
                ct.ThrowIfCancellationRequested();
                if (source?.Token != ct || !ReferenceEquals(source, _cts) || !ReferenceEquals(owner, Conversation)
                    || ownerVisit != ConversationRevision || initialChainedImage != ChainedVideoImage.Capture(owner, reply, ownerVisit)
                    || GamingManager.Current.IsActive || (initialTracked
                        ? reply.MediaJobKind != "video" || reply.MediaJobState != ChatMediaJobReconciler.Running
                            || reply.MediaJobId != initialAcceptedJob
                        : ChainedVideoImage.CaptureRetry(owner, reply, ownerVisit) != initialChainedImage))
                    throw new LocalAiException(T("The initial image video visit changed.",
                        "La sessione video con l’immagine iniziale è cambiata."));
            }
            var binding = source != null && source.Token == ct
                && owner.Messages.Any(m => ReferenceEquals(m, reply))
                ? new InlineMediaCancellation(owner, reply, source, Reattached: false) : null;
            if (binding != null) Volatile.Write(ref _trackedInlineMedia, binding);
            try
            {
                Action? verifyCreate = verifyBeforeCreate;
                PinnedVideoGenerationRequest? numberedAccepted = null;
                if (firstPinnedVideoAttempt || reply.PinnedVideoGeneration is not null
                    || ChatCharacterReferencePolicy.HasPinnedVideoBinding(owner, reply))
                {
                    var reviewed = ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit);
                    var expected = reviewed is not null
                        ? ChatCharacterReferencePolicy.CapturePinnedVideoGeneration(reviewed, request) : null;
                    if (reviewed is null || expected is null || kind != "video" || chainVideoPending || binding is null
                        || (firstPinnedVideoAttempt ? reply.PinnedVideoGeneration is not null
                            : ChatCharacterReferencePolicy.ReadPinnedVideoGeneration(reviewed) != expected))
                        throw PinnedVideoParametersUnavailable();
                    bool numberedCheckpointSaved = false;
                    bool OwnsNumberedWrite() => !ct.IsCancellationRequested && ReferenceEquals(owner, Conversation)
                        && ownerVisit == ConversationRevision && ReferenceEquals(binding.Source, _cts)
                        && !GamingManager.Current.IsActive && reply.PinnedVideoGeneration == expected
                        && reviewed == ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit);
                    verifyCreate = () =>
                    {
                        verifyBeforeCreate?.Invoke();
                        ct.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(owner, Conversation) || !ReferenceEquals(binding.Source, _cts)
                            || reviewed != ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit)
                            || reply.PinnedVideoGeneration != expected
                            || ChatCharacterReferencePolicy.CapturePinnedVideoGeneration(reviewed, request) != expected)
                            throw PinnedVideoParametersUnavailable();
                        if (reviewed.ReferenceNumber is not null && (!OwnsNumberedWrite()
                            || numberedCheckpointSaved && (ReadSavedPinForVideoInput(owner.Id) is not { } exactSaved
                                || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(exactSaved, expected, CharacterImageLimit) is null)))
                            throw PinnedVideoParametersUnavailable();
                    };
                    lock (_persistGate)
                    {
                        verifyBeforeCreate?.Invoke();
                        ct.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(owner, Conversation) || !ReferenceEquals(binding.Source, _cts)
                            || reviewed != ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit))
                            throw PinnedVideoParametersUnavailable();
                        var savedPin = reviewed.ReferenceNumber is not null
                            ? HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) : null;
                        if (reviewed.ReferenceNumber is not null && savedPin is null)
                            throw PinnedVideoParametersUnavailable();
                        var previous = reply.PinnedVideoGeneration;
                        reply.PinnedVideoGeneration = expected;
                        bool saved = false;
                        try
                        {
                            verifyCreate();
                            ChatMediaJobReconciler.BeginStep(reply, kind, chainVideoPending);
                            if (savedPin is not null)
                            {
                                saved = HistoryStore.SaveNumberedPinnedVideoStart(owner, savedPin, expected, CharacterImageLimit,
                                    firstPinnedVideoAttempt, OwnsNumberedWrite);
                                numberedCheckpointSaved = saved;
                                if (saved) numberedAccepted = expected;
                            }
                            else
                            {
                                PrepareConversationAttribution(owner);
                                saved = HistoryStore.Save(owner, localCheckpoint: true);
                            }
                        }
                        finally { if (!saved) reply.PinnedVideoGeneration = previous; }
                        if (!saved) throw PinnedVideoParametersUnavailable();
                    }
                }
                else
                {
                    verifyBeforeTracking?.Invoke();
                    if (initialPeer is not null)
                    {
                        RequireInitialImageVideo();
                        initialTracked = true;
                    }
                    ChatMediaJobReconciler.BeginStep(reply, kind, chainVideoPending);
                    Persist();
                }
                var tracked = new Progress<MediaJobStatus>(job =>
                {
                    ChatMediaJobReconciler.ReportProgress(reply, job);
                    progress.Report(job);
                });
                void RecordAcceptedJob(string id)
                {
                    captureJobId?.Invoke(id);
                    if (initialPeer is not null) initialAcceptedJob = id;
                    if (numberedAccepted is { } exact)
                    {
                        lock (_persistGate)
                        {
                            bool Owns() => !ct.IsCancellationRequested && ReferenceEquals(owner, Conversation)
                                && ownerVisit == ConversationRevision && ReferenceEquals(binding!.Source, _cts)
                                && !GamingManager.Current.IsActive && reply.PinnedVideoGeneration == exact;
                            verifyCreate?.Invoke();
                            if (!Owns() || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
                                || HistoryStore.AdvanceNumberedPinnedVideo(owner, checkpoint, exact, id, CharacterImageLimit, Owns) is not { } accepted)
                                throw PinnedVideoParametersUnavailable();
                            ChatMediaJobReconciler.SetJobId(reply, id);
                            owner.UpdatedUtc = accepted.UpdatedUtc;
                        }
                    }
                    else
                    {
                        ChatMediaJobReconciler.SetJobId(reply, id);
                        Persist();
                    }
                }
                if (initialPeer is not null)
                {
                    void RequireReviewedInitial()
                    {
                        RequireInitialImageVideo();
                        verifyCreate?.Invoke();
                        if (PaRuXServerController.TryReadReviewedCoreIdentity() != initialPeer)
                            throw new LocalAiException(T("The reviewed local Core changed.", "Il Core locale verificato è cambiato."));
                    }
                    var result = await MediaJobClient.Current.RunRetainedImageVideoAsync(request, tracked, initialPeer,
                        RecordAcceptedJob, RequireReviewedInitial, () => initialPostAttempted = true, status =>
                        {
                            initialNegative = status;
                            if (initialAcceptedJob is { } id)
                                ChainedVideoImage.RecordInitialNegative(owner, reply, ownerVisit, id, status, ChainedPeer(initialPeer));
                        }, ct).ConfigureAwait(false);
                    RequireReviewedInitial();
                    captureInitialDelivery?.Invoke(RequireReviewedInitial);
                    return result;
                }
                return retainedVideoPeer is not null
                    ? await MediaJobClient.Current.RunRetainedImageVideoAsync(request, tracked, retainedVideoPeer,
                        RecordAcceptedJob, verifyCreate ?? throw new InvalidOperationException(),
                        retainedPostAttempted ?? throw new InvalidOperationException(),
                        retainedKnownNegative ?? throw new InvalidOperationException(), ct).ConfigureAwait(false)
                    : await MediaJobClient.Current.RunAsync(request, tracked, ct, RecordAcceptedJob,
                        verifyBeforeCreate: verifyCreate).ConfigureAwait(false);
            }
            catch (LocalAiException ex) when (reply.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender
                && string.IsNullOrEmpty(reply.MediaJobId)
                && ex is not (PinnedVideoParametersException or ScopedStoryboardRetryRetiredException))
            {
                throw new LocalAiException(T("The local engine could not start this video. Check that the scene and video have the same aspect ratio and that the selected model supports image-to-video. ",
                    "Il motore locale non ha potuto avviare questo video. Controlla che scena e video abbiano le stesse proporzioni e che il modello selezionato supporti la generazione da immagine. ") + ex.Message);
            }
            catch (Exception error)
            {
                if (initialChainedImage is not null && reply.ChainedVideoImage == initialChainedImage.Receipt)
                    reply.ChainedVideoImage = null;
                if (error is MediaJobClient.ReviewedImageVideoStopUnconfirmedException stop)
                    throw new LocalAiException(ReviewedStopMessage(stop));
                if (initialPostAttempted && initialNegative is null)
                    throw new LocalAiException(T("The first image video outcome is unconfirmed. This image retry was retired to prevent a duplicate job.",
                        "L’esito del primo video da immagine non è confermato. Il tentativo è stato disabilitato per evitare un lavoro duplicato."));
                throw;
            }
            finally
            {
                if (binding != null) Interlocked.CompareExchange(ref _trackedInlineMedia, null, binding);
            }
        }

        private sealed class PinnedVideoParametersException() : LocalAiException(
            T("The original video settings could not be verified and saved in this chat. No video was started. To use the current settings, request a new video.",
                "Non è stato possibile verificare e salvare in questa chat i parametri originali del video. Nessun video è stato avviato. Per usare le impostazioni attuali, chiedi un nuovo video."));

        private sealed class ScopedStoryboardRetryRetiredException() : LocalAiException(
            T("The storyboard scene, still or retry attempt changed. No new video was started.",
                "La scena, il fotogramma o il tentativo di ripetizione sono cambiati. Nessun nuovo video è stato avviato."));

        private static LocalAiException PinnedVideoParametersUnavailable() => new PinnedVideoParametersException();

        private static ChatAttachment SaveMediaAsset(MediaAsset asset, bool video, ChatMessage? trackedReply = null,
            Action? verifySource = null, Action<string>? captureOutputDigest = null,
            Action<ChatAttachment, string>? commitStoryboardClip = null, bool keepUnattachedStoryboardStage = false,
            byte[]? reviewedVideoBody = null)
        {
            AppSettings settings = SettingsStore.Current.Data;
            bool pinnedEdit = verifySource is not null && !video;
            string encoded = asset.Base64Data, mediaType = asset.MediaType;
            if (keepUnattachedStoryboardStage && (commitStoryboardClip is null || !OperatingSystem.IsWindows()))
                throw new IOException("A verified local storyboard stage is not available.");
            if (commitStoryboardClip is not null && (verifySource is null || !video
                || encoded is not { Length: > 0 }
                || encoded.Length > ((ChatCharacterReferencePolicy.MaximumStoryClipBytes + 2) / 3) * 4
                || !ChatCharacterReferencePolicy.IsVideoOutput(mediaType)))
                throw new LocalAiException("The tracked storyboard job returned no bounded video payload.");
            if (pinnedEdit && (encoded is not { Length: > 0 }
                || encoded.Length > ((ChatCharacterReferencePolicy.MaximumBytes + 2) / 3) * 4))
                throw new LocalAiException("The pinned image edit returned no bounded image payload.");
            if (reviewedVideoBody is not null && (!video || verifySource is null || reviewedVideoBody.LongLength is <= 0 or > ReviewedImageVideoWire.MaximumInlineBytes))
                throw new LocalAiException("The reviewed video body could not be verified.");
            byte[] bytes = reviewedVideoBody ?? (!string.IsNullOrEmpty(encoded)
                ? Convert.FromBase64String(encoded)
                : verifySource is null && !string.IsNullOrWhiteSpace(asset.FilePath) && File.Exists(asset.FilePath)
                    ? File.ReadAllBytes(asset.FilePath)
                    : throw new LocalAiException("The media job returned no readable file."));
            if (pinnedEdit && !ChatCharacterReferencePolicy.IsPinnedImageEditOutput(bytes, mediaType))
                throw new LocalAiException("The pinned image edit returned an unexpected image format.");
            string folder = verifySource is not null ? (video ? AppPaths.GeneratedVideosDir : AppPaths.GeneratedImagesDir) : video
                ? (string.IsNullOrWhiteSpace(settings.GeneratedVideosFolder) ? AppPaths.GeneratedVideosDir : settings.GeneratedVideosFolder)
                : (string.IsNullOrWhiteSpace(settings.GeneratedImagesFolder) ? AppPaths.GeneratedImagesDir : settings.GeneratedImagesFolder);
            string extension = video ? (mediaType == "video/webm" ? ".webm" : ".mp4")
                : (mediaType == "image/jpeg" ? ".jpg" : ".png");
            if (commitStoryboardClip is not null)
            {
                if (bytes.LongLength is < 12 or > ChatCharacterReferencePolicy.MaximumStoryClipBytes)
                    throw new IOException("The tracked storyboard video is outside the supported size.");
                if (keepUnattachedStoryboardStage)
                    StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
                else
                    for (DirectoryInfo? directory = new(Path.GetFullPath(folder)); directory is not null; directory = directory.Parent)
                        if (!directory.Exists || (directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                            throw new IOException("The managed storyboard output folder is not ordinary local storage.");
            }
            if (StorageQuotaService.IsManagedPath(folder)) StorageQuotaService.EnsureCapacity(bytes.LongLength);
            if (commitStoryboardClip is null) Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
            if (verifySource is null)
            {
                File.WriteAllBytes(path, bytes);
                if (captureOutputDigest is not null && bytes.LongLength <= ChatMediaRetryPlanner.MaximumRetainedVideoSourceBytes)
                    captureOutputDigest(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            }
            else
            {
                string partial = path + ".partial";
                bool ownsCopy = false;
                bool published = false;
                try
                {
                    verifySource();
                    if (keepUnattachedStoryboardStage)
                        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
                    using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownsCopy = true;
                        file.Write(bytes);
                        if (commitStoryboardClip is not null) file.Flush(flushToDisk: true);
                    }
                    verifySource();
                    // This existing file and its fixed parent must still be present and ordinary.
                    if (keepUnattachedStoryboardStage)
                        StoryNarrationWav.RequireOrdinaryWindowsStagePath(partial, directory: false);
                    File.Move(partial, path, overwrite: false);
                    published = true;
                    verifySource();
                    if (captureOutputDigest is not null)
                        captureOutputDigest(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
                    if (commitStoryboardClip is not null)
                    {
                        var clip = new ChatAttachment { FileName = asset.FileName, LocalPath = path,
                            MediaType = mediaType, SizeBytes = bytes.LongLength };
                        if (!ChatCharacterReferencePolicy.IsManagedSource(clip, folder, folder))
                            throw new IOException("The staged storyboard clip is no longer in the managed folder.");
                        using var lease = keepUnattachedStoryboardStage
                            ? StoryNarrationWav.OpenOrdinaryWindowsStageRead(path)
                            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                64 * 1024, FileOptions.SequentialScan);
                        byte[] digest = System.Security.Cryptography.SHA256.HashData(bytes);
                        if (lease.Length != bytes.LongLength
                            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(digest,
                                System.Security.Cryptography.SHA256.HashData(lease))
                            || lease.Length != bytes.LongLength)
                            throw new IOException("The staged storyboard clip bytes changed.");
                        verifySource();
                        commitStoryboardClip(clip, Convert.ToHexString(digest));
                    }
                }
                catch
                {
                    if (ownsCopy && !keepUnattachedStoryboardStage)
                    {
                        try { File.Delete(published ? path : partial); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    throw;
                }
            }
            if (trackedReply?.CharacterReferenceAction == ChatCharacterReferencePolicy.Render
                || (trackedReply?.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender
                    && trackedReply.CharacterStorySceneId != null))
                trackedReply.CharacterReferenceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            return new ChatAttachment { FileName = pinnedEdit ? Path.GetFileName(path) : asset.FileName,
                LocalPath = path, MediaType = mediaType, SizeBytes = bytes.LongLength };
        }

        private async Task SendPinnedCharacterEditAsync(Conversation owner, string prompt, IReadOnlyList<ChatAttachment>? input)
        {
            if (string.IsNullOrWhiteSpace(prompt) || input is { Count: > 0 })
            {
                RecordCharacterNotice(T("Say Edit the pinned character reference: followed by the change, without attachments.",
                    "Scrivi Modifica il riferimento fissato del personaggio: seguito dalla modifica, senza allegati."), error: true);
                return;
            }
            // Check the saved predecessor before any work starts. Persist keeps unsaved work as a
            // recovery copy; the open chat is then replaced by the saved one.
            if (ReferenceEquals(owner, Conversation) && !HistoryStore.IsCurrentForWrite(owner))
            {
                Persist();
                string changed = T("This chat changed after it was opened. No image edit was started; send it again after checking the saved chat.",
                    "Questa chat è cambiata dopo l’apertura. Nessuna modifica dell’immagine è stata avviata; controlla la chat salvata e invia di nuovo.");
                if (HistoryStore.Load(owner.Id) is not { } current)
                {
                    RecordStoryNotice(changed, error: true, persist: false);
                    return;
                }
                Conversation = current;
                ConversationChanged?.Invoke();
                RecordCharacterNotice(changed, error: true);
                return;
            }
            var pinned = ChatCharacterReferencePolicy.ChoosePinnedVideoReference(owner, CharacterImageLimit);
            if (pinned is null || !IsManagedCharacterImage(pinned.Image))
            {
                RecordCharacterNotice(T("Pin a supported local PNG, JPEG or WebP in this chat first. No image edit was started.",
                    "Fissa prima in questa chat un’immagine locale PNG, JPEG o WebP. Nessuna modifica dell’immagine è stata avviata."), error: true);
                return;
            }
            ConversationBranching.EnsureMessageId(pinned.Pin);
            var reviewed = ChatCharacterReferencePolicy.CapturePinnedImageEditInput(owner, prompt, CharacterImageLimit);
            if (reviewed is null || !ReferenceEquals(reviewed.Pin, pinned.Pin) || !ReferenceEquals(owner, Conversation))
            {
                RecordCharacterNotice(T("The selected reference cannot be verified. No image edit was started.",
                    "Non è possibile verificare il riferimento selezionato. Nessuna modifica dell’immagine è stata avviata."), error: true);
                return;
            }

            using var lifetime = new CancellationTokenSource();
            void Retire() { try { lifetime.Cancel(); } catch (ObjectDisposedException) { } }
            var gaming = GamingManager.Current;
            void OnGamingChanged(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
            ConversationChanged += Retire;
            gaming.StateChanged += OnGamingChanged;
            try
            {
                LastRoute = RouteKind.ImageEdit;
                AddCharacterMessage("user", ChatCharacterReferencePolicy.Edit, prompt, reviewed.CopySource(), reviewed.Digest,
                    storyLifecycleParentId: reviewed.PinId);
                if (lifetime.IsCancellationRequested || !ReferenceEquals(owner, Conversation)) return;
                await RunTurnAsync(RouteKind.ImageEdit, oneShotSkillId: null, forcedModelRoute: null,
                    lifetime.Token, pinnedImageEdit: reviewed);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                gaming.StateChanged -= OnGamingChanged;
                ConversationChanged -= Retire;
            }
        }

        private void RequirePinnedImageEdit(ChatCharacterReferencePolicy.PinnedImageEditInput? reviewed,
            ChatCharacterReferencePolicy.PinnedImageEditSnapshot? snapshot, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (reviewed is null || snapshot is null || reviewed != snapshot.Input
                || !ReferenceEquals(reviewed.Owner, Conversation) || GamingManager.Current.IsActive
                || snapshot != ChatCharacterReferencePolicy.CapturePinnedImageEdit(reviewed.Owner, snapshot.Reply, CharacterImageLimit))
                throw new LocalAiException(T("The pinned image edit no longer matches the selected reference in this chat.",
                    "La modifica non corrisponde più al riferimento fissato selezionato in questa chat."));
        }

        private async Task RunPinnedImageEditAsync(ChatCharacterReferencePolicy.PinnedImageEditInput reviewed,
            ChatCharacterReferencePolicy.PinnedImageEditSnapshot snapshot, CancellationToken ct)
        {
            ChatMessage reply = snapshot.Reply;
            string? actualJobId = null;
            void Require()
            {
                RequirePinnedImageEdit(reviewed, snapshot, ct);
                if (actualJobId is not null && (reply.MediaJobId != actualJobId || reply.MediaJobKind != "edit"
                    || !ChatMediaJobReconciler.NeedsReconcile(reply)))
                    throw new LocalAiException("The pinned image edit receipt changed.");
            }
            Require();
            ChatAttachment original = reviewed.CopySource();
            if (!IsManagedCharacterImage(original))
                throw new LocalAiException("The pinned source is no longer an ordinary managed image.");
            string source = await ChatCharacterReferencePolicy.ReadSourceAsync(original, reviewed.Digest, CharacterImageLimit, ct)
                .ConfigureAwait(false);
            Require();
            Status = T("Editing the pinned image locally…", "Modifica locale dell’immagine fissata in corso…");
            RaiseState();
            MediaAsset asset = await RunTrackedMediaJobAsync(reply, "edit", false, new MediaJobRequest
            {
                Type = "edit",
                Prompt = ChatCharacterReferencePolicy.RenderPrompt(reviewed.Prompt),
                SourceImageBase64 = source,
                Seed = -1
            }, new Progress<MediaJobStatus>(), ct, Require, captureJobId: id =>
            {
                Require();
                if (actualJobId is not null || !MediaJobReceiptPolicy.IsJobId(id))
                    throw new LocalAiException("The pinned image edit job receipt was not confirmed.");
                actualJobId = id;
            }).ConfigureAwait(false);
            Require();
            if (!MediaJobReceiptPolicy.IsJobId(actualJobId)
                || !IsManagedCharacterImage(original)
                || !string.Equals(await ChatCharacterReferencePolicy.CaptureDigestAsync(original, CharacterImageLimit, ct)
                    .ConfigureAwait(false), reviewed.Digest, StringComparison.OrdinalIgnoreCase))
                throw new LocalAiException("The pinned image or exact local job receipt could not be verified.");

            // This is a separate managed copy. Never fall back to a returned server path,
            // a configured synced folder, or an identifier synthesized by the Chat client.
            ChatAttachment? copy = null;
            try
            {
                string? verifiedDigest = null;
                Require();
                copy = SaveMediaAsset(asset, false, trackedReply: null, verifySource: Require,
                    captureOutputDigest: digest => verifiedDigest = digest);
                Require();
                string outputDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(copy, CharacterImageLimit, ct)
                    .ConfigureAwait(false);
                Require();
                if (verifiedDigest is null || outputDigest != verifiedDigest)
                    throw new LocalAiException("The saved image copy did not match the reviewed local result.");
                reply.CharacterReferenceDigest = outputDigest;
                ChatMediaJobReconciler.ApplyCompleted(reply, copy, actualJobId!, T(
                    "Edited the selected pinned image locally.",
                    "Modificata localmente l’immagine fissata selezionata."));
                copy = null; // History owns this new file.
            }
            finally
            {
                if (copy is not null)
                    try { File.Delete(copy.LocalPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private static string DescribeAsset(MediaAsset a, bool video, bool edited) =>
            video ? T("Generated locally · ", "Generato localmente · ") + a.Width + "×" + a.Height + " · " + a.DurationSeconds.ToString("0.0") + "s · "
                + a.Fps + " fps · " + a.Steps + " steps · seed " + a.Seed
            : (edited ? T("Edited locally · ", "Modificato localmente · ") : T("Generated locally · ", "Generato localmente · ")) + a.Width + "×" + a.Height + " · seed " + a.Seed;

        private void NotifyMediaChanged(ChatMessage message)
        {
            Action<ChatMessage>? upd = MessageUpdated;
            if (upd != null) upd(message);
            RaiseState();
        }

        /// <summary>Reconciles every persisted, still-"running" media reply of the open conversation with the server's
        /// job state. Safe to call repeatedly: a reply already being followed is skipped.</summary>
        public void ReconcileMediaJobs(ChatMessage? activeReply = null)
        {
            Conversation owner = Conversation;
            bool interrupted = false;
            foreach (ChatMessage m in owner.Messages.Where(ChatMediaJobReconciler.NeedsReconcile).ToList())
            {
                if (!ReferenceEquals(owner, Conversation)) break;
                if (ReferenceEquals(m, activeReply) || ReferenceEquals(m, _retryingMediaReply) || m.IsStreaming) continue;
                if (ChatCharacterReferencePolicy.TryMarkUnconfirmedStoryboardVideo(owner, m, T(
                    "The saved storyboard clip could not be verified after reopening this chat. No result was attached or restarted.",
                    "Non è stato possibile verificare il video salvato dello storyboard dopo la riapertura della chat. Nessun risultato è stato allegato né riavviato.")))
                {
                    interrupted = true;
                    NotifyMediaChanged(m);
                    continue;
                }
                if (!owner.IsIncognito && ChatCharacterReferencePolicy.IsOwnedBy(owner, m)
                    && ChatCharacterReferencePolicy.HasPinnedImageEditBinding(owner, m))
                {
                    ChatMediaJobReconciler.ApplyFailure(m, T(
                        "The pinned image edit cannot be verified after reopening. No result was attached or restarted.",
                        "Non è possibile verificare la modifica dell’immagine fissata dopo la riapertura. Nessun risultato è stato allegato né riavviato."));
                    interrupted = true;
                    NotifyMediaChanged(m);
                    continue;
                }
                if (!owner.IsIncognito && ChatCharacterReferencePolicy.IsOwnedBy(owner, m)
                    && ChatCharacterReferencePolicy.HasPinnedVideoBinding(owner, m))
                {
                    // Core's ordinary video status does not return the exact input
                    // receipt needed to re-adopt a pin-bound result after reopening.
                    ChatMediaJobReconciler.ApplyFailure(m, T(
                        "The pinned-image video could not be verified after reopening this chat. No result was attached or restarted.",
                        "Non è stato possibile verificare il video dall’immagine fissata dopo la riapertura di questa chat. Nessun risultato è stato allegato né riavviato."));
                    m.MediaProgressStage = ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage;
                    interrupted = true;
                    NotifyMediaChanged(m);
                    continue;
                }
                if (!ChatCharacterReferencePolicy.CanReattachPersistedMedia(owner, m)) continue;
                var cts = new CancellationTokenSource();
                lock (_mediaGate)
                {
                    if (_mediaAttached.ContainsKey(m)) { cts.Dispose(); continue; }
                    _mediaAttached[m] = cts;
                }
                _ = Task.Run(() => ReattachAsync(owner, m, cts));
            }
            if (interrupted) PersistConversation(owner, localCheckpoint: false);
        }

        internal InlineMediaCancellation? CaptureInlineMediaCancellation(Conversation owner, ChatMessage reply)
        {
            if (!ReferenceEquals(owner, Conversation) || !owner.Messages.Any(m => ReferenceEquals(m, reply))
                || !ChatMediaJobReconciler.Present(reply).ShowProgress) return null;
            lock (_mediaGate)
                if (_mediaAttached.TryGetValue(reply, out var attached))
                    return !attached.IsCancellationRequested ? new(owner, reply, attached, Reattached: true) : null;
            var active = Volatile.Read(ref _trackedInlineMedia);
            return active != null && ReferenceEquals(active.Owner, owner) && ReferenceEquals(active.Reply, reply)
                && ReferenceEquals(active.Source, _cts) && !active.Source.IsCancellationRequested ? active : null;
        }

        internal bool TryCancelInlineMedia(InlineMediaCancellation reviewed)
        {
            var current = CaptureInlineMediaCancellation(reviewed.Owner, reviewed.Reply);
            if (current is null || current.Reattached != reviewed.Reattached
                || !ReferenceEquals(current.Source, reviewed.Source)
                || (!reviewed.Reattached && !ReferenceEquals(current, reviewed))) return false;
            // Do not call global Cancel: it can stop a different turn or clear a story resume.
            try { reviewed.Source.Cancel(); return true; }
            catch (ObjectDisposedException) { return false; }
            catch (AggregateException) { return reviewed.Source.IsCancellationRequested; }
        }

        private async Task ReattachAsync(Conversation owner, ChatMessage m, CancellationTokenSource cts)
        {
            bool MayReattach() => m.MediaJobState != ChatMediaJobReconciler.StoryboardUnconfirmed
                && !ChatCharacterReferencePolicy.HasStoryboardVideoBinding(owner, m);
            try
            {
                if (!ChatCharacterReferencePolicy.CanReattachPersistedMedia(owner, m)) return;
                // Bounded wait for the server (it may still be starting after an app restart).
                MediaJobStatus? job = null;
                bool reachable = false;
                for (int attempt = 0; attempt < 6 && !cts.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        if (!MayReattach()) return;
                        await PaRuXServerController.Current.EnsureRunningAsync(null, cts.Token).ConfigureAwait(false);
                        if (!MayReattach()) return;
                        if (!string.IsNullOrEmpty(m.MediaJobId))
                            (job, reachable) = await MediaJobClient.Current.TryGetStatusAsync(m.MediaJobId!, cts.Token).ConfigureAwait(false);
                        else reachable = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log.Write("Media re-attach: server not ready: " + ex.Message); reachable = false; }
                    if (!MayReattach()) return;
                    if (reachable) break;
                    await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), cts.Token).ConfigureAwait(false);
                }

                if (!MayReattach()) return;
                string? expectedType = m.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender ? "video" : m.MediaJobKind;
                if (job != null && !string.IsNullOrEmpty(expectedType) && job.Type != expectedType)
                {
                    ChatMediaJobReconciler.ApplyFailure(m, T("The recovered job does not match this media request.",
                        "Il lavoro recuperato non corrisponde a questa richiesta multimediale."));
                    return;
                }
                ChatMediaReconcileAction action = ChatMediaJobReconciler.Reconcile(m, job, reachable);
                if (action == ChatMediaReconcileAction.Defer)
                {
                    // Honest: the job state is unknown, so say so and offer Retry rather than spin forever.
                    ChatMediaJobReconciler.ApplyFailure(m, "The local server could not be reached to resume this media job.");
                }
                else if (action == ChatMediaReconcileAction.Reattach)
                {
                    NotifyMediaChanged(m);
                    var progress = new Progress<MediaJobStatus>(j =>
                    {
                        if (!MayReattach()) return;
                        ChatMediaJobReconciler.ReportProgress(m, j);
                        NotifyMediaChanged(m);
                    });
                    if (!MayReattach()) return;
                    MediaAsset asset = await MediaJobClient.Current.AttachAsync(m.MediaJobId!, progress, cts.Token, expectedType: job!.Type).ConfigureAwait(false);
                    if (MayReattach()) FinishAttachedAsset(m, asset);
                }
                else if (action == ChatMediaReconcileAction.AttachAsset)
                {
                    if (MayReattach()) FinishAttachedAsset(m, job!.Asset!);
                }
            }
            catch (OperationCanceledException) { if (MayReattach()) ChatMediaJobReconciler.ApplyCancelled(m); }
            catch (LocalAiException ex) { if (MayReattach()) ChatMediaJobReconciler.ApplyFailure(m, ex.Message); }
            catch (Exception ex)
            {
                Log.Write("Media re-attach failed: " + ex);
                if (MayReattach()) ChatMediaJobReconciler.ApplyFailure(m, ex.Message);
            }
            finally
            {
                lock (_mediaGate) _mediaAttached.Remove(m);
                try { cts.Dispose(); } catch { }
                NotifyMediaChanged(m);
                Persist();
            }
        }

        private void FinishAttachedAsset(ChatMessage m, MediaAsset asset)
        {
            bool video = asset.MediaType != null && asset.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            if (m.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender
                && !ChatCharacterReferencePolicy.IsVideoOutput(asset.MediaType))
                throw new LocalAiException(T("The local engine did not return a video for this scene.",
                    "Il motore locale non ha restituito un video per questa scena."));
            string jobId = m.MediaJobId ?? Guid.NewGuid().ToString("N");
            if (m.Attachments.Any(a => a.MediaJobId == jobId)) { ChatMediaJobReconciler.ApplyCompleted(m, null!, jobId, m.Content); return; }
            ChatAttachment saved = SaveMediaAsset(asset, video, m);
            ChatMediaJobReconciler.ApplyCompleted(m, saved, jobId,
                DescribeAsset(asset, video, m.MediaJobKind is "edit" or "img2img"));
        }

        private void AttachReviewedChainedVideo(ChatMessage reply, MediaAsset video, Action verify)
        {
            lock (_persistGate)
            {
                verify();
                if (reply.MediaJobId is not { } exactId || !MediaJobReceiptPolicy.IsJobId(exactId)
                    || !ChatCharacterReferencePolicy.IsVideoOutput(video.MediaType))
                    throw new LocalAiException("The generated-image video did not return an exact video receipt.");
                var received = MediaJobClient.TakeReviewedImageVideoBody(video, exactId)
                    ?? throw new LocalAiException("The exact reviewed video body is not available.");
                var saved = SaveMediaAsset(video, true, reply, verify, reviewedVideoBody: received);
                ChatMediaJobReconciler.ApplyCompleted(reply, saved, exactId, DescribeAsset(video, true, false));
            }
        }

        private static string ReviewedStopMessage(MediaJobClient.ReviewedImageVideoStopUnconfirmedException stop) =>
            stop.Acknowledged
                ? T("Core acknowledged the stop request; the video's terminal state is unconfirmed.",
                    "Il Core ha ricevuto la richiesta di arresto; lo stato finale del video non è confermato.")
                : T("Core did not confirm the stop request; the video may still be active.",
                    "Il Core non ha confermato la richiesta di arresto; il video potrebbe essere ancora attivo.");

        private static ChainedVideoPeerEvidence ChainedPeer(WorkflowQueueIdentity peer) =>
            new(peer.ProcessId, peer.ProcessStartUtcTicks, peer.BootstrapUtcTicks,
                peer.Endpoint.AbsoluteUri, peer.ImagePath, peer.BootstrapPath);

        private void SaveChainedImageReceipt(Conversation owner, long visit, ChatMessage reply, ChatAttachment saved,
            string imageJobId, string originalSha256, long originalSize)
        {
            lock (_persistGate)
            {
                if (!ReferenceEquals(owner, Conversation) || visit != ConversationRevision || owner.IsIncognito
                    || ChatMediaRetryPlanner.FindOriginalRequest(owner.Messages, reply) is not { } predecessor)
                    return;
                ConversationBranching.EnsureMessageId(predecessor);
                ConversationBranching.EnsureMessageId(reply);
                var receipt = ChainedVideoImage.Issue(owner, reply, saved, imageJobId, visit, originalSha256, originalSize);
                if (receipt is null) return;
                PrepareConversationAttribution(owner);
                if (HistoryStore.Save(owner, localCheckpoint: true)
                    && ReferenceEquals(owner, Conversation) && visit == ConversationRevision)
                    reply.ChainedVideoImage = receipt;
            }
        }

        /// <summary>Retries a failed/cancelled (or half-finished chained) media reply as a new job on the same message.</summary>
        public async Task RetryMediaAsync(ChatMessage reply)
        {
            if (IsBusy) return;
            long visit = ConversationRevision;
            Conversation owner = Conversation;
            bool character = ChatCharacterReferencePolicy.IsLocalTurn(reply);
            bool pinsVideo = ChatCharacterReferencePolicy.HasPinnedVideoBinding(owner, reply);
            if (!ChatCharacterReferencePolicy.CanRecoverMedia(owner, reply)) return;
            var (characterPlan, characterSource, digest) = character
                ? ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, CharacterImageLimit) : default;
            ChatMediaRetryPlan? plan = character ? characterPlan : ChatMediaRetryPlanner.Plan(owner.Messages, reply);
            if (plan == null) return;
            bool scopedVideo = character && plan.RunVideo && reply.CharacterStoryScopeId is not null;
            var scopedRetry = scopedVideo
                ? ChatCharacterReferencePolicy.CaptureScopedStoryboardVideoRetry(owner, reply, CharacterImageLimit) : null;
            if (scopedVideo && (scopedRetry is null
                || !scopedRetry.Selection.MatchesSource(characterSource)
                || !string.Equals(digest, scopedRetry.Selection.Digest, StringComparison.OrdinalIgnoreCase)
                || plan.Prompt != ChatCharacterReferencePolicy.VideoPrompt(scopedRetry.Selection.Motion))) return;
            var pinnedSnapshot = pinsVideo ? ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit) : null;
            var reviewedVideo = pinnedSnapshot is not null ? ChatCharacterReferencePolicy.ReadPinnedVideoGeneration(pinnedSnapshot) : null;
            if (pinsVideo && reviewedVideo is null)
            {
                Status = PinnedVideoParametersUnavailable().Message;
                RaiseState();
                return;
            }

            var retainedPeer = plan.RequiresRetainedVideoSource ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
            var retainedImage = retainedPeer is not null ? ChainedVideoImage.CaptureRetry(owner, reply, visit, ChainedPeer(retainedPeer)) : null;
            if (plan.RequiresRetainedVideoSource && (retainedImage is null || retainedPeer is null))
            {
                Status = T("The original generated image or its reviewed local Core could not be verified. No video was restarted.",
                    "Impossibile verificare l’immagine generata originale o il Core locale verificato. Nessun video è stato riavviato.");
                RaiseState();
                return;
            }

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            reply.IsStreaming = false;
            _retryingMediaReply = reply;
            RaiseState();
            bool scopedTrackingBegan = false, scopedResultHandled = false;
            string? scopedAcceptedJob = null;
            bool retainedPostAttempted = false;
            string? retainedKnownNegative = null;
            bool retainedTrackingBegan = false;
            string? retainedAcceptedJobId = null;
            string? beforeRetainedState = reply.MediaJobState, beforeRetainedJobId = reply.MediaJobId;
            bool OwnsScopedOriginalVisit() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
                && ReferenceEquals(_cts, cts) && ReferenceEquals(_retryingMediaReply, reply);
            bool MayAttachScopedResult() => OwnsScopedOriginalVisit() && !cts.IsCancellationRequested
                && !GamingManager.Current.IsActive;
            void RequireRetainedRetry()
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!MayAttachScopedResult() || retainedImage is null || retainedPeer is null
                    || PaRuXServerController.TryReadReviewedCoreIdentity() != retainedPeer
                    || retainedImage != ChainedVideoImage.Capture(owner, reply, visit)
                    || (retainedTrackingBegan
                        ? reply.MediaJobKind != "video" || reply.MediaJobState != ChatMediaJobReconciler.Running
                            || reply.MediaJobId != retainedAcceptedJobId
                        : reply.MediaJobState != beforeRetainedState || reply.MediaJobId != beforeRetainedJobId))
                    throw new LocalAiException(T("The original image or the retry visit changed. No different video source was used.",
                        "L’immagine originale o la sessione del tentativo è cambiata. Non è stata usata un’altra immagine."));
            }

            void RequireScopedRetry(bool trackingStarted)
            {
                if (!scopedVideo) return;
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owner, Conversation) || ConversationRevision != visit
                    || !ReferenceEquals(_cts, cts) || !ReferenceEquals(_retryingMediaReply, reply)
                    || scopedRetry is null || !scopedRetry.Matches(owner, reply, CharacterImageLimit, trackingStarted))
                    throw new ScopedStoryboardRetryRetiredException();
            }
            void RequirePinnedRetryScope()
            {
                if (!pinsVideo) return;
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owner, Conversation)) throw new OperationCanceledException(cts.Token);
                if (pinnedSnapshot is null || pinnedSnapshot != ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit)
                    || reviewedVideo is null || ChatCharacterReferencePolicy.ReadPinnedVideoGeneration(pinnedSnapshot) != reviewedVideo
                    || pinnedSnapshot.ReferenceNumber is not null && (!MayAttachScopedResult()
                        || ReadSavedPinForVideoInput(owner.Id) is not { } saved
                        || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(saved, reviewedVideo, CharacterImageLimit) is null))
                    throw new LocalAiException(T("The selected character reference changed; the video was not adopted.",
                        "Il riferimento del personaggio selezionato è cambiato; il video non è stato adottato."));
            }
            void RequireExplicitRetryScope()
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owner, Conversation)) throw new OperationCanceledException(cts.Token);
                if (plan.ExplicitVideoRequest is not { } explicitRequest ||
                    !ReferenceEquals(explicitRequest, ChatMediaRetryPlanner.FindOriginalRequest(owner.Messages, reply)) ||
                    plan.ExplicitVideoStartImage is null ||
                    plan.ExplicitVideoStartImage != ChatMediaRetryPlanner.SelectExplicitVideoImage(explicitRequest))
                    throw new LocalAiException(T("The selected start image is no longer unambiguous. The video was not restarted.",
                        "L’immagine iniziale selezionata non è più univoca. Il video non è stato riavviato."));
            }
            try
            {
                RequirePinnedRetryScope();
                RequireScopedRetry(trackingStarted: false);
                string? sourceBase64 = null;
                if (character)
                {
                    if (pinnedSnapshot is not null)
                    {
                        characterSource = pinnedSnapshot.CopySource();
                        digest = pinnedSnapshot.Digest;
                    }
                    if (characterSource == null || !IsManagedCharacterImage(characterSource))
                        throw new LocalAiException(T("The original character reference is no longer available.",
                            "Il riferimento originale del personaggio non è più disponibile."));
                    try
                    {
                        sourceBase64 = await ChatCharacterReferencePolicy.ReadSourceAsync(characterSource, digest,
                            CharacterImageLimit, cts.Token, requireCompletePng: scopedRetry?.Selection.RequiresCompletePng == true)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        throw new LocalAiException(T("The original reference image changed or is unreadable. The job was not restarted.",
                            "L’immagine originale di riferimento è cambiata o illeggibile. Il lavoro non è stato riavviato."));
                    }
                    if (!ReferenceEquals(owner, Conversation))
                        throw new OperationCanceledException(cts.Token);
                }
                if (plan.RequiresRetainedVideoSource)
                {
                    try
                    {
                        sourceBase64 = await retainedImage!.ReadAsync(RequireRetainedRetry, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        throw new LocalAiException(T("The original generated image is missing, unreadable, or no longer unambiguous. The video was not restarted.",
                            "L'immagine originale generata manca, non è leggibile o non è più univoca. Il video non è stato riavviato."));
                    }
                }

                if (plan.ExplicitVideoRequest is not null)
                {
                    RequireExplicitRetryScope();
                    try
                    {
                        sourceBase64 = await ChatMediaRetryPlanner.ReadExplicitVideoImageAsync(plan.ExplicitVideoStartImage!, cts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException)
                    {
                        throw new LocalAiException(T("The selected start image cannot be read. The video was not restarted.",
                            "L’immagine iniziale selezionata non è leggibile. Il video non è stato riavviato."));
                    }
                    RequireExplicitRetryScope();
                }

                RequireScopedRetry(trackingStarted: false);
                AppSettings settings = SettingsStore.Current.Data;
                if (retainedPeer is null)
                    await PaRuXServerController.Current.EnsureRunningAsync(new Progress<string?>(s => { Status = s; RaiseState(); }), cts.Token).ConfigureAwait(false);
                else RequireRetainedRetry();
                RequireScopedRetry(trackingStarted: false);
                Status = null;

                if (plan.RunImage)
                {
                    MediaAsset image = await RunTrackedMediaJobAsync(reply, "image", plan.RunVideo,
                        new MediaJobRequest
                        {
                            Type = "image", Prompt = plan.Prompt, Seed = plan.Seed,
                            Width = settings.GeneratedImageWidth, Height = settings.GeneratedImageHeight
                        }, StatusProgress(reply), cts.Token).ConfigureAwait(false);
                    string? savedDigest = null;
                    string imageJobId = reply.MediaJobId ?? Guid.NewGuid().ToString("N");
                    var savedImage = SaveMediaAsset(image, false, captureOutputDigest: plan.RunVideo
                        && !string.IsNullOrEmpty(image.Base64Data) ? observedDigest => savedDigest = observedDigest : null);
                    ChatMediaJobReconciler.ApplyCompleted(reply, savedImage, imageJobId, DescribeAsset(image, false, false));
                    if (savedDigest is not null)
                        SaveChainedImageReceipt(owner, visit, reply, savedImage, imageJobId, savedDigest, savedImage.SizeBytes);
                    sourceBase64 = image.Base64Data;
                    Persist();
                }

                if (plan.RunVideo)
                {
                    if (character)
                    {
                        if (!ReferenceEquals(owner, Conversation)) throw new OperationCanceledException(cts.Token);
                        if (string.IsNullOrEmpty(sourceBase64))
                            throw new LocalAiException("The original scene image could not be verified.");
                    }
                    else if (retainedPeer is not null) RequireRetainedRetry();
                    else if (plan.ExplicitVideoRequest is not null) RequireExplicitRetryScope();
                    Action? initialDelivery = null;
                    MediaAsset video = await RunTrackedMediaJobAsync(reply, "video", plan.RunImage || ChatMediaJobReconciler.HasFinishedImage(reply),
                        new MediaJobRequest
                        {
                            Type = "video", Prompt = plan.Prompt, SourceImageBase64 = sourceBase64 ?? string.Empty,
                            StoryClip = character ? ChatCharacterReferencePolicy.CoreBinding(reply) : null,
                            Width = reviewedVideo?.Width ?? settings.GeneratedVideoWidth,
                            Height = reviewedVideo?.Height ?? settings.GeneratedVideoHeight,
                            DurationSeconds = reviewedVideo?.DurationSeconds ?? settings.GeneratedVideoDurationSeconds,
                            Fps = reviewedVideo?.Fps ?? settings.GeneratedVideoFps,
                            Steps = reviewedVideo?.Steps ?? settings.GeneratedVideoSteps, Seed = reviewedVideo?.Seed ?? plan.Seed
                        }, StatusProgress(reply), cts.Token, pinsVideo ? RequirePinnedRetryScope
                            : scopedVideo ? () => RequireScopedRetry(trackingStarted: true)
                            : retainedPeer is not null ? RequireRetainedRetry
                            : plan.ExplicitVideoRequest is not null ? RequireExplicitRetryScope : null,
                        captureJobId: scopedVideo ? id => scopedAcceptedJob = id
                            : retainedPeer is not null ? id => retainedAcceptedJobId = id : null,
                        verifyBeforeTracking: scopedVideo ? () =>
                        {
                            RequireScopedRetry(trackingStarted: false);
                            scopedTrackingBegan = true;
                        } : retainedPeer is not null ? () =>
                        {
                            RequireRetainedRetry();
                            retainedTrackingBegan = true;
                        } : null,
                        retainedVideoPeer: retainedPeer, retainedPostAttempted: retainedPeer is not null
                            ? () => retainedPostAttempted = true : null, retainedKnownNegative: retainedPeer is not null
                            ? outcome => retainedKnownNegative = outcome : null,
                        captureInitialDelivery: verify => initialDelivery = verify).ConfigureAwait(false);
                    if (retainedPeer is not null) RequireRetainedRetry();
                    if (scopedVideo)
                    {
                        scopedResultHandled = true;
                        if (scopedRetry is not null)
                            SaveScopedStoryboardRetryResult(owner, reply, scopedRetry, scopedAcceptedJob, video,
                                OwnsScopedOriginalVisit, MayAttachScopedResult);
                        return;
                    }
                    RequirePinnedRetryScope();
                    if (character && !ChatCharacterReferencePolicy.IsVideoOutput(video.MediaType))
                        throw new LocalAiException(T("The local engine did not return a video for this scene.",
                            "Il motore locale non ha restituito un video per questa scena."));
                    string? videoJobId = reply.MediaJobId;
                    if (pinsVideo && !MediaJobReceiptPolicy.IsJobId(videoJobId))
                        throw new LocalAiException(T("The local video receipt could not be verified.", "La ricevuta del video locale non è verificabile."));
                    if (pinnedSnapshot?.ReferenceNumber is not null)
                        SaveNumberedPinnedVideoResult(owner, reply, video, RequirePinnedRetryScope, MayAttachScopedResult);
                    else if (retainedPeer is not null) AttachReviewedChainedVideo(reply, video, RequireRetainedRetry);
                    else if (initialDelivery is not null) AttachReviewedChainedVideo(reply, video, initialDelivery);
                    else
                        ChatMediaJobReconciler.ApplyCompleted(reply,
                            SaveMediaAsset(video, true, reply, pinsVideo ? RequirePinnedRetryScope : null),
                            videoJobId ?? Guid.NewGuid().ToString("N"), DescribeAsset(video, true, false));
                }

                if (plan.RunEdit)
                {
                    string src;
                    if (character)
                    {
                        if (!ReferenceEquals(owner, Conversation)) throw new OperationCanceledException(cts.Token);
                        src = sourceBase64 ?? throw new LocalAiException("The character reference could not be verified.");
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(plan.SourceImagePath) || !File.Exists(plan.SourceImagePath))
                            throw new LocalAiException("The source image for this edit is no longer on disk.");
                        src = Convert.ToBase64String(await File.ReadAllBytesAsync(plan.SourceImagePath, cts.Token).ConfigureAwait(false));
                    }
                    double? strength = plan.EditType == "img2img" ? TryParseStrength(plan.Prompt) : null;
                    MediaAsset edited = await RunTrackedMediaJobAsync(reply, plan.EditType, false,
                        new MediaJobRequest
                        {
                            Type = plan.EditType, Prompt = plan.Prompt, SourceImageBase64 = src, Seed = plan.Seed, Strength = strength
                        }, StatusProgress(reply), cts.Token).ConfigureAwait(false);
                    ChatMediaJobReconciler.ApplyCompleted(reply, SaveMediaAsset(edited, false, reply),
                        reply.MediaJobId ?? Guid.NewGuid().ToString("N"), DescribeAsset(edited, false, true));
                }
            }
            catch (Exception ex) when (retainedPeer is not null)
            {
                bool unconfirmed = retainedPostAttempted && retainedKnownNegative is null;
                if ((unconfirmed || retainedKnownNegative == "cancelled" || cts.IsCancellationRequested)
                    && reply.ChainedVideoImage == retainedImage?.Receipt)
                    reply.ChainedVideoImage = null;
                if (OwnsScopedOriginalVisit())
                {
                    if (unconfirmed)
                    {
                        // A failed observation after POST is not proof of no accepted job.
                        // Retire this receipt and suppress Retry rather than creating a duplicate.
                        ChatMediaJobReconciler.ApplyFailure(reply, ex is MediaJobClient.ReviewedImageVideoStopUnconfirmedException stop
                            ? ReviewedStopMessage(stop) : T(
                                "The video start outcome is unconfirmed. This image retry was retired to prevent a duplicate job.",
                                "L’esito dell’avvio del video non è confermato. Il tentativo è stato disabilitato per evitare un lavoro duplicato."));
                        reply.MediaJobState = ChatMediaJobReconciler.RetainedImageVideoUnconfirmed;
                    }
                    else if (ex is OperationCanceledException) ChatMediaJobReconciler.ApplyCancelled(reply);
                    else
                    {
                        if (retainedKnownNegative == "failed" && retainedAcceptedJobId is not null)
                            ChainedVideoImage.RecordInitialNegative(owner, reply, visit, retainedAcceptedJobId, "failed", ChainedPeer(retainedPeer));
                        ChatMediaJobReconciler.ApplyFailure(reply, ex is LocalAiException
                            ? ex.Message : T("The exact image video retry failed.", "Il tentativo video con l’immagine esatta non è riuscito."));
                    }
                }
            }
            catch (OperationCanceledException) { ChatMediaJobReconciler.ApplyCancelled(reply); }
            catch (ScopedStoryboardRetryRetiredException ex)
            {
                // Refusal before tracking preserves the original terminal receipt. Only
                // settle the provisional, as-yet unaccepted reply still owned by this retry.
                if (scopedTrackingBegan && ReferenceEquals(_retryingMediaReply, reply)
                    && ReferenceEquals(_cts, cts) && owner.Messages.Contains(reply)
                    && reply.MediaJobId is null && reply.MediaJobState == ChatMediaJobReconciler.Running)
                    ChatMediaJobReconciler.ApplyFailure(reply, ex.Message);
            }
            catch (LocalAiException ex) { ChatMediaJobReconciler.ApplyFailure(reply, ex.Message); }
            catch (Exception ex)
            {
                Log.Write("Chat media retry failed: " + ex);
                ChatMediaJobReconciler.ApplyFailure(reply, ex.Message);
            }
            finally
            {
                _retryingMediaReply = null;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }
                if ((!scopedVideo && retainedPeer is null) || (ReferenceEquals(owner, Conversation) && ConversationRevision == visit))
                {
                    NotifyMediaChanged(reply);
                    if (pinnedSnapshot?.ReferenceNumber is not null)
                    {
                        if (reply.MediaJobState != ChatMediaJobReconciler.Completed)
                            reply.MediaProgressStage = ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage;
                    }
                    else if (!scopedResultHandled) Persist();
                }
            }
        }

        private void SaveNumberedPinnedVideoResult(Conversation owner, ChatMessage reply, MediaAsset asset,
            Action verifyCurrent, Func<bool> ownsVisit)
        {
            var expected = reply.PinnedVideoGeneration;
            if (expected is not { Version: 2, ReferenceNumber: int referenceNumber })
                throw PinnedVideoParametersUnavailable();
            string note = T(FormattableString.Invariant($"Used saved reference {referenceNumber} as the starting frame · "),
                FormattableString.Invariant($"Riferimento salvato {referenceNumber} usato come fotogramma iniziale · "))
                + DescribeAsset(asset, video: true, edited: false);
            string? job = reply.MediaJobId;
            bool Owns() => ownsVisit() && expected is { Version: 2 } && reply.PinnedVideoGeneration == expected
                && job == reply.MediaJobId && MediaJobReceiptPolicy.IsJobId(job);
            void Require()
            {
                verifyCurrent();
                if (!Owns() || ReadSavedPinForVideoInput(owner.Id) is not { } saved
                    || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(saved, expected!, CharacterImageLimit) is not { } confirmed
                    || confirmed.MediaJobState != ChatMediaJobReconciler.Running || confirmed.MediaJobId != job)
                    throw PinnedVideoParametersUnavailable();
            }
            HistoryStore.TrackedStoryboardClipCommit? completion = null;
            SaveMediaAsset(asset, true, verifySource: Require, commitStoryboardClip: (clip, _) =>
            {
                lock (_persistGate)
                {
                    Require();
                    if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
                        || (completion = HistoryStore.AdvanceNumberedPinnedVideo(owner, checkpoint, expected!, job!,
                            CharacterImageLimit, Owns, clip, note)) is null)
                        throw PinnedVideoParametersUnavailable();
                }
            }, keepUnattachedStoryboardStage: true);
            if (completion is null || !Owns()) return;
            ChatMediaJobReconciler.ApplyCompleted(reply, completion.Reply.Attachments.Single(), job!, note);
            owner.UpdatedUtc = completion.UpdatedUtc;
        }

        private void SaveScopedStoryboardRetryResult(Conversation owner, ChatMessage reply,
            ChatCharacterReferencePolicy.ScopedStoryboardVideoRetry retry, string? acceptedJobId, MediaAsset asset,
            Func<bool> ownsOriginalVisit, Func<bool> mayAttach)
        {
            void RequireExactAcceptedResult()
            {
                if (!mayAttach() || acceptedJobId is null
                    || !ReferenceEquals(retry.MatchAccepted(owner, acceptedJobId, CharacterImageLimit), reply))
                    throw new IOException("The accepted storyboard retry is no longer current.");
            }

            var note = T("Clip saved locally. Its storyboard receipt still needs verification.",
                "Clip salvata in locale. La ricevuta dello storyboard deve ancora essere verificata.");
            HistoryStore.TrackedStoryboardClipCommit? committed = null;
            try
            {
                RequireExactAcceptedResult();
                SaveMediaAsset(asset, true, verifySource: RequireExactAcceptedResult, commitStoryboardClip: (clip, digest) =>
                {
                    lock (_persistGate)
                    {
                        RequireExactAcceptedResult();
                        var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
                        if (checkpoint is null || (committed = HistoryStore.SaveAcceptedStoryboardRetryClip(
                                owner, checkpoint, retry, acceptedJobId!, CharacterImageLimit, clip, digest, note, mayAttach)) is null)
                            throw new IOException("The accepted storyboard retry could not be committed.");
                    }
                }, keepUnattachedStoryboardStage: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or FormatException or LocalAiException)
            {
                lock (_persistGate)
                {
                    if (ownsOriginalVisit() && owner.Messages.Contains(reply) && acceptedJobId is not null
                        && reply.MessageId == retry.Selection.ReplyId && reply.MediaJobId == acceptedJobId)
                        // Do not persist the full live conversation over the competing checkpoint
                        // that may have refused the CAS. Restart reconciliation preserves unconfirmed.
                        ChatCharacterReferencePolicy.TryMarkUnconfirmedStoryboardVideo(owner, reply, T(
                            "The video was not attached to this storyboard. It was not restarted.",
                            "Il video non è stato allegato a questo storyboard. Non è stato riavviato."));
                }
                return;
            }

            if (committed is null || acceptedJobId is null) return;
            lock (_persistGate)
            {
                // The SQLite projection is already durable; do not overwrite it with
                // a generic retry save or transfer it to a replacement visit.
                if (!ownsOriginalVisit()
                    || !ReferenceEquals(retry.MatchAccepted(owner, acceptedJobId, CharacterImageLimit), reply)) return;
                reply.CharacterReferenceDigest = committed.Reply.CharacterReferenceDigest;
                ChatMediaJobReconciler.ApplyCompleted(reply, committed.Reply.Attachments.Single(), acceptedJobId, note);
                owner.UpdatedUtc = committed.UpdatedUtc;
            }
        }

        private IProgress<MediaJobStatus> StatusProgress(ChatMessage reply) => new Progress<MediaJobStatus>(job =>
        {
            string eta = job.EtaSeconds.HasValue ? " · ETA ~" + job.EtaSeconds.Value + "s" : string.Empty;
            Status = job.Status == "completed" ? "Saving locally…" : job.Stage + " · " + job.ProgressPercent + "%" + eta;
            NotifyMediaChanged(reply);
        });
    }
}
