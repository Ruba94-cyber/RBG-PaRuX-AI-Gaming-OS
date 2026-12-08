using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal bool CanEditChatMedia(Conversation owner, ChatAttachment source, string? selectedPath = null) =>
        !IsBusy && !owner.IsIncognito && ReferenceEquals(owner, Conversation)
        && (selectedPath == null || string.Equals(source.LocalPath, selectedPath, StringComparison.Ordinal))
        && owner.Messages.Any(message => message.Attachments?.Any(attachment => ReferenceEquals(attachment, source)) == true);

    internal async Task<bool> SaveImageCropAsync(Conversation owner, ChatAttachment source, string selectedPath, byte[] png, ChatImageCropBounds area, bool regionEdit = false)
    {
        if ((regionEdit && GamingManager.Current.IsActive) || !CanEditChatMedia(owner, source, selectedPath) || png.Length is < 8 or > 60 * 1024 * 1024
            || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(png.LongLength);
        string file = Path.Combine(AppPaths.GeneratedImagesDir, (regionEdit ? "region-" : "crop-") + Guid.NewGuid().ToString("N") + ".png");
        bool owned = false, retained = false;
        try
        {
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(png);
            }
            if (!CanEditChatMedia(owner, source, selectedPath)) return false;
            var copy = new ChatAttachment
            {
                FileName = Path.GetFileName(file), LocalPath = file, MediaType = "image/png", SizeBytes = png.LongLength
            };
            retained = regionEdit
                ? PublishMediaCopy(owner, copy, T("Locally edited copy. Only the selected area was replaced.",
                    "Copia modificata in locale. È stata sostituita soltanto l’area selezionata."),
                    () => !GamingManager.Current.IsActive && CanEditChatMedia(owner, source, selectedPath))
                : PublishLocalMediaCopy(owner, source, selectedPath, copy,
                    T($"Cropped copy: {area.Width} × {area.Height} px. The original is unchanged.",
                        $"Copia ritagliata: {area.Width} × {area.Height} px. L’originale è invariato."));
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
        ChatAttachment copy, string notice, bool requireGamingIdle = false)
        => PublishMediaCopy(owner, copy, notice, () => CanEditChatMedia(owner, source, selectedPath)
            && (!requireGamingIdle || !GamingManager.Current.IsActive));

    internal bool CanSavePickedMediaCopy(Conversation owner) =>
        ReferenceEquals(owner, Conversation) && !owner.IsIncognito && !IsBusy && !GamingManager.Current.IsActive;

    internal bool PublishPickedMediaCopy(Conversation owner, ChatAttachment copy, string notice) =>
        PublishMediaCopy(owner, copy, notice, () => CanSavePickedMediaCopy(owner));

    private bool PublishMediaCopy(Conversation owner, ChatAttachment copy, string notice, Func<bool> stillOwned)
    {
        var result = new ChatMessage { Role = "assistant", Content = notice, Attachments = [copy] };
        lock (_persistGate)
        {
            if (!stillOwned()) return false;
            owner.Messages.Add(result);
            bool saved = false;
            try { saved = HistoryStore.Save(owner); }
            finally { if (!saved) owner.Messages.Remove(result); }
            if (!saved) return false;
        }
        try { MessageAdded?.Invoke(result); ConversationPersisted?.Invoke(); }
        catch (Exception) { }
        return true;
    }
}
