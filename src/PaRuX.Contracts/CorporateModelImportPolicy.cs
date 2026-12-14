namespace PaRuX.Contracts;

/// <summary>Initial Corporate file-picker validation. The existing Core importer checks
/// destination paths and duplicate names; disk exhaustion and native model compatibility must
/// still be handled and verified on a real Windows machine. A .gguf extension is not proof of
/// a valid or hardware-compatible model.</summary>
public static class CorporateModelImportPolicy
{
    // Windows RecallOnOpen and RecallOnDataAccess can require content from a remote provider.
    private const FileAttributes RecallAttributes = (FileAttributes)0x00440000;

    internal static bool IsMaterializedLocalSource(string? path,
        Func<string, FileAttributes>? readAttributes = null,
        Func<string, DriveType>? readDriveType = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
                return false;
            string? parent = Path.GetDirectoryName(fullPath);
            string? root = Path.GetPathRoot(fullPath);
            if (parent == null || root == null) return false;
            readDriveType ??= drive => new DriveInfo(drive).DriveType;
            if (readDriveType(root) is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
                return false;

            readAttributes ??= File.GetAttributes;
            const FileAttributes unavailable = CorporatePackagePathObservation.UnavailableLocalPath | RecallAttributes;
            if (CorporatePackagePathObservation.InspectDirectoryChain(parent, directory =>
                {
                    FileAttributes observed = readAttributes(directory);
                    return (observed & RecallAttributes) != 0 ? FileAttributes.Offline : observed;
                }) != DirectoryObservation.Ordinary)
                return false;
            return (readAttributes(fullPath) & (unavailable | FileAttributes.Directory)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Checks only the four-byte GGUF signature without reading a
    /// potentially multi-GB model into memory. This is a cheap preflight, not a
    /// full model validation; llama.cpp still verifies its contents at load.</summary>
    public static bool HasGgufHeader(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);
            Span<byte> header = stackalloc byte[4];
            return stream.Read(header) == 4
                && header[0] == (byte)'G' && header[1] == (byte)'G'
                && header[2] == (byte)'U' && header[3] == (byte)'F';
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool IsAcceptableModel(string? fileName, long bytes)
    {
        if (bytes < 64 * 1024 || string.IsNullOrWhiteSpace(fileName)) return false;
        string name = fileName.Trim();
        return name.Length <= 240
            && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("projector", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("..", StringComparison.Ordinal)
            && name == Path.GetFileName(name);
    }

    /// <summary>Returns true when the path refers to one of the bundled 4B fallback-only GGUF filenames
    /// that must not be saved as the user's primary Standard Chat role outside Corporate mode.</summary>
    public static bool IsFallbackOnlyModelPath(string? modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return false;
        string fileName = Path.GetFileName(modelPath.Trim());
        return string.Equals(fileName, "Qwen3.5-4B-Q4_K_M.gguf", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "Qwen3.5-4B-Uncensored-Q4_K_M.gguf", StringComparison.OrdinalIgnoreCase);
    }
}
