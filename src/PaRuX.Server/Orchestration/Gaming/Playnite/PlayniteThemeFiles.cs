using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

/// <summary>Pure parsing of the GitHub release metadata of Mike-Aniki/Aniki-ReMake (MIT).</summary>
internal static class PlayniteThemeReleaseParser
{
    internal const string Repository = "Mike-Aniki/Aniki-ReMake";
    internal const string SourceUrl = "https://github.com/" + Repository;
    internal static readonly string[] AllowedDownloadHosts =
        { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };
    internal static readonly string[] AllowedLicenseHosts = { "raw.githubusercontent.com" };

    // Aniki_ReMake_<theme id guid>_<version>.pthm: the guid part is the folder Playnite expects (it is the theme Id).
    private static readonly Regex AssetName = new(
        @"^(Aniki_ReMake_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})_[0-9A-Za-z_.]{1,32}\.pthm$", RegexOptions.Compiled);
    private static readonly Regex Sha256Digest = new(@"^sha256:([0-9a-fA-F]{64})$", RegexOptions.Compiled);

    public static PlayniteThemePlanDto Parse(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
                return Unavailable("The latest Aniki ReMake release is a draft.");
            if (root.TryGetProperty("prerelease", out JsonElement pre) && pre.ValueKind == JsonValueKind.True)
                return Unavailable("The latest Aniki ReMake release is a pre-release; PaRuX only installs stable releases.");
            string? tag = root.TryGetProperty("tag_name", out JsonElement t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 32 || !Regex.IsMatch(tag, @"^[0-9A-Za-z._-]+$"))
                return Unavailable("The release has no usable version.");
            if (!root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
                return Unavailable("The release lists no files.");
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                Match nameMatch = name is null ? Match.Empty : AssetName.Match(name);
                if (!nameMatch.Success) continue;
                string? url = asset.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() : null;
                if (!IsAllowedDownloadUrl(url) || !url!.EndsWith("/" + name, StringComparison.Ordinal)) continue;
                long size = asset.TryGetProperty("size", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                if (size <= 0) continue;
                string? digest = asset.TryGetProperty("digest", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                Match m = digest is null ? Match.Empty : Sha256Digest.Match(digest);
                return new PlayniteThemePlanDto
                {
                    Available = true, Version = tag, AssetName = name, DownloadUrl = url, SizeBytes = size,
                    Sha256 = m.Success ? m.Groups[1].Value.ToLowerInvariant() : null,
                    ThemeFolderName = nameMatch.Groups[1].Value,
                    Message = m.Success ? null : "The release does not publish a SHA-256 checksum; the download cannot be verified."
                };
            }
            return Unavailable("The release has no Playnite theme package (.pthm).");
        }
        catch (JsonException) { return Unavailable("The release information could not be read."); }
        catch (InvalidOperationException) { return Unavailable("The release information could not be read."); }
        catch (FormatException) { return Unavailable("The release information could not be read."); }
    }

    internal static bool IsAllowedDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps &&
        AllowedDownloadHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase) &&
        (uri.Host != "github.com" || uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.Ordinal));

    internal static bool IsAllowedFinalHost(Uri? uri, bool license) =>
        uri is not null && uri.Scheme == Uri.UriSchemeHttps &&
        (license ? AllowedLicenseHosts : AllowedDownloadHosts).Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    private static PlayniteThemePlanDto Unavailable(string message) => new() { Available = false, Message = message };
}

internal sealed record ThemeArchiveInfo(string Id, string Name, string Version, string? LicenseFile);

