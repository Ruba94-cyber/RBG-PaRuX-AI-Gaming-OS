namespace PaRuX.Contracts;

/// <summary>A saved opt-in with a point-in-time listener observation. Active is unknown for an older Core.</summary>
public sealed record WatchedFolderStatusDto(string Id, bool? Active);

/// <summary>Listener state observed at the end of an explicit settings change.</summary>
public sealed record WatchedFolderChangeDto(bool? Watching);
