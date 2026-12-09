using System.Text.Json;

namespace PaRuX.Contracts;

/// <summary>Presentation of observed per-user registry values, not proof of controller input behavior.</summary>
public enum GameBarBlockReadback
{
    Unavailable,
    NoVerifiedBlock,
    RestorePointUnreadable,
    SettingsMismatch,
    SettingsMatch
}

public static class GameBarBlockReadbackPolicy
{
    public static GameBarBlockReadback Read(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object || status.GetPropertyCount() > 12)
            return GameBarBlockReadback.Unavailable;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in status.EnumerateObject())
            if (!fields.Add(property.Name)) return GameBarBlockReadback.Unavailable;

        if (!TryBoolean(status, "applied", out bool recorded)
            || !TryBoolean(status, "restorePointReadable", out bool readable)
            || !TryBoolean(status, "currentValuesMatch", out bool match)
            || (match && (!recorded || !readable)))
            return GameBarBlockReadback.Unavailable;

        if (!readable) return GameBarBlockReadback.RestorePointUnreadable;
        if (!recorded) return GameBarBlockReadback.NoVerifiedBlock;
        return match ? GameBarBlockReadback.SettingsMatch : GameBarBlockReadback.SettingsMismatch;
    }

    private static bool TryBoolean(JsonElement source, string name, out bool value)
    {
        value = false;
        if (!source.TryGetProperty(name, out JsonElement field)
            || field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = field.GetBoolean();
        return true;
    }
}
