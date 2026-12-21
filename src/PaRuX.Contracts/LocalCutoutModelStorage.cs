namespace PaRuX.Contracts;

/// <summary>One fixed managed Cutout asset. Neither a picker selection nor a discovery result can replace this pin.</summary>
internal static class LocalCutoutModelPin
{
    internal const string RuntimeFolder = "cutout-studio";
    internal const string FileName = "birefnet_lite.onnx";
    internal const long Bytes = 224_005_088;
    internal const string Sha256 = "5600024376f572a557870a5eb0afb1e5961636bef4e1e22132025467d0f03333";

    internal static LocalDepthAsset Asset => new(FileName, Bytes, Sha256, IsLfs: true);
    internal static string ManagedPath => Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", RuntimeFolder, "models", FileName);
}

/// <summary>Desktop owner picks one existing local source. No source download, runtime verification, or model load.</summary>
internal static class LocalCutoutModelStorage
{
    internal static bool CanImportAtManagedLocation()
    {
        if (!OperatingSystem.IsWindows() || CorporateMode.IsActive) return false;
        try { return LocalDepthPackStorage.CanInstallFixedCutoutLeaf(LocalCutoutModelPin.ManagedPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    internal static Task ImportAsync(string selectedFile, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (!CanImportAtManagedLocation())
            throw new IOException("The managed background removal model location is occupied or unavailable.");
        try { LocalDepthPackStorage.ImportFixedCutoutLeaf(selectedFile, LocalCutoutModelPin.ManagedPath, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new IOException("The selected ONNX file could not be verified and copied. No existing model was replaced."); }
    }, ct);
}
