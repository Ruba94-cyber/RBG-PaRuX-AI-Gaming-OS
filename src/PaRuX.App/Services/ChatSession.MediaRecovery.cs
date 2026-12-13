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
        private ChatMessage? _retryingMediaReply;

        private async Task<MediaAsset> RunTrackedMediaJobAsync(ChatMessage reply, string kind, bool chainVideoPending,
            MediaJobRequest request, IProgress<MediaJobStatus> progress, CancellationToken ct, Action? verifyBeforeCreate = null)
        {
            ChatMediaJobReconciler.BeginStep(reply, kind, chainVideoPending);
            Persist();
            var tracked = new Progress<MediaJobStatus>(job =>
            {
                ChatMediaJobReconciler.ReportProgress(reply, job);
                progress.Report(job);
            });
            try
            {
                return await MediaJobClient.Current.RunAsync(request, tracked, ct, id =>
                {
                    ChatMediaJobReconciler.SetJobId(reply, id);
                    Persist();
                }, verifyBeforeCreate: verifyBeforeCreate).ConfigureAwait(false);
            }
            catch (LocalAiException ex) when (reply.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender
                && string.IsNullOrEmpty(reply.MediaJobId))
            {
                throw new LocalAiException(T("The local engine could not start this video. Check that the scene and video have the same aspect ratio and that the selected model supports image-to-video. ",
                    "Il motore locale non ha potuto avviare il video. Controlla che scena e video abbiano le stesse proporzioni e che il modello selezionato supporti la generazione da immagine. ") + ex.Message);
            }
        }

        private static ChatAttachment SaveMediaAsset(MediaAsset asset, bool video, ChatMessage? trackedReply = null,
            Action? verifyPinnedVideo = null)
        {
            AppSettings settings = SettingsStore.Current.Data;
            byte[] bytes = !string.IsNullOrEmpty(asset.Base64Data)
                ? Convert.FromBase64String(asset.Base64Data)
                : verifyPinnedVideo is null && !string.IsNullOrWhiteSpace(asset.FilePath) && File.Exists(asset.FilePath)
                    ? File.ReadAllBytes(asset.FilePath)
                    : throw new LocalAiException("The media job returned no readable file.");
            string folder = verifyPinnedVideo is not null ? AppPaths.GeneratedVideosDir : video
                ? (string.IsNullOrWhiteSpace(settings.GeneratedVideosFolder) ? AppPaths.GeneratedVideosDir : settings.GeneratedVideosFolder)
                : (string.IsNullOrWhiteSpace(settings.GeneratedImagesFolder) ? AppPaths.GeneratedImagesDir : settings.GeneratedImagesFolder);
            string extension = video ? (asset.MediaType == "video/webm" ? ".webm" : ".mp4")
                : (asset.MediaType == "image/jpeg" ? ".jpg" : ".png");
            if (StorageQuotaService.IsManagedPath(folder)) StorageQuotaService.EnsureCapacity(bytes.LongLength);
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
            if (verifyPinnedVideo is null) File.WriteAllBytes(path, bytes);
            else
            {
                string partial = path + ".partial";
                bool ownsCopy = false;
                bool published = false;
                try
                {
                    verifyPinnedVideo();
                    using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownsCopy = true;
                        file.Write(bytes);
                    }
                    verifyPinnedVideo();
                    File.Move(partial, path, overwrite: false);
                    published = true;
                    verifyPinnedVideo();
                }
                catch
                {
                    if (ownsCopy)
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
            return new ChatAttachment { FileName = asset.FileName, LocalPath = path, MediaType = asset.MediaType, SizeBytes = bytes.LongLength };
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
            bool pinnedInterrupted = false;
            foreach (ChatMessage m in owner.Messages.Where(ChatMediaJobReconciler.NeedsReconcile).ToList())
            {
                if (!ReferenceEquals(owner, Conversation)) break;
                if (ReferenceEquals(m, activeReply) || ReferenceEquals(m, _retryingMediaReply) || m.IsStreaming) continue;
                if (!owner.IsIncognito && ChatCharacterReferencePolicy.IsOwnedBy(owner, m)
                    && ChatCharacterReferencePolicy.HasPinnedVideoBinding(owner, m))
                {
                    // Core's ordinary video status does not return the exact input
                    // receipt needed to re-adopt a pin-bound result after reopening.
                    ChatMediaJobReconciler.ApplyFailure(m, T(
                        "The pinned-image video could not be verified after reopening this chat. No result was attached or restarted.",
                        "Non è stato possibile verificare il video dall’immagine fissata dopo la riapertura di questa chat. Nessun risultato è stato allegato né riavviato."));
                    m.MediaProgressStage = ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage;
                    pinnedInterrupted = true;
                    NotifyMediaChanged(m);
                    continue;
                }
                if (!ChatCharacterReferencePolicy.CanRecoverMedia(owner, m)) continue;
                var cts = new CancellationTokenSource();
                lock (_mediaGate)
                {
                    if (_mediaAttached.ContainsKey(m)) { cts.Dispose(); continue; }
                    _mediaAttached[m] = cts;
                }
                _ = Task.Run(() => ReattachAsync(owner, m, cts));
            }
            if (pinnedInterrupted) PersistConversation(owner, localCheckpoint: false);
        }

        public bool IsMediaReattached(ChatMessage m)
        {
            lock (_mediaGate) return _mediaAttached.ContainsKey(m);
        }

        /// <summary>Cancels the server job a re-attached reply is following.</summary>
        public void CancelMediaJob(ChatMessage m)
        {
            CancellationTokenSource? cts;
            lock (_mediaGate) _mediaAttached.TryGetValue(m, out cts);
            if (cts != null) { try { cts.Cancel(); } catch { } }
        }

        private async Task ReattachAsync(Conversation owner, ChatMessage m, CancellationTokenSource cts)
        {
            try
            {
                if (!ChatCharacterReferencePolicy.CanRecoverMedia(owner, m)) return;
                // Bounded wait for the server (it may still be starting after an app restart).
                MediaJobStatus? job = null;
                bool reachable = false;
                for (int attempt = 0; attempt < 6 && !cts.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        await PaRuXServerController.Current.EnsureRunningAsync(null, cts.Token).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(m.MediaJobId))
                            (job, reachable) = await MediaJobClient.Current.TryGetStatusAsync(m.MediaJobId!, cts.Token).ConfigureAwait(false);
                        else reachable = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log.Write("Media re-attach: server not ready: " + ex.Message); reachable = false; }
                    if (reachable) break;
                    await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), cts.Token).ConfigureAwait(false);
                }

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
                        ChatMediaJobReconciler.ReportProgress(m, j);
                        NotifyMediaChanged(m);
                    });
                    MediaAsset asset = await MediaJobClient.Current.AttachAsync(m.MediaJobId!, progress, cts.Token, expectedType: job!.Type).ConfigureAwait(false);
                    FinishAttachedAsset(m, asset);
                }
                else if (action == ChatMediaReconcileAction.AttachAsset)
                {
                    FinishAttachedAsset(m, job!.Asset!);
                }
            }
            catch (OperationCanceledException) { ChatMediaJobReconciler.ApplyCancelled(m); }
            catch (LocalAiException ex) { ChatMediaJobReconciler.ApplyFailure(m, ex.Message); }
            catch (Exception ex)
            {
                Log.Write("Media re-attach failed: " + ex);
                ChatMediaJobReconciler.ApplyFailure(m, ex.Message);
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

        /// <summary>Retries a failed/cancelled (or half-finished chained) media reply as a new job on the same message.</summary>
        public async Task RetryMediaAsync(ChatMessage reply)
        {
            if (IsBusy) return;
            Conversation owner = Conversation;
            bool character = ChatCharacterReferencePolicy.IsLocalTurn(reply);
            bool pinsVideo = ChatCharacterReferencePolicy.HasPinnedVideoBinding(owner, reply);
            if (!ChatCharacterReferencePolicy.CanRecoverMedia(owner, reply)) return;
            var (characterPlan, characterSource, digest) = character
                ? ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, CharacterImageLimit) : default;
            ChatMediaRetryPlan? plan = character ? characterPlan : ChatMediaRetryPlanner.Plan(owner.Messages, reply);
            if (plan == null) return;
            var pinnedSnapshot = pinsVideo ? ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit) : null;

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            reply.IsStreaming = false;
            _retryingMediaReply = reply;
            RaiseState();
            void RequirePinnedRetryScope()
            {
                if (!pinsVideo) return;
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owner, Conversation)) throw new OperationCanceledException(cts.Token);
                if (pinnedSnapshot is null || pinnedSnapshot != ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, CharacterImageLimit))
                    throw new LocalAiException(T("The selected character reference changed; the video was not adopted.",
                        "Il riferimento del personaggio selezionato è cambiato; il video non è stato adottato."));
            }
            try
            {
                RequirePinnedRetryScope();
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
                            CharacterImageLimit, cts.Token).ConfigureAwait(false);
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
                        sourceBase64 = await ChatMediaRetryPlanner.ReadRetainedVideoSourceAsync(plan, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        throw new LocalAiException(T("The original generated image is missing, unreadable, or no longer unambiguous. The video was not restarted.",
                            "L'immagine originale generata manca, non è leggibile o non è più univoca. Il video non è stato riavviato."));
                    }
                }

                AppSettings settings = SettingsStore.Current.Data;
                await PaRuXServerController.Current.EnsureRunningAsync(new Progress<string?>(s => { Status = s; RaiseState(); }), cts.Token).ConfigureAwait(false);
                Status = null;

                if (plan.RunImage)
                {
                    MediaAsset image = await RunTrackedMediaJobAsync(reply, "image", plan.RunVideo,
                        new MediaJobRequest
                        {
                            Type = "image", Prompt = plan.Prompt, Seed = plan.Seed,
                            Width = settings.GeneratedImageWidth, Height = settings.GeneratedImageHeight
                        }, StatusProgress(reply), cts.Token).ConfigureAwait(false);
                    ChatMediaJobReconciler.ApplyCompleted(reply, SaveMediaAsset(image, false),
                        reply.MediaJobId ?? Guid.NewGuid().ToString("N"), DescribeAsset(image, false, false));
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
                    else if (string.IsNullOrEmpty(sourceBase64) && !string.IsNullOrWhiteSpace(plan.SourceImagePath) && File.Exists(plan.SourceImagePath))
                        sourceBase64 = Convert.ToBase64String(await File.ReadAllBytesAsync(plan.SourceImagePath, cts.Token).ConfigureAwait(false));
                    MediaAsset video = await RunTrackedMediaJobAsync(reply, "video", plan.RunImage || ChatMediaJobReconciler.HasFinishedImage(reply),
                        new MediaJobRequest
                        {
                            Type = "video", Prompt = plan.Prompt, SourceImageBase64 = sourceBase64 ?? string.Empty,
                            StoryClip = character ? ChatCharacterReferencePolicy.CoreBinding(reply) : null,
                            Width = settings.GeneratedVideoWidth, Height = settings.GeneratedVideoHeight,
                            DurationSeconds = settings.GeneratedVideoDurationSeconds,
                            Fps = settings.GeneratedVideoFps, Steps = settings.GeneratedVideoSteps, Seed = plan.Seed
                        }, StatusProgress(reply), cts.Token, pinsVideo ? RequirePinnedRetryScope : null).ConfigureAwait(false);
                    RequirePinnedRetryScope();
                    if (character && !ChatCharacterReferencePolicy.IsVideoOutput(video.MediaType))
                        throw new LocalAiException(T("The local engine did not return a video for this scene.",
                            "Il motore locale non ha restituito un video per questa scena."));
                    string? videoJobId = reply.MediaJobId;
                    if (pinsVideo && !MediaJobReceiptPolicy.IsJobId(videoJobId))
                        throw new LocalAiException(T("The local video receipt could not be verified.", "La ricevuta del video locale non è verificabile."));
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
            catch (OperationCanceledException) { ChatMediaJobReconciler.ApplyCancelled(reply); }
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
                NotifyMediaChanged(reply);
                Persist();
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
