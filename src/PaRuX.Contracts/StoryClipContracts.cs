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
