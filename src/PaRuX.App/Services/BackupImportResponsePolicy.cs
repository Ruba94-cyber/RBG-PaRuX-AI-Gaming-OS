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
    private const int MaximumResponseCharacters = 32_768;

    // Current Core serializes all of these fields, including zero counts.
    // These are the fields shown to the user on the success screen.
    private static readonly string[] DisplayedCounts =
    [
        "conversationCount", "memoryCount", "ragSourceCount", "taskCount",
        "contextGraphEntityCount", "artifactCount", "automationCount", "autopilotRunCount", "evalDatasetCount"
    ];

    internal static BackupImportResult? ReadSuccess(string json) =>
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
            ? root.Deserialize<BackupImportResult>(WireOptions) : null);

    internal static BackupImportRefusal? ReadIncompleteSnapshot(string json) =>
        Read(json, root =>
        {
            if (!root.TryGetProperty("code", out JsonElement code) || code.ValueKind != JsonValueKind.String
                || code.GetString() != BackupImportRefusal.IncompleteRollbackSnapshotCode
                || !root.TryGetProperty("unsnapshottableStores", out JsonElement stores)
                || stores.ValueKind != JsonValueKind.Array || stores.GetArrayLength() is < 1 or > 100)
                return null;

            var labels = new List<string>(stores.GetArrayLength());
            foreach (JsonElement store in stores.EnumerateArray())
            {
                if (store.ValueKind != JsonValueKind.String || store.GetString() is not { } label || !IsStoreLabel(label))
                    return null;
                labels.Add(label);
            }

            // Do not retain response text in exceptions or the confirmation UI.
            return new BackupImportRefusal
            {
                Error = "Core refused to restore without a complete safety snapshot.",
                UnsnapshottableStores = labels
            };
        });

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
