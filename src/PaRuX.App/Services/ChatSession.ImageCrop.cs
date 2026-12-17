using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal bool CanEditChatMedia(Conversation owner, ChatAttachment source, string? selectedPath = null) =>
        !IsBusy && !owner.IsIncognito && ReferenceEquals(owner, Conversation)
        && (selectedPath == null || string.Equals(source.LocalPath, selectedPath, StringComparison.Ordinal))
        && owner.Messages.Any(message => message.Attachments?.Any(attachment => ReferenceEquals(attachment, source)) == true);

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

    private async Task<bool> SaveChatImageCopyAsync(Conversation owner, ChatAttachment source, string selectedPath,
        byte[] png, string prefix, string notice, bool requireGamingIdle, CancellationToken ct)
    {
        bool StillOwned() => !ct.IsCancellationRequested && CanEditChatMedia(owner, source, selectedPath)
            && (!requireGamingIdle || !GamingManager.Current.IsActive);
        if (!StillOwned() || png.Length is < 8 or > 60 * 1024 * 1024
            || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(png.LongLength);
        if (!StillOwned()) return false;
        string file = Path.Combine(AppPaths.GeneratedImagesDir, prefix + Guid.NewGuid().ToString("N") + ".png");
        bool owned = false, retained = false;
        try
        {
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(png.AsMemory(), ct);
            }
            var copy = new ChatAttachment
            {
                FileName = Path.GetFileName(file), LocalPath = file, MediaType = "image/png", SizeBytes = png.LongLength
            };
            retained = PublishMediaCopy(owner, copy, notice, StillOwned);
            return retained;
        }
        finally
        {
            if (owned && !retained)
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal bool PublishLocalMediaCopy(Conversation owner, ChatAttachment source, string selectedPath,
        ChatAttachment copy, string notice, bool requireGamingIdle = false, Func<bool>? ownsReview = null)
        => PublishMediaCopy(owner, copy, notice, () => CanEditChatMedia(owner, source, selectedPath)
            && (!requireGamingIdle || !GamingManager.Current.IsActive), ownsReview);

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
