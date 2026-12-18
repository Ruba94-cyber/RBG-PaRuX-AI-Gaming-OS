using System.Text.RegularExpressions;

namespace PaRuX.Contracts;

public enum CorporateCpuBundleState { Missing, Present, Incomplete, Unconfirmed }

/// <summary>An exact path/size/time observation, not executable trust or native launch evidence.</summary>
public sealed record CorporateCpuBundleObservation(
    CorporateCpuBundleState State, string? Directory = null, long Bytes = 0, long LastWriteUtcTicks = 0)
{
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

/// <summary>Filesystem-only resolution of the same packaged CPU candidate for Core and preflight.</summary>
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

    /// <summary>Apply the existing minimum to the same selected Corporate bundle.
    /// Skip an ordinary directory with a genuinely absent executable, but never
    /// silently replace an unconfirmed, offline, redirected, or incomplete candidate.</summary>
    public static CorporateCpuBundleObservation ObserveCorporate(string runtimeRoot, string executableName) =>
        ObserveCorporate(runtimeRoot, executableName, File.GetAttributes);

    internal static CorporateCpuBundleObservation ObserveCorporate(string runtimeRoot, string executableName,
        Func<string, FileAttributes> readAttributes)
    {
        if (executableName is not ("llama-server.exe" or "llama-server"))
            return new(CorporateCpuBundleState.Unconfirmed);
        try
        {
            runtimeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeRoot));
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

                string executable = Path.Combine(candidate, executableName);
                FileAttributes attributes;
                try { attributes = readAttributes(executable); }
                catch (FileNotFoundException) { continue; }
                if ((attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                    return new(CorporateCpuBundleState.Unconfirmed);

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

    /// <summary>"b10549", "llama.cpp-b10549-cuda12.4" or "10549" to 10549; null when no build number is present.</summary>
    public static int? ParseBuildNumber(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        Match match = Regex.Match(tag, @"(?:^|[^0-9A-Za-z])b?(\d{3,6})(?:$|[^0-9])", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out int number) ? number : null;
    }
}
