using System.Globalization;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Portable owner selection scoped to one managed model library, not a byte hash or runtime attestation.
/// App backups intentionally do not contain the separate library marker.</summary>
internal static class CorporatePortableRolePin
{
    internal const string MarkerName = ".parux-portable-library-v1";
    private const string Prefix = "corporate-library-v1:";
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsToken(string value) => value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Non-library choices retain existing absolute-path semantics. A direct managed choice
    /// either receives this library's pin or fails without rewriting the existing role.</summary>
    internal static string? EncodeManagedChoice(string modelsRoot, string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath) || !Path.IsPathFullyQualified(modelsRoot)) return null;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsRoot));
        string path = Path.GetFullPath(absolutePath);
        if (!string.Equals(Path.GetDirectoryName(path), root, PathComparison)) return null;
        string leaf = Path.GetFileName(path);
        if (!string.Equals(path, absolutePath, PathComparison) || !SimpleLeaf(leaf)
            || !CorporateModelImportPolicy.IsMaterializedLocalSource(path)
            || !CorporateModelImportPolicy.HasGgufHeader(path))
            throw new InvalidDataException("This managed portable GGUF cannot be verified for Chat selection.");
        long size = new FileInfo(path).Length;
        if (!CorporateModelImportPolicy.IsAcceptableModel(leaf, size))
            throw new InvalidDataException("This managed portable GGUF cannot be verified for Chat selection.");

        string library = GetOrCreateLibrary(root);
        return Prefix + library + ":" + size.ToString(CultureInfo.InvariantCulture) + ":" + leaf;
    }

    internal static string? Resolve(string modelsRoot, string value)
    {
        if (!TryReadPin(value, out var pin) || !Path.IsPathFullyQualified(modelsRoot)) return null;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsRoot));
            // Never probe the named model until the independent library marker matches.
            if (ReadLibrary(root, out _) != pin.Library) return null;
            string target = Path.Combine(root, pin.Leaf);
            return CorporateModelImportPolicy.IsMaterializedLocalSource(target) && new FileInfo(target).Length == pin.Size
                && CorporateModelImportPolicy.HasGgufHeader(target)
                && ReadLibrary(root, out _) == pin.Library ? target : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Failure to open/parse an existing file is not proof it is absent. A
    // displaced library or a positively absent named file can be reviewed;
    // a loading, locked, malformed, redirected or otherwise uncertain one cannot.
    internal static bool IsConfirmedUnavailable(string modelsRoot, string value)
    {
        if (!TryReadPin(value, out var pin) || !Path.IsPathFullyQualified(modelsRoot)) return false;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsRoot));
            string? library = ReadLibrary(root, out bool missing);
            if (library != pin.Library)
                return missing || library is not null;
            try { _ = File.GetAttributes(Path.Combine(root, pin.Leaf)); }
            catch (FileNotFoundException) { return ReadLibrary(root, out _) == pin.Library; }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private static bool TryReadPin(string value, out (string Library, string Leaf, long Size) pin)
    {
        pin = default;
        if (!value.StartsWith(Prefix, StringComparison.Ordinal) || value.Length is < 55 or > 330) return false;
        string[] fields = value[Prefix.Length..].Split(':');
        if (fields.Length != 3 || !ValidId(fields[0]) || !SimpleLeaf(fields[2])
            || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long size)
            || fields[1] != size.ToString(CultureInfo.InvariantCulture)
            || !CorporateModelImportPolicy.IsAcceptableModel(fields[2], size)) return false;
        pin = (fields[0], fields[2], size);
        return true;
    }

    private static string GetOrCreateLibrary(string root)
    {
        string? existing = ReadLibrary(root, out bool missing);
        if (existing is not null) return existing;
        if (!missing) throw new InvalidDataException("The portable model library identity could not be verified.");

        string final = Path.Combine(root, MarkerName);
        string temporary = Path.Combine(root, MarkerName + "." + Guid.NewGuid().ToString("N") + ".partial");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")));
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, final, overwrite: false);
                created = false;
            }
            catch (IOException) when (File.Exists(final)) { /* Another writer may have won. Read its exact marker. */ }
            return ReadLibrary(root, out _) ?? throw new InvalidDataException("The portable model library identity could not be verified.");
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string? ReadLibrary(string root, out bool missing)
    {
        missing = false;
        if (CorporateModelImportPolicy.GetApprovedLocalPath(root) is null
            || CorporatePackagePathObservation.InspectDirectoryChain(root) != DirectoryObservation.Ordinary)
            return null;
        string marker = Path.Combine(root, MarkerName);
        try
        {
            if ((File.GetAttributes(marker) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                return null;
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            if (stream.Length != 32 || !CorporateModelImportPolicy.IsMaterializedLocalSource(marker)) return null;
            Span<byte> bytes = stackalloc byte[32];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return null;
            string value = Encoding.ASCII.GetString(bytes);
            return ValidId(value) ? value : null;
        }
        catch (FileNotFoundException) { missing = true; return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ValidId(string value) => value.Length == 32
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

    private static bool SimpleLeaf(string value) => PaRuXPathSafety.IsSimpleFileName(value)
        && value == value.Trim() && value.All(c => !char.IsControl(c) && c is not ('/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*'));
}
