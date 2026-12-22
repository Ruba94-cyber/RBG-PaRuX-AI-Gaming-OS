namespace PaRuX.Contracts;

/// <summary>An indexed document the owner pinned into a workspace's prompt.</summary>
public sealed class PinnedDocumentRef
{
    // Exact pins only store an opaque non-basename Name. Legacy Core cannot
    // save it as a named pin or find it in an ordinary basename lookup.
    public string Name { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExactDisplayName { get; set; }
}

public static class WorkspaceIndexedPinIdentity
{
    private const string LegacyPrefix = "/@parux-indexed-pin/v1/";
    private const string ProjectionPrefix = "/@parux-indexed-pin/v2/";
    public static bool IsPlainName(string? name) =>
        name is { Length: > 0 and <= 260 } && !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\']) < 0;

    public static string Build(long fileId, string fingerprint) =>
        BuildKey(LegacyPrefix, fileId, fingerprint);

    public static string BuildProjectionBound(long fileId, string fingerprint) =>
        BuildKey(ProjectionPrefix, fileId, fingerprint);

    private static string BuildKey(string prefix, long fileId, string fingerprint) =>
        prefix + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + fingerprint;

    public static bool TryRead(string? key, out long fileId, out string? fingerprint) =>
        TryRead(key, out fileId, out fingerprint, out _);

    public static bool TryRead(string? key, out long fileId, out string? fingerprint, out bool projectionBound)
    {
        fileId = 0;
        fingerprint = null;
        projectionBound = false;
        if (key is null || key.Length > ProjectionPrefix.Length + 84) return false;
        string? prefix = key.StartsWith(ProjectionPrefix, StringComparison.Ordinal) ? ProjectionPrefix
            : key.StartsWith(LegacyPrefix, StringComparison.Ordinal) ? LegacyPrefix : null;
        if (prefix is null) return false;
        int separator = key.IndexOf('/', prefix.Length);
        if (separator <= prefix.Length || key.Length - separator != 65
            || !long.TryParse(key.AsSpan(prefix.Length, separator - prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long id) || id <= 0
            || key[prefix.Length] == '0') return false;
        string digest = key[(separator + 1)..];
        if (!digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        fileId = id;
        fingerprint = digest;
        projectionBound = prefix == ProjectionPrefix;
        return true;
    }

    public static string DisplayName(PinnedDocumentRef pin) =>
        pin.ExactDisplayName is { } display && IsPlainName(display) ? display
        : IsPlainName(pin.Name) ? pin.Name : "Indexed document";
}

/// <summary>Per-workspace (Project) chat settings: a system prompt template with safe variables and pinned documents under a token budget.</summary>
public sealed class ProjectChatSettingsDto
{
    public string ProjectId { get; set; } = string.Empty;
    /// <summary>Template as typed by the owner, e.g. "Today is {date}. You help with {workspace}."</summary>
    public string SystemPromptTemplate { get; set; } = string.Empty;
    public List<PinnedDocumentRef> PinnedDocuments { get; set; } = new();
    public int PinBudgetTokens { get; set; } = 2_000;
    public DateTime UpdatedUtc { get; set; }
}

public sealed class PinnedDocumentStatusDto
{
    public string Name { get; set; } = string.Empty;
    public bool Included { get; set; }
    public bool Truncated { get; set; }
    public int Tokens { get; set; }
    /// <summary>Null for a complete included pin, otherwise a bounded problem or truncation code.</summary>
    public string? Problem { get; set; }
}

/// <summary>What the settings resolve to right now, so the UI can preview them and warn honestly.</summary>
public sealed class ProjectChatSettingsPreviewDto
{
    public string ExpandedSystemPrompt { get; set; } = string.Empty;
    public List<string> UnknownVariables { get; set; } = new();
    public List<PinnedDocumentStatusDto> Pins { get; set; } = new();
    public int PinBudgetTokens { get; set; }
    public int PinUsedTokens { get; set; }
    public bool PinExceedsBudget { get; set; }
    public bool PinTokensEstimated { get; set; }
    /// <summary>English warning text for the pin plan, or null. The desktop localises from the structured fields.</summary>
    public string? PinWarning { get; set; }
}

public sealed class ProjectChatSettingsResponse
{
    public ProjectChatSettingsDto Settings { get; set; } = new();
    public ProjectChatSettingsPreviewDto Preview { get; set; } = new();
}

public sealed class PinnableDocumentDto
{
    public string Name { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    /// <summary>Opaque exact index reference. Never use as a display name.</summary>
    public string? ExactPinName { get; set; }
    /// <summary>Bounded owner-only transient picker label; do not persist or inject into prompts.</summary>
    public string? PickerLabel { get; set; }
}
