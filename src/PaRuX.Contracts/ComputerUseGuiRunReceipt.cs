using System.Text.Json.Serialization;

namespace PaRuX.Services;

/// <summary>
/// Redacted, machine-readable Computer Use run summary, not a user-goal PASS.
/// Every property is a fixed string, boolean or bounded integer.
/// </summary>
internal sealed class ComputerUseGuiRunReceipt
{
    internal const string LocalLaunchDispatchReason = "local_launch_dispatch";

    public int SchemaVersion { get; init; }
    public string Outcome { get; init; } = string.Empty;
    public string ReasonCode { get; init; } = string.Empty;
    public string Assurance { get; init; } = string.Empty;
    public bool GuiTestRequired { get; init; }
    public bool GoalReported { get; init; }
    public int ActionsAttempted { get; init; }
    public int ActionsDelivered { get; init; }
    // Additive and absent from legacy or incomplete traces. Absence does not imply no dispatch.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? ActionDeliveryOrdinalMask { get; init; }
    public int UiAssertionsPassed { get; init; }
    public int UiAssertionsFailed { get; init; }
    public int FinalReadbackChecks { get; init; }
    public int FinalReadbackFailures { get; init; }
    public int FinalDistinctControlsVerified { get; init; }
    public int FinalDistinctWindowsVerified { get; init; }
    public int StepsTaken { get; init; }
    public bool FinalControlReadbackVerified { get; init; }
    public bool ReadyForIndependentVerifier { get; init; }
}
