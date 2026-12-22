using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal async Task<bool> SaveReviewedStoryboardStillAdoptionAsync(Conversation owner,
        HistoryStore.NamedStoryboardCheckpoint checkpoint, StoryboardStillComparison.Selection selection,
        ChatCharacterReferencePolicy.SceneStillAdoption reviewed, StoryboardStillComparison.Pair shown, long limit,
        Func<bool> ownsReview, CancellationToken token, StoryboardStillComparison.AdoptionBatch? batch = null)
    {
        string ownerId = owner.Id;
        long visit = ConversationRevision;
        if ((batch is null) != (selection.AdoptTargets is null)) return false;
        bool Current() => ownsReview() && !token.IsCancellationRequested && ReferenceEquals(Conversation, owner)
            && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive
            && StoryboardStillComparison.CaptureAdoption(owner, selection, limit) == reviewed
            && StoryboardStillComparison.Capture(owner, selection, limit) == shown
            && (batch is null || StoryboardStillComparison.MatchesAdoptionBatch(owner, selection, limit, batch))
            && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint);
        if (!Current() || HistoryStore.ReadStoryRenderResume(owner, readOnly: true) is not null
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = shown.First.Path },
                AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir)) return false;

        // Keep the separately verified current source held throughout the durable
        // association. This is not a new still, job receipt, or duplicate asset.
        await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(shown.First.Path);
        if (await StoryboardStillComparison.ReadVerifiedStreamAsync(shown.First, held, token) is not { } png
            || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(png, ChatCharacterReferencePolicy.MaximumBytes, token)
            || !Current()) return false;
        ChatMessage Marker(ChatCharacterReferencePolicy.SceneStillAdoption review, int ordinal) => new()
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            Content = T($"Scene {ordinal} now uses the saved image from scene {selection.Second} as its video start. Nothing was generated.",
                $"La scena {ordinal} ora usa l’immagine salvata della scena {selection.Second} come inizio del video. Non è stato generato nulla."),
            CharacterReferenceAction = ChatCharacterReferencePolicy.StorySceneStillAdoption,
            CharacterReferenceOwnerId = review.OwnerId, CharacterReferenceDigest = review.PinDigest,
            CharacterReferenceIndex = review.PinIndex, CharacterStoryScopeId = review.Scope,
            CharacterStoryLifecycleParentId = review.Activation ?? review.Scope,
            CharacterStoryStillAdoptionPinId = review.PinId, CharacterStorySceneId = review.Target.RevisionId,
            CharacterStoryStillParentRevisionId = review.Source.RevisionId, CharacterStoryStillReuseReceipt = review.Anchor
        };
        if (batch is null)
        {
            var marker = Marker(reviewed, selection.AdoptInto!.Value);
            lock (_persistGate)
            {
                if (!Current() || HistoryStore.SaveStoryboardStillAdoption(owner, checkpoint, selection, reviewed,
                    limit, marker, Current) is not { } updated) return false;
                owner.Messages.Add(marker);
                owner.UpdatedUtc = updated;
            }
            MessageAdded?.Invoke(marker);
            return true;
        }

        if (ChatCharacterReferencePolicy.StorySceneOrder.Read(batch.Ordinals) is not { } order
            || order.Ordinals.Count != batch.Choices.Count) return false;
        ChatMessage[] rows = batch.Choices.Select((choice, index) => Marker(choice, order.Ordinals[index])).ToArray();
        lock (_persistGate)
        {
            if (!Current() || HistoryStore.SaveStoryboardStillAdoptionBatch(owner, checkpoint, selection, batch,
                limit, rows, Current) is not { } updated) return false;
            owner.Messages.AddRange(rows);
            owner.UpdatedUtc = updated;
        }
        ChatMessage? previous = null;
        foreach (ChatMessage row in rows)
        {
            if (!ReferenceEquals(owner, Conversation) || owner.Id != ownerId || ConversationRevision != visit) break;
            PublishWholeSceneEditRow(new(owner, ownerId, visit, row, previous));
            previous = row;
        }
        return true;
    }

    internal bool CanEditChatMedia(Conversation owner, ChatAttachment source, string? selectedPath = null) =>
        !IsBusy && !owner.IsIncognito && ReferenceEquals(owner, Conversation)
        && (selectedPath == null || string.Equals(source.LocalPath, selectedPath, StringComparison.Ordinal))
        && owner.Messages.Any(message => message.Attachments?.Any(attachment => ReferenceEquals(attachment, source)) == true);

    internal sealed record PreparedChatVideoStart(Conversation Owner, long Visit,
        HistoryStore.NamedStoryboardCheckpoint Checkpoint, ChatVideoStartHandoff.Reviewed Reviewed);

    internal async Task<PreparedChatVideoStart?> PrepareChatVideoStartAsync(Conversation owner, ChatAttachment image,
        Func<bool> ownsView, CancellationToken ct)
    {
        long visit = ConversationRevision;
        bool Current() => !ct.IsCancellationRequested && ownsView() && CurrentVideoStartOwner(owner, visit);
        if (!Current() || IsBusy || _characterIntake
            || ChatVideoStartHandoff.Capture(owner, image) is not { } choice
            || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
            || !Current() || !MatchesVideoStartCustody(owner, choice, checkpoint)) return null;
        try
        {
            if (!CharacterReferenceFileReview.IsOrdinaryManagedReference(choice.Copy(), AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir)
                || !Current()) return null;
            await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(choice.Path);
            if (await ChatVideoStartHandoff.ReadAsync(choice, held, Current, ct) is not { } reviewed
                || !Current() || !MatchesVideoStartCustody(owner, choice, checkpoint)) return null;
            var prepared = new PreparedChatVideoStart(owner, visit, checkpoint, reviewed);
            return Current() && OwnsChatVideoStart(prepared) ? prepared : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    internal bool IsChatVideoStartVisitCurrent(PreparedChatVideoStart source) => CurrentVideoStartOwner(source.Owner, source.Visit);

    internal bool OwnsChatVideoStart(PreparedChatVideoStart source) =>
        CurrentVideoStartOwner(source.Owner, source.Visit)
        && MatchesVideoStartCustody(source.Owner, source.Reviewed.Selection, source.Checkpoint)
        && HistoryStore.CaptureNamedStoryboardCheckpoint(source.Owner.Id, readOnly: true)?.Identity == source.Checkpoint.Identity
        && CurrentVideoStartOwner(source.Owner, source.Visit);

    internal async Task<byte[]> ReadPreparedChatVideoStartAsync(PreparedChatVideoStart source, CancellationToken ct)
    {
        bool Owns() => !ct.IsCancellationRequested && CurrentVideoStartOwner(source.Owner, source.Visit);
        if (!Owns() || !OwnsChatVideoStart(source)
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(source.Reviewed.Selection.Copy(),
                AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir))
            throw new InvalidDataException("The saved Chat start image is no longer available.");
        await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(source.Reviewed.Selection.Path);
        if (await ChatVideoStartHandoff.ReadBytesAsync(source.Reviewed.Selection, held, Owns, ct).ConfigureAwait(false) is not { } exact
            || !OwnsChatVideoStart(source) || !Owns())
            throw new InvalidDataException("The saved Chat start image is no longer current.");
        // The existing Create Generate path compares these bounded held bytes
        // with the reviewed digest before prompt enhancement or submission.
        return exact.Bytes;
    }

    private bool CurrentVideoStartOwner(Conversation owner, long visit) => ReferenceEquals(owner, Conversation)
        && ConversationRevision == visit && !owner.IsIncognito && !GamingManager.Current.IsActive;

    private static bool MatchesVideoStartCustody(Conversation owner, ChatVideoStartHandoff.Selection choice,
        HistoryStore.NamedStoryboardCheckpoint checkpoint) =>
        HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
        && ChatVideoStartHandoff.Matches(owner, choice) && ChatVideoStartHandoff.Matches(checkpoint.Conversation, choice);

    internal Task<bool> SaveImageCropAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, ChatImageCropBounds area, bool regionEdit = false, bool requireGamingIdle = false,
        CancellationToken ct = default) => SaveChatImageCopyAsync(
            owner, source, selectedPath, png, regionEdit ? "region-" : "crop-",
            regionEdit
                ? T("Locally edited copy. Only the selected area was replaced.",
                    "Copia modificata in locale. È stata sostituita soltanto l’area selezionata.")
                : T($"Cropped copy: {area.Width} × {area.Height} px. The original is unchanged.",
                    $"Copia ritagliata: {area.Width} × {area.Height} px. L’originale è invariato."),
            regionEdit || requireGamingIdle, ct);

    internal Task<bool> SavePaddedImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, int width, int height, CancellationToken ct,
        ChatImageCanvasFit.Background background = ChatImageCanvasFit.Background.Transparent, ChatImageCanvasFit.Rgb? custom = null)
    {
        if (!ChatImageCanvasFit.IsValidBackground(background, custom)) return Task.FromResult(false);
        var (prefix, receipt) = background switch
        {
            ChatImageCanvasFit.Background.White => ("canvas-white-",
                T("Image copy with an opaque white background", "Copia con sfondo bianco coprente")),
            ChatImageCanvasFit.Background.Black => ("canvas-black-",
                T("Image copy with an opaque black background", "Copia con sfondo nero coprente")),
            ChatImageCanvasFit.Background.Custom => ("canvas-color-",
                T($"Image copy with opaque background {custom!.Value.Hex}", $"Copia con sfondo coprente {custom!.Value.Hex}")),
            _ => ("canvas-", T("Padded image copy", "Copia con margini"))
        };
        return SaveChatImageCopyAsync(owner, source, selectedPath, png, prefix,
            T($"{receipt}: {width} × {height} px. The original is unchanged.",
                $"{receipt}: {width} × {height} px. L’originale è invariato."),
            requireGamingIdle: true, ct: ct);
    }

    internal Task<bool> SaveResizedImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, int width, int height, CancellationToken ct) =>
        SaveChatImageCopyAsync(owner, source, selectedPath, png, "resize-",
            T($"Resized image copy: {width} × {height} px. The original is unchanged.",
                $"Copia ridimensionata: {width} × {height} px. L’originale è invariato."),
            requireGamingIdle: true, ct: ct);

    internal Task<bool> SaveGrayscaleRectangleImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, int width, int height, ChatImageCropBounds area, CancellationToken ct) =>
        !ChatImageRegionPixels.SupportsGrayscaleRectangle(width, height, area) ? Task.FromResult(false)
        : SaveChatImageCopyAsync(owner, source, selectedPath, png, "grayscale-region-",
            T($"Grayscale rectangle in a separate {width} × {height} px copy. The original is unchanged.",
                $"Rettangolo in scala di grigi in una copia separata da {width} × {height} px. L’originale è invariato."),
            requireGamingIdle: true, ct: ct);

    internal Task<bool> SaveOpaqueCoveredImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, CancellationToken ct) =>
        SaveChatImageCopyAsync(owner, source, selectedPath, png, "covered-",
            T("Saved an opaque cover in a separate image copy. The original is unchanged; review the rest of the copy before sharing.",
                "Area oscurata in una copia separata. L’originale è invariato: controlla il resto della copia prima di condividerla."),
            requireGamingIdle: true, ct: ct);

    internal Task<bool> SaveTransformedImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, int width, int height, bool rotated, bool mirrored, bool grayscale, int brightnessPercent,
        int saturationPercent, int contrastPercent, int midtonesPercent, int warmthPercent, CancellationToken ct)
    {
        bool adjustedBrightness = brightnessPercent != ChatImageQuarterTurn.NeutralBrightness;
        bool adjustedSaturation = !grayscale && saturationPercent != ChatImageQuarterTurn.NeutralSaturation;
        bool adjustedContrast = contrastPercent != ChatImageQuarterTurn.NeutralContrast;
        bool adjustedMidtones = midtonesPercent != ChatImageQuarterTurn.NeutralMidtones;
        bool adjustedWarmth = ChatImageQuarterTurn.UsesColorWarmth(grayscale, saturationPercent, warmthPercent);
        if (!ChatImageQuarterTurn.IsSupportedBrightness(brightnessPercent)
            || !ChatImageQuarterTurn.IsSupportedSaturation(saturationPercent)
            || !ChatImageQuarterTurn.IsSupportedContrast(contrastPercent)
            || !ChatImageQuarterTurn.IsSupportedMidtones(midtonesPercent)
            || !ChatImageQuarterTurn.IsSupportedWarmth(warmthPercent)
            || (!rotated && !mirrored && !grayscale && !adjustedBrightness && !adjustedSaturation && !adjustedContrast && !adjustedMidtones && !adjustedWarmth)) return Task.FromResult(false);
        string kind = (rotated, mirrored) switch
        {
            (true, true) => T("Rotated and mirrored copy", "Copia ruotata e specchiata"),
            (false, true) => T("Mirrored copy", "Copia specchiata"),
            (true, false) => T("Rotated copy", "Copia ruotata"),
            _ when grayscale => T("Grayscale copy", "Copia in scala di grigi"),
            _ => T("Adjusted image copy", "Copia con regolazione dell’immagine")
        };
        if (grayscale && (rotated || mirrored)) kind += T(" in grayscale", " in scala di grigi");
        if (adjustedBrightness) kind += T($" with brightness at {brightnessPercent}%", $" con luminosità al {brightnessPercent}%");
        if (adjustedSaturation) kind += T($" with saturation at {saturationPercent}%", $" con saturazione al {saturationPercent}%");
        if (adjustedContrast) kind += T($" with contrast at {contrastPercent}%", $" con contrasto al {contrastPercent}%");
        if (adjustedMidtones) kind += T($" with midtones at {midtonesPercent}%", $" con mezzitoni al {midtonesPercent}%");
        if (adjustedWarmth) kind += warmthPercent > 0
            ? T($" with warmer tones (+{warmthPercent}%)", $" con toni più caldi (+{warmthPercent}%)")
            : T($" with cooler tones ({warmthPercent}%)", $" con toni più freddi ({warmthPercent}%)");
        string prefix = adjustedWarmth ? "warmth-" : adjustedMidtones ? "midtones-" : adjustedContrast ? "contrast-" : adjustedSaturation ? "saturation-" : adjustedBrightness ? "brightness-" :
            grayscale ? "grayscale-" : mirrored ? "mirror-" : "rotate-";
        return SaveChatImageCopyAsync(owner, source, selectedPath, png, prefix,
            T($"{kind}: {width} × {height} px. The original is unchanged.",
                $"{kind}: {width} × {height} px. L’originale è invariato."),
            requireGamingIdle: true, ct: ct);
    }

    internal async Task<bool> SaveReviewedStoryboardStillCopyAsync(Conversation owner, ChatAttachment source,
        HistoryStore.NamedStoryboardCheckpoint checkpoint, StoryboardStillComparison.Selection selection,
        StoryboardStillComparison.Pair reviewed, long limit, byte[] png, int width, int height,
        Func<bool> ownsReview, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ownsReview() && !GamingManager.Current.IsActive
            && CharacterImageLimit == limit && CanEditChatMedia(owner, source, reviewed.First.Path)
            && ReferenceEquals(source, StoryboardStillComparison.MatchEditableStill(owner, selection, limit, reviewed));

        if (!Current() || png.Length > 60L * 1024 * 1024
            || !ChatCharacterReferencePolicy.IsPinnedImageEditOutput(png, "image/png")
            || PaRuX.Contracts.VideoStartImageHeader.TryReadInfo(png) is not { } dimensions
            || dimensions.Width != width || dimensions.Height != height) return false;

        // After the owner confirmed the rendered copy, recheck the same local
        // source receipt. There is no decoder fallback to current path bytes.
        if (await StoryboardStillComparison.ReadVerifiedAsync(reviewed.First,
            AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir, ct) is null || !Current()) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(png.LongLength);
        if (!Current()) return false;
        string path = Path.Combine(AppPaths.GeneratedImagesDir, "scene-copy-" + Guid.NewGuid().ToString("N") + ".png");
        bool owned = false, committed = false;
        try
        {
            ChatMessage copy;
            // Keep the new output's own handle through admission. The Windows
            // sharing mode permits viewing after save, not replacement/editing.
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(png.AsMemory(), ct);
                await stream.FlushAsync(ct);
                if (stream.Length != png.LongLength || !Current() || await StoryboardStillComparison.ReadVerifiedAsync(reviewed.First,
                    AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir, ct) is null || !Current()) return false;
                copy = new ChatMessage
                {
                    MessageId = Guid.NewGuid().ToString("N"), Role = "assistant",
                    Content = T($"Edited copy of storyboard scene {reviewed.First.Number}: {width} × {height} px. The scene and its original image are unchanged.",
                        $"Copia modificata della scena {reviewed.First.Number} dello storyboard: {width} × {height} px. La scena e l’immagine originale sono invariate."),
                    Attachments = [new ChatAttachment { FileName = Path.GetFileName(path), LocalPath = path,
                        MediaType = "image/png", SizeBytes = png.LongLength }]
                };
                lock (_persistGate)
                {
                    if (!Current() || HistoryStore.SaveStoryboardStillCopy(owner, checkpoint, selection, reviewed, limit,
                        copy, Current) is not { } updated) return false;
                    owner.Messages.Add(copy);
                    owner.UpdatedUtc = updated;
                    committed = true;
                }
            }
            try
            {
                MessageAdded?.Invoke(copy);
                if (ownsReview()) ConversationPersisted?.Invoke();
            }
            catch (Exception) { }
            return true;
        }
        finally
        {
            if (owned && !committed)
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<bool> SaveChatImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, string prefix, string notice, bool requireGamingIdle, CancellationToken ct)
    {
        string ownerId = owner.Id;
        long visit = ConversationRevision;
        bool StillOwned() => !ct.IsCancellationRequested && owner.Id == ownerId && ConversationRevision == visit
            && CanEditChatMedia(owner, source, selectedPath) && (!requireGamingIdle || !GamingManager.Current.IsActive);
        if (!OperatingSystem.IsWindows() || !StillOwned() || png.Length is < 8 or > 60 * 1024 * 1024
            || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(png.LongLength);
        if (!StillOwned() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;

        string path = Path.Combine(AppPaths.GeneratedImagesDir, prefix + Guid.NewGuid().ToString("N") + ".png");
        var deferred = new HistoryStore.DeferredConversationSync();
        var copy = new ChatMessage
        {
            MessageId = Guid.NewGuid().ToString("N"), Role = "assistant", Content = notice,
            Attachments = [new ChatAttachment
            {
                FileName = Path.GetFileName(path), LocalPath = path, MediaType = "image/png", SizeBytes = png.LongLength
            }]
        };
        bool committed = false;
        // Hold the create-new output through the exact history append. On
        // Windows only this handle has delete authority over an uncommitted file.
        await using (var stage = DocumentFileIntake.OpenWindowsStage(path))
        {
            try
            {
                DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, path);
                await stage.WriteAsync(png.AsMemory(), ct);
                await stage.FlushAsync(ct);
                if (stage.Length != png.LongLength || !StillOwned()) return false;
                lock (_persistGate)
                {
                    if (!StillOwned() || HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint,
                        source, selectedPath, copy, StillOwned, deferred) is not { } updated) return false;
                    committed = true;
                    owner.Messages.Add(copy);
                    owner.UpdatedUtc = updated;
                }
            }
            finally
            {
                if (!committed) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
            }
        }

        // Preserve optional paired push only while the committed document
        // is still exact, including the transport's later consent check.
        try
        {
            if (deferred.Saved is { } saved)
            {
                bool OwnsPublication() => !ct.IsCancellationRequested && ReferenceEquals(owner, Conversation)
                    && owner.Id == ownerId && ConversationRevision == visit && !owner.IsIncognito
                    && (!requireGamingIdle || !GamingManager.Current.IsActive)
                    && HistoryStore.MatchesDeferredStoryboardExport(saved);
                if (OwnsPublication()) _ = ConversationSyncClient.Current.PushAsync(saved, OwnsPublication);
                if (OwnsPublication()) MessageAdded?.Invoke(copy);
                if (OwnsPublication()) ConversationPersisted?.Invoke();
            }
        }
        catch (Exception) { }
        return true;
    }

    internal sealed record ReviewedAttachedVideoCopy(
        Conversation Owner, ChatAttachment Source, string Path, long Visit, HistoryStore.NamedStoryboardCheckpoint History);

    internal ReviewedAttachedVideoCopy? CaptureAttachedVideoCopy(Conversation owner, ChatAttachment source, string path)
    {
        long visit = ConversationRevision;
        if (!CanEditChatMedia(owner, source, path) || GamingManager.Current.IsActive
            || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
            || ConversationRevision != visit || !CanEditChatMedia(owner, source, path)) return null;
        return new(owner, source, path, visit, checkpoint);
    }

    internal Action? CommitAttachedVideoCopy(ReviewedAttachedVideoCopy review, ChatAttachment attachment,
        string notice, bool frame, Func<bool> ownsReview)
    {
        var owner = review.Owner;
        bool Current() => ownsReview() && ConversationRevision == review.Visit && !GamingManager.Current.IsActive
            && CanEditChatMedia(owner, review.Source, review.Path);
        var deferred = new HistoryStore.DeferredConversationSync();
        var copy = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "assistant", Content = notice, Attachments = [attachment] };
        lock (_persistGate)
        {
            if (!Current() || HistoryStore.SaveReviewedChatVideoCopy(owner, review.History,
                review.Source, review.Path, copy, Current, deferred, frame) is not { } updated) return null;
            owner.Messages.Add(copy);
            owner.UpdatedUtc = updated;
        }

        // The export owner calls this after closing its held output.
        return () =>
        {
            try
            {
                if (deferred.Saved is not { } saved) return;
                bool OwnsPublication() => ReferenceEquals(owner, Conversation) && !owner.IsIncognito
                    && ConversationRevision == review.Visit && HistoryStore.MatchesDeferredStoryboardExport(saved);
                if (Current() && OwnsPublication()) _ = ConversationSyncClient.Current.PushAsync(saved, OwnsPublication);
                if (Current() && OwnsPublication()) MessageAdded?.Invoke(copy);
                if (Current() && OwnsPublication()) ConversationPersisted?.Invoke();
            }
            catch (Exception) { }
        };
    }

    internal bool CanSavePickedMediaCopy(Conversation owner) =>
        ReferenceEquals(owner, Conversation) && !owner.IsIncognito && !IsBusy && !GamingManager.Current.IsActive;

    internal bool PublishPickedMediaCopy(Conversation owner, ChatAttachment copy, string notice, Func<bool>? ownsReview = null) =>
        PublishMediaCopy(owner, copy, notice, () => CanSavePickedMediaCopy(owner), ownsReview);

    private bool PublishMediaCopy(Conversation owner, ChatAttachment copy, string notice, Func<bool> stillOwned,
        Func<bool>? ownsReview = null)
    {
        var result = new ChatMessage { Role = "assistant", Content = notice, Attachments = [copy] };
        lock (_persistGate)
        {
            if (ownsReview?.Invoke() == false || !stillOwned()) return false;
            if (ownsReview?.Invoke() == false) return false;
            owner.Messages.Add(result);
            bool saved = false;
            try { saved = HistoryStore.Save(owner); }
            finally { if (!saved) owner.Messages.Remove(result); }
            if (!saved) return false;
        }
        try
        {
            if (ownsReview?.Invoke() != false) MessageAdded?.Invoke(result);
            if (ownsReview?.Invoke() != false) ConversationPersisted?.Invoke();
        }
        catch (Exception) { }
        return true;
    }
}
