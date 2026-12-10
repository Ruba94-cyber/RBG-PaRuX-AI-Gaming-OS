using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal bool CanSaveGlbCopy(Conversation owner) =>
        CanSavePickedMediaCopy(owner);

    internal async Task<bool> SaveTransformedGlbCopyAsync(Conversation owner, byte[] verifiedBytes,
        Func<bool>? sourceStillOwned = null, CancellationToken ct = default)
    {
        bool StillOwned() => !ct.IsCancellationRequested && CanSaveGlbCopy(owner) && (sourceStillOwned?.Invoke() ?? true);
        if (!StillOwned() || verifiedBytes.Length is < 32 or > LocalGlbPreview.MaximumBytes) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(verifiedBytes.LongLength);
        if (!StillOwned()) return false;
        string file = Path.Combine(AppPaths.GeneratedModelsDir, "transformed-" + Guid.NewGuid().ToString("N") + ".glb");
        bool owned = false, retained = false;
        try
        {
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(verifiedBytes.AsMemory(), ct);
            }
            retained = PublishMediaCopy(owner, new ChatAttachment
            {
                FileName = Path.GetFileName(file), LocalPath = file,
                MediaType = "model/gltf-binary", SizeBytes = verifiedBytes.LongLength
            }, T("Transformed GLB copy. PaRuX did not modify the source; topology and embedded assets are preserved.",
                "Copia GLB modificata. PaRuX non ha modificato l’originale; topologia e risorse incorporate sono preservate."),
                StillOwned);
            return retained;
        }
        finally
        {
            if (owned && !retained)
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