/// <summary>
/// Validates Playnite theme metadata (.pthm = zip) before writing anything, then checks actual decoded asset sizes as it
/// extracts into an empty staging folder. It refuses unsafe paths, duplicates, oversized or inconsistent entries, and a
/// package whose root manifest is not a Fullscreen "Aniki ReMake" theme.
/// </summary>
internal static class PlayniteThemeArchive
{
    internal const int MaxEntries = 20_000;
    internal const long MaxTotalBytes = 1_500_000_000L;
    internal const long MaxEntryBytes = 700_000_000L;
    internal const int MaxManifestBytes = 64 * 1024;
    private static readonly Regex ThemeId = new(
        @"^Aniki_ReMake_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);
    private static readonly Regex LicenseName = new(@"^(LICENSE|LICENCE|COPYING)(\.[A-Za-z]{2,4})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsSafeEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 240) return false;
        if (name[0] is '/' or '\\') return false;
        foreach (char c in name) if (c < 32 || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') return false;
        foreach (string segment in name.Split('/', '\\'))
        {
            if (segment == "." || segment == "..") return false;
            if (segment.Length > 0 && (segment.EndsWith('.') || segment.EndsWith(' '))) return false;
        }
        return true;
    }

    internal static (string Id, string Name, string Version, string Mode)? ParseThemeYaml(string text)
    {
        string? id = null, name = null, version = null, mode = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            // A nested property is not the document identity. Only inspect top-level simple scalars.
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0])) continue;
            string line = raw.TrimEnd();
            int i = line.IndexOf(':');
            if (i <= 0) continue;
            string key = line[..i].Trim();
            if (key is not ("Id" or "Name" or "Version" or "Mode")) continue;
            if (!keys.Add(key)) return null;
            string value = line[(i + 1)..].Trim();
            if (value.Length > 0 && value[0] is '"' or '\'')
            {
                if (value.Length < 2 || value[^1] != value[0]) return null;
                value = value[1..^1];
            }
            if (value.Length == 0 || value.Any(char.IsControl)) return null;
            switch (key)
            {
                case "Id": id = value; break;
                case "Name": name = value; break;
                case "Version": version = value; break;
                case "Mode": mode = value; break;
            }
        }
        return id is null || name is null || mode is null ? null : (id, name, version ?? string.Empty, mode);
    }

    internal static async Task<(ThemeArchiveInfo? Info, string? Error)> ValidateAsync(ZipArchive zip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (zip.Entries.Count == 0) return (null, "The theme package is empty.");
        if (zip.Entries.Count > MaxEntries) return (null, "The theme package has too many files.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        ZipArchiveEntry? yaml = null;
        string? license = null;
        foreach (ZipArchiveEntry e in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSafeEntryName(e.FullName)) return (null, "The theme package contains an unsafe path and was refused.");
            if (!seen.Add(e.FullName.Replace('\\', '/').TrimEnd('/'))) return (null, "The theme package contains duplicate entries and was refused.");
            if (e.Length < 0 || e.Length > MaxEntryBytes) return (null, "The theme package contains an oversized file and was refused.");
            total += e.Length;
            if (total > MaxTotalBytes) return (null, "The theme package is larger than allowed and was refused.");
            if (e.FullName.Equals("theme.yaml", StringComparison.Ordinal)) yaml = e;
            else if (!e.FullName.Contains('/') && !e.FullName.Contains('\\') && LicenseName.IsMatch(e.FullName)) license ??= e.FullName;
        }
        if (yaml is null) return (null, "The package has no theme.yaml at its root; it is not a Playnite theme.");
        ct.ThrowIfCancellationRequested();
        if (yaml.Length > MaxManifestBytes) return (null, "theme.yaml is unexpectedly large.");
        await using Stream manifest = await yaml.OpenAsync(ct).ConfigureAwait(false);
        var content = await ReadManifestAsync(manifest, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (content is null) return (null, "theme.yaml is unexpectedly large or unreadable.");
        if (content.Value.Bytes != yaml.Length) return (null, "theme.yaml does not match the declared size.");
        var meta = ParseThemeYaml(content.Value.Text);
        if (meta is null) return (null, "theme.yaml could not be read.");
        if (!string.Equals(meta.Value.Mode, "Fullscreen", StringComparison.OrdinalIgnoreCase))
            return (null, "The package is not a Playnite Fullscreen theme.");
        if (!IsAnikiMetadata(meta.Value.Id, meta.Value.Name))
            return (null, "The package is not the Aniki ReMake theme.");
        ct.ThrowIfCancellationRequested();
        return (new ThemeArchiveInfo(meta.Value.Id, meta.Value.Name, meta.Value.Version, license), null);
    }

    /// <summary>Read at most the manifest cap plus one byte, without trusting ZIP metadata or stream length.</summary>
    internal static async Task<(string Text, int Bytes)?> ReadManifestAsync(Stream input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] buffer = new byte[MaxManifestBytes + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = await input.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0) break;
            length += read;
        }
        string? text = DecodeManifest(buffer, length);
        return text is null ? null : (text, length);
    }

    internal static bool IsAnikiMetadata(string id, string name) =>
        ThemeId.IsMatch(id) && name.Contains("Aniki ReMake", StringComparison.OrdinalIgnoreCase);

    internal static string? DecodeManifest(byte[] buffer, int length)
    {
        if (length <= 0 || length > buffer.Length || length > MaxManifestBytes) return null;
        // Preserve the prior BOM-aware text decoding, but only over the independently bounded bytes.
        try
        {
            using var reader = new StreamReader(new MemoryStream(buffer, 0, length, writable: false),
                new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>Validates then extracts into <paramref name="stagingDir"/> (created here, must not exist yet).</summary>
    internal static async Task<(ThemeArchiveInfo? Info, string? Error)> ExtractAsync(
        string zipPath, string stagingDir, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await using ZipArchive zip = await ZipFile.OpenReadAsync(zipPath, ct).ConfigureAwait(false);
            var (info, error) = await ValidateAsync(zip, ct).ConfigureAwait(false);
            if (info is null) return (null, error);
            ct.ThrowIfCancellationRequested();
            string root = Path.GetFullPath(stagingDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(stagingDir);
            long written = 0;
            byte[] buffer = new byte[81920];
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string dest = Path.GetFullPath(Path.Combine(stagingDir, e.FullName
                    .Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return (null, "The theme package contains an unsafe path and was refused.");
                if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await using Stream input = await e.OpenAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var (entryBytes, copyError) = await CopyEntryAsync(input, output, buffer, e.Length, MaxTotalBytes - written, ct)
                    .ConfigureAwait(false);
                if (copyError is not null) return (null, copyError);
                written += entryBytes;
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            return (info, null);
        }
        catch (InvalidDataException) { ct.ThrowIfCancellationRequested(); return (null, "The theme package is damaged or incomplete."); }
        catch (IOException ex) when (ex is not DirectoryNotFoundException)
        { ct.ThrowIfCancellationRequested(); return (null, "The theme package could not be unpacked: " + ex.GetType().Name + "."); }
        catch (UnauthorizedAccessException)
        { ct.ThrowIfCancellationRequested(); return (null, "The theme package could not be unpacked (access denied)."); }
    }

    internal static async Task<(long Bytes, string? Error)> CopyEntryAsync(Stream input, Stream output, byte[] buffer,
        long declared, long archiveBytesLeft, CancellationToken ct)
    {
        long written = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0) break;
            // Check decompressed bytes before writing, independently from the central directory.
            if (read > MaxEntryBytes - written || read > declared - written || read > archiveBytesLeft - written)
                return (written, "The theme package is larger than it declared and was refused.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            written += read;
        }
        return written == declared
            ? (written, null)
            : (written, "The theme package is damaged (a file is shorter than declared).");
    }

}

/// <summary>
/// The only edit PaRuX ever makes to Playnite's configuration: replace the value of the top-level "Theme" property in
/// fullscreenConfig.json, byte for byte everywhere else (formatting, BOM and every other setting are preserved).
/// </summary>
internal static class PlayniteThemeConfig
{
    internal const string FileName = "fullscreenConfig.json";
    internal const long MaxBytes = 4 * 1024 * 1024;
    private static readonly Regex SafeThemeName = new(@"^[A-Za-z0-9_.\-]{1,128}$", RegexOptions.Compiled);

    internal static bool IsSafeThemeName(string? name) => name is not null && SafeThemeName.IsMatch(name);

    public static string FilePath(string dataFolder) => Path.Combine(dataFolder, FileName);

    private static (int Start, int End)? FindThemeValue(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) return null;
        int bomLength = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            var reader = new Utf8JsonReader(bytes.AsSpan(bomLength), new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            (int Start, int End)? match = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                    return reader.Read() ? null : match; // Reject data beyond the one complete configuration object.
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("Theme"))
                {
                    if (match is not null || !reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                    int end = bomLength + (int)reader.BytesConsumed;
                    int start = bomLength + (int)reader.TokenStartIndex;
                    match = (start, end);
                }
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads the selected Fullscreen theme without writing anything.</summary>
    public static (bool Readable, string? Theme) Read(string configFile)
        => ReadSnapshot(configFile) is { } bytes ? ReadTheme(bytes) : (false, null);

    internal static (bool Readable, string? Theme) ReadTheme(byte[] bytes)
    {
        try
        {
            var span = FindThemeValue(bytes);
            if (span is null) return (false, null);
            using JsonDocument doc = JsonDocument.Parse(bytes.AsMemory(span.Value.Start, span.Value.End - span.Value.Start));
            return (true, doc.RootElement.GetString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return (false, null); }
    }

    internal static byte[]? ReadSnapshot(string configFile)
    {
        try
        {
            using var input = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = input.Length;
            if (length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            return input.Length == length && input.ReadByte() == -1 ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The new file content with only the Theme value replaced, or null when the file has no top-level string "Theme".</summary>
    public static byte[]? WithTheme(byte[] original, string theme)
    {
        if (!IsSafeThemeName(theme)) return null;
        var span = FindThemeValue(original);
        if (span is null) return null;
        byte[] value = JsonSerializer.SerializeToUtf8Bytes(theme);
        var result = new byte[original.Length - (span.Value.End - span.Value.Start) + value.Length];
        Buffer.BlockCopy(original, 0, result, 0, span.Value.Start);
        Buffer.BlockCopy(value, 0, result, span.Value.Start, value.Length);
        Buffer.BlockCopy(original, span.Value.End, result, span.Value.Start + value.Length, original.Length - span.Value.End);
        return result;
    }
}
