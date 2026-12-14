using System.Globalization;

namespace PaRuX.Server;

/// <summary>Preparation only, not a process or network isolation claim. Private comic rendering
/// will require a separately managed runtime, positively observed containment flags, and a fresh
/// attempt directory outside the ordinary media/runtime roots.</summary>
internal sealed record PrivateComicComfyLaunchPlan(
    string PythonPath, string WorkingDirectory, IReadOnlyList<string> Arguments,
    string PrivateInput, string PrivateOutput, string PrivateTemp, string PrivateUser);

internal static class PrivateComicComfyLaunchPlanner
{
    private static readonly string[] RequiredFlags =
    [
        "--listen", "--port", "--base-directory", "--input-directory", "--output-directory",
        "--temp-directory", "--user-directory", "--disable-auto-launch", "--preview-method",
        "--disable-metadata", "--disable-all-custom-nodes", "--disable-api-nodes", "--disable-assets"
    ];

    internal static PrivateComicComfyLaunchPlan? ForWindows(
        string runtimeRoot, string attemptRoot, string ordinaryMediaRoot, int reservedPort, ComfyCapabilities capabilities)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // A network-mapped drive can have a fully qualified drive-letter path.
            string? volume = Path.GetPathRoot(attemptRoot);
            if (volume is not { Length: 3 } || volume[1] != ':'
                || !string.Equals(volume, Path.GetPathRoot(runtimeRoot), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(volume, Path.GetPathRoot(ordinaryMediaRoot), StringComparison.OrdinalIgnoreCase)
                || new DriveInfo(volume).DriveType != DriveType.Fixed)
                return null;
            return Plan(runtimeRoot, attemptRoot, ordinaryMediaRoot, reservedPort, capabilities);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    // Purely prepares a fixed argument vector from local observations. No directory creation, Python,
    // shell, port allocation, environment settings, networking or media submission occur here.
    internal static PrivateComicComfyLaunchPlan? Plan(
        string runtimeRoot, string attemptRoot, string ordinaryMediaRoot, int reservedPort, ComfyCapabilities capabilities)
    {
        if (reservedPort is < 1024 or > 65_535 || reservedPort == 8188
            || !RequiredFlags.All(flag => capabilities.Flags.Contains(flag, StringComparer.Ordinal))) return null;
        try
        {
            if (NormalizePrivateDirectory(runtimeRoot) is not { } runtime
                || NormalizePrivateDirectory(attemptRoot) is not { } attempt
                || NormalizePrivateDirectory(ordinaryMediaRoot) is not { } ordinary
                || Overlap(runtime, attempt) || Overlap(runtime, ordinary) || Overlap(attempt, ordinary))
                return null;

            string application = Path.Combine(runtime, "ComfyUI");
            string python = Path.Combine(runtime, "python_embeded", "python.exe");
            string script = Path.Combine(application, "main.py");
            if (!OrdinaryFile(python) || !OrdinaryFile(script)
                || !Absent(Path.Combine(application, "extra_model_paths.yaml"))
                || Directory.EnumerateFileSystemEntries(attempt).Any())
                return null;

            // An existing artifact/cache can be mistaken for this attempt's output;
            // require fresh leaves and never silently reuse or clean them here.
            string input = Path.Combine(attempt, "input");
            string output = Path.Combine(attempt, "output");
            string temp = Path.Combine(attempt, "temp");
            string user = Path.Combine(attempt, "user");

            string[] args =
            [
                "-E", "-s", "-B", script, "--listen", "127.0.0.1", "--port", reservedPort.ToString(CultureInfo.InvariantCulture),
                "--base-directory", attempt, "--input-directory", input, "--output-directory", output,
                "--temp-directory", temp, "--user-directory", user, "--disable-auto-launch", "--preview-method", "none",
                "--disable-metadata", "--disable-all-custom-nodes", "--disable-api-nodes", "--disable-assets"
            ];
            return new(python, attempt, Array.AsReadOnly(args), input, output, temp, user);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? NormalizePrivateDirectory(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\", StringComparison.Ordinal)
            || value.StartsWith("//", StringComparison.Ordinal)) return null;
        string absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        string? root = Path.GetPathRoot(absolute);
        if (root is null || string.Equals(root, absolute, StringComparison.OrdinalIgnoreCase)) return null;
        for (DirectoryInfo? parent = new(absolute); parent is not null; parent = parent.Parent)
        {
            FileAttributes info = File.GetAttributes(parent.FullName);
            if (!info.HasFlag(FileAttributes.Directory) || UnsafeAttributes(info)) return null;
        }
        return absolute;
    }

    private static bool OrdinaryFile(string path)
    {
        if (Path.GetDirectoryName(path) is not { } parent || NormalizePrivateDirectory(parent) is null) return false;
        FileAttributes info = File.GetAttributes(path);
        return !info.HasFlag(FileAttributes.Directory) && !UnsafeAttributes(info) && new FileInfo(path).Length > 0;
    }

    private static bool Absent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static bool UnsafeAttributes(FileAttributes info) => (info &
        (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline | (FileAttributes)0x00440000)) != 0;

    // Be conservative across volumes and case aliases. Reparse points are separately refused.
    private static bool Overlap(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase)
        || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
