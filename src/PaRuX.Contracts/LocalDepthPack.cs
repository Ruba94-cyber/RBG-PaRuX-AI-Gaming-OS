namespace PaRuX.Contracts;

/// <summary>The one supported existing Image-to-3D snapshot. These are local byte checks, not download authority.</summary>
public static class LocalDepthPack
{
    public const string Revision = "5426e4f0f36572d16453bbda7a8389317b1bef99";
    public static string DirectoryPath => PaRuXDataRoot.Combine("ai-runtimes", "3d-studio", "local-depth", Revision);

    public static IReadOnlyList<LocalDepthAsset> Assets { get; } = Array.AsReadOnly(new LocalDepthAsset[]
    {
        new("config.json", 950, "9207d3a304e86517dab21638c559d8b3195d41b6", false),
        new("preprocessor_config.json", 775, "a7822a90a0e91a14d50d1996953bac8f389a4377", false),
        new("model.safetensors", 99_173_660, "3152477ce0d8d6978d76b995120de97cb5b928701fd0f817769f59e249a16b70", true)
    });
}

/// <summary>SHA-256 for LFS content; Git blob object identity for pinned metadata already on disk.</summary>
public sealed record LocalDepthAsset(string Name, long Length, string Digest, bool IsLfs);
