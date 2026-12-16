namespace PaRuX.Contracts;

/// <summary>One line of the local audit log. <see cref="Hash"/> covers every other field plus <see cref="PreviousHash"/>.</summary>
public sealed class AuditEntry
{
    public long Sequence { get; set; }
    public DateTime TimestampUtc { get; set; }
    /// <summary>Short machine name, e.g. "plugin.install".</summary>
    public string Action { get; set; } = string.Empty;
    /// <summary>What it applied to (a plugin id, a setting name). Never a secret, a path to private data or message content.</summary>
    public string Subject { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string PreviousHash { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
}

/// <summary>Fixed local scan failure evidence; entry data and exception text are not part of this outcome.</summary>
public enum AuditVerificationFailureKind
{
    BrokenChain = 1,
    UnreadableRecords = 2,
    CheckpointMismatch = 3,
    CheckpointChangedDuringRead = 4,
    StorageUnavailable = 5,
}

public sealed class AuditVerification
{
    public bool Intact { get; set; }
    /// <summary>True when the local checkpoint matches the last entry. False for legacy or interrupted checkpoint publication.</summary>
    public bool Checkpointed { get; set; }
    /// <summary>Failed best-effort writes observed by this Core process; resets on restart.</summary>
    public long ObservedWriteFailures { get; set; }
    public int Entries { get; set; }
    /// <summary>Sequence number of the first entry that does not match, or null when the chain is intact.</summary>
    public long? FirstBrokenSequence { get; set; }
    /// <summary>Absent on a successful scan and on older Core responses.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AuditVerificationFailureKind? FailureKind { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>Verification and the bounded rows from the same local log observation.</summary>
public sealed record AuditReviewedSnapshot(AuditVerification Verification, IReadOnlyList<AuditEntry> Recent);
