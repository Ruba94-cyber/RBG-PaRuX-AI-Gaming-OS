using System;
using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>Same-Core recovery status only, without display values, names or process identifiers.</summary>
public sealed record StreamingRecoveryObservation(Guid Revision, string State, bool DisplayRestorePending,
    bool OwnedCleanupPending, bool Recovering)
{
    public const string Route = "/api/v1/gaming/streaming/recovery-reviewed";
    [JsonIgnore]
    public bool CanStop => IsKnown && !Recovering && (State == "Active"
        || (State is "Idle" or "Failed" && (DisplayRestorePending || OwnedCleanupPending)));
    [JsonIgnore]
    public bool IsKnown => Revision != Guid.Empty && State is "Idle" or "Starting" or "Active" or "Stopping" or "Failed";
    [JsonIgnore]
    public bool IsClear => IsKnown && State == "Idle" && !Recovering && !DisplayRestorePending && !OwnedCleanupPending;
}

public sealed record StreamingRecoveryRequest(Guid Revision);
