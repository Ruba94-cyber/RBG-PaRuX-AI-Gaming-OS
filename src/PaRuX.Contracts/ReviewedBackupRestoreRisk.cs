using System.Text.Json;

namespace PaRuX.Contracts;

/// <summary>One explicit desktop review of a specific archive and a specific set
/// of stores that could not be saved for rollback. No authority comes from the
/// object alone; Core must independently observe the same archive and failures.</summary>
internal sealed class ReviewedBackupRestoreRisk
{
    internal const string Route = "/api/v2/backup/import-reviewed-risk";
    internal const string HeaderName = "X-PaRuX-Reviewed-Restore-Risk";
    internal const int MaximumHeaderLength = 1024;
    private static readonly HashSet<string> KnownStores = new(StringComparer.Ordinal)
    {
        "conversation history (conversations.db)", "Memory (memory.db)", "RAG folder configuration",
        "orchestrator.db", "context-graph.db", "artifacts.db", "automations.db", "autopilot.db",
        "eval.db", "adapters.db", "autolab.db", "workflows.db", "capability-profiles.db",
        "model-benchmarks.db", "skills.db"
    };

    private ReviewedBackupRestoreRisk(string digest, string[] stores)
    {
        ArchiveSha256 = digest;
        UnsnapshottableStores = Array.AsReadOnly(stores);
    }

    internal string ArchiveSha256 { get; }
    internal IReadOnlyList<string> UnsnapshottableStores { get; }

    internal static ReviewedBackupRestoreRisk? Create(string digest, IReadOnlyList<string> stores)
    {
        if (digest.Length != 64 || digest.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || stores.Count is 0 || stores.Count > KnownStores.Count)
            return null;
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (string store in stores)
            if (!KnownStores.Contains(store) || !distinct.Add(store)) return null;
        return new(digest, distinct.Order(StringComparer.Ordinal).ToArray());
    }

    internal bool MatchesSnapshot(IReadOnlyList<string> freshStores) =>
        Create(ArchiveSha256, freshStores) is { } fresh
        && UnsnapshottableStores.SequenceEqual(fresh.UnsnapshottableStores, StringComparer.Ordinal);

    internal string Encode() => JsonSerializer.Serialize(new
    {
        version = 1, archiveSha256 = ArchiveSha256, unsnapshottableStores = UnsnapshottableStores
    });

    internal static ReviewedBackupRestoreRisk? Decode(string? header)
    {
        if (header is not { Length: > 0 and <= MaximumHeaderLength }) return null;
        try
        {
            using var doc = JsonDocument.Parse(header, new JsonDocumentOptions
                { AllowDuplicateProperties = false, MaxDepth = 3 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 3
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int v) || v != 1
                || !root.TryGetProperty("archiveSha256", out var digest) || digest.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("unsnapshottableStores", out var stores) || stores.ValueKind != JsonValueKind.Array
                || stores.GetArrayLength() is 0 || stores.GetArrayLength() > KnownStores.Count)
                return null;

            var labels = new List<string>();
            foreach (var store in stores.EnumerateArray())
            {
                if (store.ValueKind != JsonValueKind.String || store.GetString() is not { } label) return null;
                labels.Add(label);
            }
            return digest.GetString() is { } hash ? Create(hash, labels) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}
