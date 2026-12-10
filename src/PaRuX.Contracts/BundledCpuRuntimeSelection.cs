using System.Text.RegularExpressions;

namespace PaRuX.Contracts;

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

    /// <summary>"b10549", "llama.cpp-b10549-cuda12.4" or "10549" to 10549; null when no build number is present.</summary>
    public static int? ParseBuildNumber(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        Match match = Regex.Match(tag, @"(?:^|[^0-9A-Za-z])b?(\d{3,6})(?:$|[^0-9])", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out int number) ? number : null;
    }
}
