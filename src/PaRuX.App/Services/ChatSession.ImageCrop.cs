using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal bool CanEditLocalImage(Conversation owner, ChatAttachment source, string? selectedPath = null) =>
        !IsBusy && !owner.IsIncognito && ReferenceEquals(owner, Conversation)
        && (selectedPath == null || string.Equals(source.LocalPath, selectedPath, StringComparison.Ordinal))
        && owner.Messages.Any(message => message.Attachments?.Any(attachment => ReferenceEquals(attachment, source)) == true);

    internal async Task<bool> SaveImageCropAsync(Conversation owner, ChatAttachment source, string selectedPath, byte[] png, ChatImageCropBounds area)
    {
        if (!CanEditLocalImage(owner, source, selectedPath) || png.Length is < 8 or > 60 * 1024 * 1024
            || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(png.LongLength);
        string file = Path.Combine(AppPaths.GeneratedImagesDir, "crop-" + Guid.NewGuid().ToString("N") + ".png");
        bool owned = false, retained = false;
        try
        {
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(png);
            }
            if (!CanEditLocalImage(owner, source, selectedPath)) return false;
            var result = new ChatMessage
            {
                Role = "assistant",
                Content = T($"Cropped copy: {area.Width} × {area.Height} px. The original is unchanged.",
                    $"Copia ritagliata: {area.Width} × {area.Height} px. L’originale è invariato."),
                Attachments = [new ChatAttachment
                {
                    FileName = Path.GetFileName(file), LocalPath = file, MediaType = "image/png", SizeBytes = png.LongLength
                }]
            };
            lock (_persistGate)
            {
                if (!CanEditLocalImage(owner, source, selectedPath)) return false;
                owner.Messages.Add(result);
                try { retained = HistoryStore.Save(owner); }
                finally { if (!retained) owner.Messages.Remove(result); }
                if (!retained) return false;
            }
            try { MessageAdded?.Invoke(result); ConversationPersisted?.Invoke(); }
            catch (Exception) { }
            return true;
        }
        finally
        {
            if (owned && !retained)
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
