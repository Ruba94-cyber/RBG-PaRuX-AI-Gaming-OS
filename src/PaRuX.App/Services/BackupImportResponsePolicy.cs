using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class BackupImportResponsePolicy
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false
    };
    internal const int MaximumResponseCharacters = 32_768;

    // Current Core serializes all of these fields, including zero counts.
    // These are the fields shown to the user on the success screen.
    private static readonly string[] DisplayedCounts =
    [
        "conversationCount", "memoryCount", "ragSourceCount", "taskCount",
        "contextGraphEntityCount", "artifactCount", "automationCount", "autopilotRunCount", "evalDatasetCount"
    ];

    internal sealed record SnapshotReceipt(string ArchiveName, IReadOnlyList<string>? MissingStores);
    internal sealed record RestoreSuccessEvidence(BackupImportResult Result, SnapshotReceipt? Snapshot);

    internal static BackupImportResult? ReadSuccess(string json) => ReadSuccessEvidence(json)?.Result;

    internal static RestoreSuccessEvidence? ReadSuccessEvidence(string json) =>
        Read(json, root => !root.EnumerateObject().Any(property =>
                string.Equals(property.Name, "error", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.Null)
            && root.TryGetProperty("success", out JsonElement success)
            && success.ValueKind == JsonValueKind.True
            && root.TryGetProperty("restored", out JsonElement restored)
            && restored.ValueKind == JsonValueKind.Object
            && HasUniqueNames(restored)
            && DisplayedCounts.All(field => restored.TryGetProperty(field, out JsonElement value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0)
            && restored.TryGetProperty("settingsIncluded", out JsonElement settings)
            && settings.ValueKind is JsonValueKind.True or JsonValueKind.False
            && restored.Deserialize<BackupContents>(WireOptions) is { } contents
            ? BuildRestoreSuccess(root, contents) : null);

    private static RestoreSuccessEvidence BuildRestoreSuccess(JsonElement root, BackupContents contents)
    {
        // Optional recovery metadata must not change the confirmed restore
        // outcome. Parse it separately from the required success and counts.
        string? path = ReadOptionalText(root, "rollbackSnapshotPath");
        IReadOnlyList<string>? stores = ReadSnapshotStoreLabels(root);
        var ignored = new List<string>();
        if (root.TryGetProperty("ignoredSecuritySensitive", out JsonElement details)
            && details.ValueKind == JsonValueKind.Array && details.GetArrayLength() <= 100)
            foreach (JsonElement detail in details.EnumerateArray())
                if (detail.ValueKind == JsonValueKind.String
                    && TryGetText(detail) is ("the Internet switch" or "paired devices" or "LAN / Remote Access settings") and string known
                    && !ignored.Contains(known, StringComparer.Ordinal))
                    ignored.Add(known);

        var result = new BackupImportResult
        {
            Success = true, Restored = contents, Message = ReadOptionalText(root, "message") ?? string.Empty,
            RollbackSnapshotPath = path, UnsnapshottableStores = stores?.ToList() ?? new(),
            IgnoredSecuritySensitive = ignored
        };
        return new RestoreSuccessEvidence(result, ReadSnapshotReceipt(path, stores));
    }

    private static SnapshotReceipt? ReadSnapshotReceipt(string? path, IReadOnlyList<string>? stores)
    {
        if (path is not { Length: > 0 }) return null;
        string name = path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
        return IsCanonicalSnapshotArchiveName(name) ? new SnapshotReceipt(name, stores) : null;
    }

    internal static bool IsCanonicalSnapshotArchiveName(string? name)
    {
        const string prefix = "pre-restore-", suffix = "Z.zip", timestamp = "yyyyMMddTHHmmssfff";
        return name is not null && name.StartsWith(prefix, StringComparison.Ordinal)
            && name.EndsWith(suffix, StringComparison.Ordinal)
            && name.Length == prefix.Length + timestamp.Length + suffix.Length
            && DateTime.TryParseExact(name.AsSpan(prefix.Length, timestamp.Length), timestamp,
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    }

    private static IReadOnlyList<string>? ReadSnapshotStoreLabels(JsonElement root)
    {
        if (!root.TryGetProperty("unsnapshottableStores", out JsonElement stores)
            || stores.ValueKind != JsonValueKind.Array || stores.GetArrayLength() > 100)
            return null;

        var labels = new List<string>(stores.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement store in stores.EnumerateArray())
        {
            if (store.ValueKind != JsonValueKind.String || TryGetText(store) is not { } label
                || !IsStoreLabel(label) || !seen.Add(label))
                return null;
            labels.Add(label);
        }

        return labels.AsReadOnly();
    }

    private static string? ReadOptionalText(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? TryGetText(value) : null;

    private static string? TryGetText(JsonElement element)
    {
        try { return element.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    internal static BackupImportRefusal? ReadIncompleteSnapshot(string json) =>
        Read(json, root =>
        {
            if (!root.TryGetProperty("code", out JsonElement code) || code.ValueKind != JsonValueKind.String
                || code.GetString() != BackupImportRefusal.IncompleteRollbackSnapshotCode
                || ReadSnapshotStoreLabels(root) is not { Count: > 0 } labels
                || root.EnumerateObject().Any(ContradictsRefusal))
                return null;

            // Do not retain response text in exceptions or the confirmation UI.
            return new BackupImportRefusal
            {
                Error = "Core refused to restore without a complete safety snapshot.",
                UnsnapshottableStores = labels.ToList()
            };
        });

    // A refusal is the only error response that offers a second import.
    // Contradictory completion or recovery evidence cannot authorize that UI.
    private static bool ContradictsRefusal(JsonProperty property) =>
        string.Equals(property.Name, "success", StringComparison.OrdinalIgnoreCase)
            ? property.Value.ValueKind != JsonValueKind.False
            : (string.Equals(property.Name, "restored", StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name, "rollbackSnapshotPath", StringComparison.OrdinalIgnoreCase))
                && property.Value.ValueKind != JsonValueKind.Null;

    private static T? Read<T>(string json, Func<JsonElement, T?> read) where T : class
    {
        if (json.Length is 0 or > MaximumResponseCharacters) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && HasUniqueNames(root) ? read(root) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static bool HasUniqueNames(JsonElement obj)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in obj.EnumerateObject())
            if (!seen.Add(property.Name)) return false;
        return true;
    }

    private static bool IsStoreLabel(string? label) =>
        label is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(label[0])
        && label.Replace(".db", "", StringComparison.Ordinal)
            .All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '(' or ')');
}
