namespace PaRuX.Contracts;

/// <summary>Opaque storyboard and scene revision identities, not paths or media credentials.</summary>
public sealed record StoryClipBinding(string ScopeId, string RevisionId);

/// <summary>One desktop-owned job and the exact local clip expected in its position.</summary>
public sealed record StoryClipCheckItem(string JobId, string RevisionId, string StartImageSha256, string OutputSha256);

/// <summary>The saved storyboard order. Core never accepts paths from the caller.</summary>
public sealed record StoryClipCheckRequest(string ScopeId, List<StoryClipCheckItem> Clips)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeSubmittedVideoRoute { get; init; }
}

/// <summary>Verified clip witness; there is deliberately no filesystem path or media content.</summary>
public sealed record StoryClipCheckReceipt(string JobId, string RevisionId, long SizeBytes, string Sha256)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StorySubmittedVideoRoute? SubmittedVideoRoute { get; init; }
}

/// <summary>Submitted graph literals and a recorded build label, not model bytes or execution attestation.</summary>
public sealed record StorySubmittedVideoRoute(string Primary,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    string? Secondary, string BuildTag, string BuildVariant)
{
    public bool HasSafeLabels() => IsCheckpoint(Primary) && (Secondary is null
        || IsCheckpoint(Secondary) && Secondary.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Primary, Secondary, StringComparison.OrdinalIgnoreCase))
        && IsLabel(BuildTag, 64) && IsLabel(BuildVariant, 64)
        && !string.Equals(BuildTag, "legacy", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(BuildVariant, "legacy", StringComparison.OrdinalIgnoreCase);

    private static bool IsCheckpoint(string? value) => IsLabel(value, 160)
        && (value!.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase));

    private static bool IsLabel(string? value, int bound) => value is { Length: > 0 } && value.Length <= bound
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}

public sealed record StoryClipCheckResult(string Status, IReadOnlyList<StoryClipCheckReceipt> Clips);

/// <summary>Fixed, silent derived montage mode. It is not a request path or an executable option.</summary>
public static class StoryFadeJoinContract
{
    public const string HeaderName = "X-PaRuX-Story-Fade-Joins";
    public const string Mode = "fade-black-4-v1";
}

/// <summary>Normalized local PCM tied to one verified scene revision, not a path or a model instruction.</summary>
public sealed record StoryNarrationClipInput(string RevisionId, string Sha256, byte[] Wave);

/// <summary>Explicit narrated export; the existing story clip request continues to mean silent export.</summary>
public sealed record StoryNarratedExportRequest(StoryClipCheckRequest Selection, List<StoryNarrationClipInput> Narration)
{
    public const string NarrationHoldHeader = "X-PaRuX-Story-Last-Frame";
    public const string NarrationHoldMode = "last-frame-v1";

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HoldLastFrameForNarration { get; init; }

    public const int MaximumNarrationBytes = 4 * 1024 * 1024;
    public const int MaximumJsonBytes = 6 * 1024 * 1024;
}

/// <summary>Recover one completed clip without submitting or restarting a media job.</summary>
public sealed record StoryClipRecoveryRequest(string ScopeId, string JobId, string RevisionId, string StartImageSha256)
{
    public const long MaximumBytes = 128L * 1024 * 1024;
}
