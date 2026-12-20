namespace PaRuX.Contracts;

/// <summary>Opaque storyboard and scene revision identities, not paths or media credentials.</summary>
public sealed record StoryClipBinding(string ScopeId, string RevisionId);

/// <summary>One desktop-owned job and the exact local clip expected in its position.</summary>
public sealed record StoryClipCheckItem(string JobId, string RevisionId, string StartImageSha256, string OutputSha256);

/// <summary>The saved storyboard order. Core never accepts paths from the caller.</summary>
public sealed record StoryClipCheckRequest(string ScopeId, List<StoryClipCheckItem> Clips);

/// <summary>Verified clip witness; there is deliberately no filesystem path or media content.</summary>
public sealed record StoryClipCheckReceipt(string JobId, string RevisionId, long SizeBytes, string Sha256);

public sealed record StoryClipCheckResult(string Status, IReadOnlyList<StoryClipCheckReceipt> Clips);

/// <summary>Normalized local PCM tied to one verified scene revision, not a path or a model instruction.</summary>
public sealed record StoryNarrationClipInput(string RevisionId, string Sha256, byte[] Wave);

/// <summary>Explicit narrated export; the existing story clip request continues to mean silent export.</summary>
public sealed record StoryNarratedExportRequest(StoryClipCheckRequest Selection, List<StoryNarrationClipInput> Narration)
{
    public const int MaximumNarrationBytes = 4 * 1024 * 1024;
    public const int MaximumJsonBytes = 6 * 1024 * 1024;
}

/// <summary>Recover one completed clip without submitting or restarting a media job.</summary>
public sealed record StoryClipRecoveryRequest(string ScopeId, string JobId, string RevisionId, string StartImageSha256)
{
    public const long MaximumBytes = 128L * 1024 * 1024;
}
