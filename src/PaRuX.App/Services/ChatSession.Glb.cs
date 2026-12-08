using System;
using System.IO;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal bool CanSaveGlbCopy(Conversation owner) =>
        ReferenceEquals(owner, Conversation) && !owner.IsIncognito && !IsBusy && !GamingManager.Current.IsActive;

    internal async Task<bool> SaveTransformedGlbCopyAsync(Conversation owner, byte[] verifiedBytes)
    {
        if (!CanSaveGlbCopy(owner) || verifiedBytes.Length is < 32 or > LocalGlbPreview.MaximumBytes) return false;
        AppPaths.EnsureCreated();
        StorageQuotaService.EnsureCapacity(verifiedBytes.LongLength);
        string file = Path.Combine(AppPaths.GeneratedModelsDir, "transformed-" + Guid.NewGuid().ToString("N") + ".glb");
        bool owned = false, retained = false;
        try
        {
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                owned = true;
                await stream.WriteAsync(verifiedBytes);
            }
            retained = PublishMediaCopy(owner, new ChatAttachment
            {
                FileName = Path.GetFileName(file), LocalPath = file,
                MediaType = "model/gltf-binary", SizeBytes = verifiedBytes.LongLength
            }, T("Transformed GLB copy. The original, topology and embedded assets are unchanged.",
                "Copia GLB modificata. L’originale, la topologia e le risorse incorporate non sono stati modificati."),
                () => CanSaveGlbCopy(owner));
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
