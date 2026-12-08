using System.Text.Json;

namespace PaRuX.UITests.Infrastructure;

/// <summary>Allocates a new data directory for each opt-in real app test. The provisioned model
/// and runtime are inputs; no prior app data is cleaned or used to hydrate the new run.</summary>
internal readonly record struct RealUiRunLayout(string DataRoot, string StateRoot)
{
    internal const string MarkerName = ".parux-real-ui-fixture";
    internal const string MarkerVersion = "PaRuX real UI fixture v1";
    private const int MaximumFixtureEntries = 20_000;

    internal static RealUiRunLayout Create(string environmentRoot)
    {
        if (!Path.IsPathFullyQualified(environmentRoot))
            throw new InvalidOperationException("The real UI fixture requires an absolute, provisioned root.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environmentRoot));
        if (SamePath(Path.GetPathRoot(root), root) || (OperatingSystem.IsWindows() && root[0] == (char)92))
            throw new InvalidOperationException("Use an isolated local fixture folder, not a filesystem root or network path.");
        RequirePlainDirectory(root);
        string marker = Path.Combine(root, MarkerName);
        RequirePlainFile(marker, 8192);
        string[] markerLines = File.ReadAllLines(marker);
        if (markerLines.Length != 2 || markerLines[0] != MarkerVersion || !SamePath(markerLines[1], root))
            throw new InvalidOperationException("The real UI fixture marker does not identify this root. Provision a new fixture.");

        string seedData = Path.Combine(root, "data");
        RequirePlainDirectory(seedData);
        string seedConfig = Path.Combine(seedData, "localai-paths.json");
        RequirePlainFile(seedConfig, 8192);
        string localAi = Path.Combine(root, "localai");
        using (JsonDocument seed = JsonDocument.Parse(File.ReadAllText(seedConfig)))
        {
            if (seed.RootElement.ValueKind != JsonValueKind.Object
                || !seed.RootElement.TryGetProperty("Root", out JsonElement entry)
                || entry.ValueKind != JsonValueKind.String
                || !SamePath(entry.GetString(), localAi))
                throw new InvalidOperationException("The real UI fixture must use its copied local AI assets.");
        }
        RequirePlainTree(Path.Combine(localAi, "models"));
        RequirePlainTree(Path.Combine(localAi, "runtime"));

        string runs = Path.Combine(root, "runs");
        Directory.CreateDirectory(runs);
        RequirePlainDirectory(runs);
        string run = Path.Combine(runs, Guid.NewGuid().ToString("N"));
        if (Directory.Exists(run) || File.Exists(run))
            throw new InvalidOperationException("An isolated run directory already existed.");
        string data = Path.Combine(run, "data"), state = Path.Combine(run, "state");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(state);
        RequirePlainDirectory(data);
        RequirePlainDirectory(state);
        using var output = new FileStream(Path.Combine(data, "localai-paths.json"), FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(output, new { Root = localAi });
        return new(data, state);
    }

    private static bool SamePath(string? candidate, string expected) =>
        !string.IsNullOrWhiteSpace(candidate) && Path.IsPathFullyQualified(candidate)
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), expected,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void RequirePlainDirectory(string path)
    {
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("A fixture directory is missing or redirects outside the fixture.");
        }
    }

    private static void RequirePlainFile(string path, long maximumBytes)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > maximumBytes)
            throw new InvalidOperationException("A bounded, ordinary fixture file is required. Provision a new fixture.");
    }

    private static void RequirePlainTree(string root)
    {
        RequirePlainDirectory(root);
        var pending = new Stack<string>();
        pending.Push(root);
        int entries = 0;
        while (pending.TryPop(out string? directory))
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++entries > MaximumFixtureEntries)
                    throw new InvalidOperationException("The copied real UI fixture exceeds its entry limit.");
                FileAttributes attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException("The copied real UI fixture contains a redirected asset.");
                if (attributes.HasFlag(FileAttributes.Directory)) pending.Push(entry);
            }
    }
}
