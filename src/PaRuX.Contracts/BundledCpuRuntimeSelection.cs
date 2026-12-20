using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PaRuX.Contracts;

public enum CorporateCpuBundleState { Missing, Present, Incomplete, Unconfirmed }

/// <summary>An exact path/size/time observation, not executable trust or native launch evidence.</summary>
public sealed record CorporateCpuBundleObservation(
    CorporateCpuBundleState State, string? Directory = null, long Bytes = 0, long LastWriteUtcTicks = 0)
{
    // A consistency witness for the selected fixed package members, not signature or loader proof.
    internal string? FileSetWitness { get; init; }

    public const string MissingRecovery = "The Corporate CPU bundle is missing.";
    public const string IncompleteRecovery = "The selected Corporate CPU bundle is incomplete.";
    public const string UnconfirmedRecovery = "The selected Corporate CPU bundle could not be verified.";
    public const string ChangedRecovery = "The selected Corporate CPU bundle changed before launch.";

    public string RecoveryMessage => State switch
    {
        CorporateCpuBundleState.Missing => MissingRecovery,
        CorporateCpuBundleState.Incomplete => IncompleteRecovery,
        _ => UnconfirmedRecovery
    };

    public bool MatchesRunnableBundle(CorporateCpuBundleObservation current) =>
        State == CorporateCpuBundleState.Present && Directory is not null && Equals(current);
}

