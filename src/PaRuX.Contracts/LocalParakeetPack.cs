using System.Globalization;
using System.Text;

namespace PaRuX.Contracts;

/// <summary>Publisher identities for the exact offline Transformers transcription snapshot.
/// Git metadata identities check local bytes; they are not download authorization.</summary>
internal static class LocalParakeetPack
{
    internal const string Repository = "nvidia/parakeet-tdt-0.6b-v3";
    internal const string Revision = "541d1f99c6b0c3cd0b11a95167540bb8edefd82b";

    // Keep these in verification order so bad metadata never causes an unnecessary weight read.
    internal static IReadOnlyList<LocalDepthAsset> Assets { get; } = Array.AsReadOnly(new LocalDepthAsset[]
    {
        new("generation_config.json", 289, "e368b292e2ad5232aae2a3e45f4761097e5fc216", false),
        new("tokenizer_config.json", 290, "8a31c60ee8ce7b81b999061d3a233845cf8bd033", false),
        new("processor_config.json", 392, "7acffca89b7dd12e0ebcd085c7181c91cae6575c", false),
        new("config.json", 1153, "969c65410a736e4a3922f968b3481b2418aba786", false),
        new("tokenizer.json", 1159960, "a10a554cf61e38108756650018d5781ae9675c1d", false),
        new("model.safetensors", 2508311120, "3a2026366188c8c68598edbbff92f8d11590a08e0ae2e6775544e7b07d6a5e11", true)
    });

    /// <summary>Copyable publisher manifest references only; no local path or verification claim.</summary>
    internal static string RenderVerificationChecklist()
    {
        var checklist = new StringBuilder(Repository).Append('\n').Append(Revision);
        foreach (LocalDepthAsset asset in Assets)
            checklist.Append('\n').Append(asset.Name);
        return checklist.ToString();
    }

    internal static string RenderPythonManifest()
    {
        var source = new StringBuilder();
        source.Append(FormattableString.Invariant($"_STT_REPO = '{Repository}'\n_STT_COMPATIBILITY_REVISION = '{Revision}'\n_STT_CACHE_FILES = {{\n"));
        foreach (LocalDepthAsset asset in Assets)
        {
            string kind = asset.IsLfs ? "sha256" : "git-blob";
            source.Append("    '").Append(asset.Name).Append("': (")
                .Append(asset.Length.ToString(CultureInfo.InvariantCulture)).Append(", '")
                .Append(kind).Append("', '").Append(asset.Digest).Append("'),\n");
        }
        return source.Append("}\n").ToString();
    }

    /// <summary>Verify only the fixed expected files in an explicitly chosen local Windows folder.
    /// This operation is read-only and does not make the folder eligible for inference.</summary>
    internal static Task VerifyExistingAsync(string directory, CancellationToken ct) =>
        Task.Run(() =>
        {
            try
            {
                LocalDepthPackStorage.TransferWindows(directory, null, createParent: false, Assets, ct);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new IOException("The selected local speech model files could not be verified safely.");
            }
        }, ct);
}