/// <summary>Read-only resolution of the same packaged CPU candidate for Core and preflight.</summary>
public static class BundledCpuRuntimeSelection
{
    public static string? FindDirectory(string runtimeRoot, string executableName)
    {
        if (!Directory.Exists(runtimeRoot)) return null;
        return Directory.EnumerateDirectories(runtimeRoot, "llama.cpp-*-cpu")
            .Where(dir => File.Exists(Path.Combine(dir, executableName)))
            .OrderByDescending(dir => ParseBuildNumber(Path.GetFileName(dir)) ?? -1)
            .ThenByDescending(dir => dir, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public const int MinimumCorporateExecutableBytes = 4096;
    // The existing build-corporate-lite.ps1 post-copy contract for its CPU directory.
    // These are not a list of all imports or a claim that the Windows loader can run.
    internal static IReadOnlyList<string> CorporateWindowsCpuMembers { get; } = Array.AsReadOnly(new[]
    {
        "llama-server.exe", "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll"
    });

    /// <summary>Apply the existing minimum to the same selected Corporate bundle.
    /// Skip an ordinary directory with a genuinely absent executable, but never
    /// silently replace an unconfirmed, offline, redirected, or incomplete candidate.</summary>
    public static CorporateCpuBundleObservation ObserveCorporate(string runtimeRoot, string executableName) =>
        ObserveCorporate(runtimeRoot, executableName, File.GetAttributes,
            OperatingSystem.IsWindows() && executableName == "llama-server.exe" ? LocalDepthPackStorage.ObserveCorporateCpuFiles : null);

    internal static CorporateCpuBundleObservation ObserveCorporate(string runtimeRoot, string executableName,
        Func<string, FileAttributes> readAttributes,
        Func<string, CorporateCpuBundleObservation>? observeWindowsFiles = null)
    {
        if (executableName is not ("llama-server.exe" or "llama-server"))
            return new(CorporateCpuBundleState.Unconfirmed);
        try
        {
            runtimeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeRoot));
            if (observeWindowsFiles is not null && CorporateModelImportPolicy.GetApprovedLocalPath(runtimeRoot) != runtimeRoot)
                return new(CorporateCpuBundleState.Unconfirmed);
            var root = CorporatePackagePathObservation.InspectDirectoryChain(runtimeRoot, readAttributes);
            if (root == DirectoryObservation.Missing) return new(CorporateCpuBundleState.Missing);
            if (root != DirectoryObservation.Ordinary) return new(CorporateCpuBundleState.Unconfirmed);

            foreach (var group in Directory.EnumerateFileSystemEntries(runtimeRoot, "llama.cpp-*-cpu")
                .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Max(entry => ParseBuildNumber(Path.GetFileName(entry)) ?? -1))
                .ThenByDescending(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                // Distinct entries can have Windows-equivalent directory names on
                // case-sensitive storage. Ordering cannot resolve package identity.
                if (group.Skip(1).Any())
                    return new(CorporateCpuBundleState.Unconfirmed);
                string candidate = group.Single();
                FileAttributes folder = readAttributes(candidate);
                if ((folder & CorporatePackagePathObservation.UnavailableLocalPath) != 0
                    || (folder & FileAttributes.Directory) == 0)
                    return new(CorporateCpuBundleState.Unconfirmed);

                // On Windows resolve presence, names and the whole required set
                // only after the existing path guard holds the candidate ancestry.
                if (executableName == "llama-server.exe" && observeWindowsFiles is not null)
                {
                    var observed = observeWindowsFiles(candidate);
                    if (observed.State == CorporateCpuBundleState.Missing) continue;
                    return observed;
                }

                string executable = Path.Combine(candidate, executableName);
                if (executableName == "llama-server.exe")
                {
                    var spelling = InspectFixedMemberName(candidate, executableName);
                    if (spelling == DirectoryObservation.Missing) continue;
                    if (spelling != DirectoryObservation.Ordinary) return new(CorporateCpuBundleState.Unconfirmed);
                }
                FileAttributes attributes;
                try { attributes = readAttributes(executable); }
                catch (FileNotFoundException)
                {
                    if (executableName == "llama-server.exe") return new(CorporateCpuBundleState.Unconfirmed);
                    continue;
                }
                if ((attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                    return new(CorporateCpuBundleState.Unconfirmed);

                if (executableName == "llama-server.exe")
                    return ObserveFixedCpuFilesByMetadata(candidate, readAttributes);

                var file = new FileInfo(executable);
                long bytes = file.Length;
                return bytes < MinimumCorporateExecutableBytes ? new(CorporateCpuBundleState.Incomplete)
                    : new(CorporateCpuBundleState.Present, candidate, bytes, file.LastWriteTimeUtc.Ticks);
            }
            return new(CorporateCpuBundleState.Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(CorporateCpuBundleState.Unconfirmed);
        }
    }

    internal static DirectoryObservation InspectFixedMemberName(string directory, string leaf)
    {
        if (!CorporateWindowsCpuMembers.Contains(leaf, StringComparer.Ordinal)) return DirectoryObservation.Unconfirmed;
        // Look up only the fixed leaf, retaining at most two case-equivalent
        // results. Do not select either spelling when Windows identity is ambiguous.
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };
        using var matches = Directory.EnumerateFileSystemEntries(directory, leaf, options).GetEnumerator();
        if (!matches.MoveNext()) return DirectoryObservation.Missing;
        return Path.GetFileName(matches.Current) == leaf && !matches.MoveNext()
            ? DirectoryObservation.Ordinary : DirectoryObservation.Unconfirmed;
    }

    // Portable fixture observation. Production Windows takes the independent
    // held handle path; this never opens file contents on another host.
    private static CorporateCpuBundleObservation ObserveFixedCpuFilesByMetadata(
        string candidate, Func<string, FileAttributes> readAttributes)
    {
        var stamp = new StringBuilder(160);
        long executableBytes = 0, executableWrite = 0;
        foreach (string leaf in CorporateWindowsCpuMembers)
        {
            string path = Path.Combine(candidate, leaf);
            var spelling = InspectFixedMemberName(candidate, leaf);
            if (spelling == DirectoryObservation.Missing && leaf != "llama-server.exe")
                return new(CorporateCpuBundleState.Incomplete);
            if (spelling != DirectoryObservation.Ordinary) return new(CorporateCpuBundleState.Unconfirmed);
            FileAttributes attributes = readAttributes(path);
            if ((attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                return new(CorporateCpuBundleState.Unconfirmed);
            var file = new FileInfo(path);
            long bytes = file.Length, write = file.LastWriteTimeUtc.Ticks;
            if (bytes < (leaf == "llama-server.exe" ? MinimumCorporateExecutableBytes : 1))
                return new(CorporateCpuBundleState.Incomplete);
            stamp.Append(CultureInfo.InvariantCulture, $"{bytes}:{write};");
            if (leaf == "llama-server.exe") (executableBytes, executableWrite) = (bytes, write);
        }
        return new(CorporateCpuBundleState.Present, candidate, executableBytes, executableWrite)
        { FileSetWitness = stamp.ToString() };
    }

    /// <summary>"b10549", "llama.cpp-b10549-cuda12.4" or "10549" to 10549; null when no build number is present.</summary>
    public static int? ParseBuildNumber(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        Match match = Regex.Match(tag, @"(?:^|[^0-9A-Za-z])b?(\d{3,6})(?:$|[^0-9])", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out int number) ? number : null;
    }
}
