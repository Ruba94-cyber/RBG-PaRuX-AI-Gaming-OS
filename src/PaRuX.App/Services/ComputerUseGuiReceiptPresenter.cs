using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    internal enum CommandCenterDispatchReviewState { Verified, Unverified, Changed, Unavailable, Retired }

    internal sealed record CommandCenterDispatchReviewResult(CommandCenterDispatchReviewState State,
        ComputerUseRunAttestation.VerifiedActionDispatches? Dispatches = null)
    {
        internal CommandCenterDispatchReview? VerifiedReview { get; init; }
    }

    /// <summary>Bind an explicit read-only signature check to the exact displayed task and current attempt.</summary>
    internal sealed class CommandCenterDispatchReview
    {
        private readonly string _taskId;
        private readonly string _status;
        private readonly string? _verificationStatus;
        private readonly Guid _runId;
        private readonly string _receipt;
        internal bool RequiresActionSignatures { get; }
        internal bool IndependentReviewPending => ComputerUseReceiptObservation.IsIndependentReviewPending(_status, _verificationStatus);
        private readonly string _resultFingerprint;
        private CommandCenterDispatchReview(AgentTaskDto displayed, Guid runId, string receipt, string resultFingerprint, bool requiresActions)
        {
            _taskId = displayed.Id;
            _status = displayed.Status;
            _verificationStatus = displayed.VerificationStatus;
            _runId = runId;
            _receipt = receipt;
            _resultFingerprint = resultFingerprint;
            RequiresActionSignatures = requiresActions;
        }

        // Capture is structural eligibility, not a cryptographic or effect claim.
        // Polling can show it without opening a Windows key or doing another read.
        internal static CommandCenterDispatchReview? Capture(AgentTaskDto displayed)
        {
            if (displayed.Role != "computer-use"
                || !ComputerUseReceiptObservation.IsReviewableStatus(displayed.Status, displayed.VerificationStatus, includePending: true)
                || !Guid.TryParseExact(displayed.Id, "N", out Guid task) || task == Guid.Empty || displayed.Id != task.ToString("N")
                || displayed.ComputerUseRunId is not Guid run || run == Guid.Empty
                || displayed.ResultJson is not { } receipt
                || ComputerUseReceiptObservation.Fingerprint(receipt) is not { } fingerprint
                || ComputerUseGuiReceiptPresenter.BuildTaskLine(displayed) is null)
                return null;
            try
            {
                using var document = JsonDocument.Parse(receipt, new JsonDocumentOptions { AllowDuplicateProperties = false });
                JsonElement root = document.RootElement;
                foreach (JsonProperty entry in root.EnumerateObject())
                    if (IsAlias(entry.Name, "guiRunReceipt") || IsAlias(entry.Name, "guiRunAttestation")
                        || IsAlias(entry.Name, ComputerUseActionDeliveryPolicy.ActionAttestationsField))
                        return null;
                if (!root.TryGetProperty("guiRunAttestation", out JsonElement signature) || signature.ValueKind != JsonValueKind.Object
                    || !signature.TryGetProperty("schemaVersion", out JsonElement version) || !version.TryGetInt32(out int v) || v != 1
                    || !signature.TryGetProperty("runId", out JsonElement signedRun) || signedRun.GetString() != run.ToString("N")
                    || !signature.TryGetProperty("recordedUnixSeconds", out JsonElement recorded)
                    || !recorded.TryGetInt64(out long seconds) || seconds <= 0
                    || !signature.TryGetProperty("signature", out JsonElement encoded) || encoded.GetString() is not { Length: 88 }
                    || System.Linq.Enumerable.Count(signature.EnumerateObject()) != 4)
                    return null;

                JsonElement summary = root.GetProperty("guiRunReceipt");
                // The worker enters Verifying only after staging a complete ready
                // summary. Other active states and non-ready history stay closed.
                if (displayed.Status == AgentTaskStatus.Verifying
                    && (!summary.TryGetProperty("readyForIndependentVerifier", out var ready)
                        || ready.ValueKind != JsonValueKind.True))
                    return null;
                if (!root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
                    || actions.ValueKind == JsonValueKind.Null)
                    return new(displayed, run, receipt, fingerprint, requiresActions: false);

                if (actions.ValueKind != JsonValueKind.Array
                    || actions.GetArrayLength() is <= 0 or > ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
                    || actions.GetArrayLength() != summary.GetProperty("actionsAttempted").GetInt32()
                    || !summary.TryGetProperty("actionDeliveryOrdinalMask", out _))
                    return null;
                return new(displayed, run, receipt, fingerprint, requiresActions: true);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }

            static bool IsAlias(string name, string field) => name != field && name.Equals(field, StringComparison.OrdinalIgnoreCase);
        }

        private bool Matches(CommandCenterTaskReceipt? current) =>
            current is not null && string.Equals(current.Id, _taskId, StringComparison.Ordinal)
            && current.Role == "computer-use" && string.Equals(current.Status, _status, StringComparison.Ordinal)
            && string.Equals(current.VerificationStatus, _verificationStatus, StringComparison.Ordinal)
            && current.ComputerUseRunId == _runId && string.Equals(current.ResultFingerprint, _resultFingerprint, StringComparison.Ordinal);

        internal string? BuildVerifiedTaskLine(CommandCenterDispatchReviewResult result) =>
            result.State == CommandCenterDispatchReviewState.Verified && ReferenceEquals(result.VerifiedReview, this)
                && RequiresActionSignatures == result.Dispatches.HasValue
                ? ComputerUseGuiReceiptPresenter.BuildLine("computer-use", _receipt, _status, _verificationStatus,
                    boundRunSignatureVerified: true, verifiedDispatches: result.Dispatches)
                : null;

        internal async Task<CommandCenterDispatchReviewResult> CheckAsync(
            Func<string, Task<CommandCenterTaskReceipt?>> readTask,
            Func<string, Guid, string, Task<ComputerUseRunAttestation.VerifiedActionDispatches?>> verifyActions,
            Func<bool> isCurrent, Func<string, Guid, string, Task<bool>>? verifySummary = null)
        {
            if (!isCurrent()) return new(CommandCenterDispatchReviewState.Retired);
            try
            {
                CommandCenterTaskReceipt? before = await readTask(_taskId);
                if (!isCurrent()) return new(CommandCenterDispatchReviewState.Retired);
                if (!Matches(before)) return new(CommandCenterDispatchReviewState.Changed);

                var observed = RequiresActionSignatures ? await verifyActions(_taskId, _runId, _receipt) : null;
                bool signedSummary = !RequiresActionSignatures && verifySummary is not null
                    && await verifySummary(_taskId, _runId, _receipt);
                if (!isCurrent()) return new(CommandCenterDispatchReviewState.Retired);

                // A different client can retry the task while CNG is reading
                // the signature. A valid older signature is not a current result.
                CommandCenterTaskReceipt? after = await readTask(_taskId);
                if (!isCurrent()) return new(CommandCenterDispatchReviewState.Retired);
                if (!Matches(after)) return new(CommandCenterDispatchReviewState.Changed);
                bool verified = RequiresActionSignatures
                    ? observed is { } set && ComputerUseGuiReceiptPresenter.MatchesDispatchSummary(_receipt, set)
                    : signedSummary;
                return verified
                    ? new(CommandCenterDispatchReviewState.Verified, observed) { VerifiedReview = this }
                    : new(CommandCenterDispatchReviewState.Unverified);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(isCurrent() ? CommandCenterDispatchReviewState.Unavailable : CommandCenterDispatchReviewState.Retired);
            }
        }
    }

    /// <summary>
    /// Human-facing presentation of an executor-reported GUI receipt.
    /// Reads only a fixed, schema-validated numeric/enum subset of task JSON.
    /// Neither model-authored strings nor native app content reach the UI line.
    /// The server's real task status remains the only completion state.
    /// </summary>
    internal static class ComputerUseGuiReceiptPresenter
    {
        private const int MaxResultCharacters = 32_768;
        private static readonly string[] EnvelopeFields =
            ["guiRunReceipt", "guiRunAttestation", ComputerUseActionDeliveryPolicy.ActionAttestationsField];
        private static readonly string[] SummaryFields =
        [
            "schemaVersion", "outcome", "reasonCode", "assurance", "guiTestRequired", "goalReported",
            "actionsAttempted", "actionsDelivered", "actionDeliveryOrdinalMask", "uiAssertionsPassed", "uiAssertionsFailed",
            "finalReadbackChecks", "finalReadbackFailures", "finalDistinctControlsVerified", "finalDistinctWindowsVerified",
            "stepsTaken", "finalControlReadbackVerified", "readyForIndependentVerifier"
        ];

        // A persisted Chat receipt intentionally has no task status. Command
        // Center is a different boundary: its task must supply a canonical state.
        internal static string? BuildTaskLine(AgentTaskDto task, bool boundRunSignatureVerified = false,
            ComputerUseRunAttestation.VerifiedActionDispatches? verifiedDispatches = null) =>
            task.Status is null ? null : BuildLine(
                task.Role, task.ResultJson, task.Status, task.VerificationStatus, boundRunSignatureVerified, verifiedDispatches);

        internal static string? BuildLine(
            string? role, string? resultJson,
            string? taskStatus = null, string? verificationStatus = null,
            bool boundRunSignatureVerified = false,
            ComputerUseRunAttestation.VerifiedActionDispatches? verifiedDispatches = null)
        {
            if (!string.Equals(role, "computer-use", StringComparison.OrdinalIgnoreCase)
                // Older Core builds may retain a preceding run receipt while a retry is active.
                || (taskStatus is not null && (!AgentTaskStatus.All.Contains(taskStatus)
                    || taskStatus is AgentTaskStatus.Queued or AgentTaskStatus.Waiting or AgentTaskStatus.Running))
                || string.IsNullOrWhiteSpace(resultJson)
                || resultJson.Length > MaxResultCharacters)
                return null;

            try
            {
                using JsonDocument parsed = JsonDocument.Parse(resultJson,
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                JsonElement root = parsed.RootElement;
                if (!TryReadUnambiguousSummary(root, out JsonElement receipt)
                    || !TryInt(receipt, "schemaVersion", 1, 1, out _)
                    || !TryInt(receipt, "actionsAttempted", 0, 100, out int attempts)
                    || !TryInt(receipt, "actionsDelivered", 0, 100, out int delivered)
                    || !TryInt(receipt, "uiAssertionsPassed", 0, 100, out int passed)
                    || !TryInt(receipt, "uiAssertionsFailed", 0, 100, out int failed)
                    || !TryInt(receipt, "finalReadbackChecks", 0, 100, out int checks)
                    || !TryInt(receipt, "finalReadbackFailures", 0, 100, out int failures)
                    || !TryBool(receipt, "readyForIndependentVerifier", out bool ready)
                    || !TryBool(receipt, "guiTestRequired", out bool guiTest)
                    || !TryBool(receipt, "finalControlReadbackVerified", out bool finalReadback)
                    || !TryString(receipt, "outcome", out string? outcome)
                    || !TryString(receipt, "assurance", out string? assurance)
                    || assurance != "executor-reported-not-independently-attested"
                    || delivered > attempts || failures > checks
                    || (ready && outcome != "ready_for_independent_verifier")
                    || (!ready && outcome == "ready_for_independent_verifier")
                    // Ready GUI evidence requires a successful final readback;
                    // a previous failed check is allowed if a later one passed.
                    || (ready && guiTest && (!finalReadback || passed == 0 || checks == failures
                        || passed + failed > attempts || checks > attempts)))
                    return null;

                if (ready)
                {
                    int? observedSteps = null;
                    if (receipt.TryGetProperty("stepsTaken", out _))
                    {
                        if (!TryInt(receipt, "stepsTaken", 0, ComputerUseActionDeliveryPolicy.MaximumActionOrdinals,
                            out int steps)) return null;
                        observedSteps = steps;
                    }
                    if (!ComputerUseActionDeliveryPolicy.HasConsistentReadySummary(attempts, observedSteps,
                        passed, checks, guiTest, finalReadback)) return null;
                }

                uint? deliveryMask = null;
                if (receipt.TryGetProperty("actionDeliveryOrdinalMask", out JsonElement ordinals))
                {
                    if (ordinals.ValueKind != JsonValueKind.Number || !ordinals.TryGetUInt32(out uint mask)
                        || !TryInt(receipt, "stepsTaken", 0, ComputerUseActionDeliveryPolicy.MaximumActionOrdinals, out int steps)
                        || attempts > steps || !ComputerUseActionDeliveryPolicy.IsConsistent(mask, attempts, delivered))
                        return null;
                    deliveryMask = mask;
                }

                // Older v1 receipts may lack this additive field. Newly
                // emitted receipts show the number of DISTINCT controls, not
                // just how many times ui_assert was invoked.
                int finalControls = 0;
                bool hasFinalControls = receipt.TryGetProperty("finalDistinctControlsVerified", out _);
                if (hasFinalControls && (!TryInt(receipt, "finalDistinctControlsVerified",
                        0, 8, out finalControls)
                    || finalControls > passed
                    || (ready && guiTest && finalControls == 0)
                    || (!guiTest && finalControls != 0)))
                    return null;

                int finalWindows = 0;
                bool hasFinalWindows = receipt.TryGetProperty("finalDistinctWindowsVerified", out _);
                if (hasFinalWindows && (!TryInt(receipt, "finalDistinctWindowsVerified",
                        0, 8, out finalWindows)
                    || finalWindows > passed
                    || (ready && guiTest && finalWindows == 0)
                    || (!guiTest && finalWindows != 0)
                    || (hasFinalControls && finalWindows > finalControls)))
                    return null;

                if (!ComputerUseActionDeliveryPolicy.HasConsistentFinalReadbackObservation(
                    finalReadback, finalControls, finalWindows, checks, failures))
                    return null;

                string status = outcome switch
                {
                    "ready_for_independent_verifier" =>
                        "GUI evidence captured; independent goal verification required",
                    "unverified" => "GUI result unverified",
                    "incomplete" => "GUI task incomplete",
                    "cancelled" => "GUI task cancelled",
                    "not_started" => "GUI task not started",
                    _ => string.Empty
                };
                if (status.Length == 0) return null;
                // The run signature does not cover the separate signatures
                // supplied for action dispatches. Keep the verdict unbound
                // while such a set is unchecked, malformed or unverified.
                bool hasSuppliedActions = root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
                    && actions.ValueKind != JsonValueKind.Null;
                bool actionsVerified = !hasSuppliedActions || (actions.ValueKind == JsonValueKind.Array
                    && attempts is > 0 and <= ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
                    && actions.GetArrayLength() == attempts && deliveryMask is uint expectedMask
                    && verifiedDispatches is { } checkedSet
                    && checkedSet.Attempted == attempts && checkedSet.Mask == expectedMask);
                bool reportsPass = ready && boundRunSignatureVerified && actionsVerified
                    && taskStatus == AgentTaskStatus.Completed
                    && verificationStatus == "pass";
                bool failedTask = ready && string.Equals(taskStatus, AgentTaskStatus.Failed,
                    StringComparison.OrdinalIgnoreCase);
                if (reportsPass)
                    status = guiTest ? "GUI evidence recorded; goal verifier reports PASS"
                        : "Computer Use evidence recorded; goal verifier reports PASS";
                else if (failedTask)
                    status = guiTest ? "GUI evidence recorded; goal verification did not pass"
                        : "Computer Use task failed; goal completion was not verified";
                else if (!guiTest)
                    status = ready ? "Computer Use reported completion; goal verification required"
                        : "Computer Use did not complete";

                return status + " · UIA " + passed + " passed, " + failed + " failed"
                    + (hasFinalControls && guiTest
                        ? " · distinct controls " + finalControls : string.Empty)
                    + (hasFinalWindows && guiTest
                        ? " · distinct windows " + finalWindows : string.Empty)
                    + " · final checks " + checks + " (" + failures + " failed)"
                    + " · delivered actions " + delivered + "/" + attempts;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Refuse ambiguous or undecodable evidence without disrupting task history.
                return null;
            }
        }

        // The verifier and both task observations already ran. Independently
        // reconcile the bounded display projection before showing any ordinal:
        // a well-formed set from the wrong receipt is not the current evidence.
        internal static bool MatchesDispatchSummary(string resultJson,
            ComputerUseRunAttestation.VerifiedActionDispatches observed)
        {
            if (resultJson.Length > MaxResultCharacters
                || observed.Attempted is <= 0 or > ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
                || (observed.Mask >> observed.Attempted) != 0) return false;

            try
            {
                using var document = JsonDocument.Parse(resultJson,
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                JsonElement root = document.RootElement;
                return TryReadUnambiguousSummary(root, out JsonElement receipt)
                    && TryInt(receipt, "schemaVersion", 1, 1, out _)
                    && TryInt(receipt, "actionsAttempted", 1, ComputerUseActionDeliveryPolicy.MaximumActionOrdinals, out int count)
                    && count == observed.Attempted
                    && TryInt(receipt, "actionsDelivered", 0, count, out int delivered)
                    && TryInt(receipt, "stepsTaken", count, ComputerUseActionDeliveryPolicy.MaximumActionOrdinals, out _)
                    && receipt.TryGetProperty("actionDeliveryOrdinalMask", out JsonElement mask)
                    && mask.ValueKind == JsonValueKind.Number && mask.TryGetUInt32(out uint value) && value == observed.Mask
                    && ComputerUseActionDeliveryPolicy.IsConsistent(value, count, delivered)
                    && root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
                    && actions.ValueKind == JsonValueKind.Array && actions.GetArrayLength() == count;
            }
            catch (JsonException) { return false; }
        }

        internal static string BuildVerifiedDispatchReview(
            ComputerUseRunAttestation.VerifiedActionDispatches? verified, bool italian)
        {
            if (verified is not { Attempted: > 0 and <= ComputerUseActionDeliveryPolicy.MaximumActionOrdinals } set
                || (set.Mask >> set.Attempted) != 0)
                return italian ? "Firme delle azioni non verificate." : "Action signatures unverified.";

            var text = new StringBuilder(italian
                ? $"Tentativi con firma verificata: {set.Attempted}. Le firme attestano solo ciò che ha registrato l'esecutore, non gli effetti o il raggiungimento dell'obiettivo."
                : $"Verified attempt signatures: {set.Attempted}. They attest only to the executor's records, not OS effects or goal completion.");
            for (int i = 0; i < set.Attempted; i++)
            {
                bool dispatched = (set.Mask & (1u << i)) != 0;
                text.AppendLine().Append(italian ? "Tentativo " : "Attempt ").Append(i + 1).Append(": ");
                text.Append(italian
                    ? dispatched ? "invio registrato dall'esecutore" : "nessun invio registrato dall'esecutore"
                    : dispatched ? "dispatch recorded by the executor" : "no dispatch recorded by the executor");
            }

            return text.ToString();
        }

        private static bool TryReadUnambiguousSummary(JsonElement root, out JsonElement receipt)
        {
            receipt = default;
            return root.ValueKind == JsonValueKind.Object && HasCanonicalKnownFields(root, EnvelopeFields)
                && root.TryGetProperty("guiRunReceipt", out receipt) && receipt.ValueKind == JsonValueKind.Object
                && HasCanonicalKnownFields(receipt, SummaryFields);
        }

        // The JSON reader already disallows duplicate decoded keys. A case
        // alias for a consumed field is neither an unrelated extension nor
        // equivalent to an absent historical field (especially action data).
        private static bool HasCanonicalKnownFields(JsonElement value, string[] fields)
        {
            foreach (JsonProperty property in value.EnumerateObject())
            {
                string name = property.Name;
                foreach (string field in fields)
                    if (name != field && string.Equals(name, field, StringComparison.OrdinalIgnoreCase))
                        return false;
            }
            return true;
        }

        private static bool TryInt(JsonElement value, string key, int min, int max, out int result)
        {
            result = 0;
            return value.TryGetProperty(key, out JsonElement field)
                && field.ValueKind == JsonValueKind.Number
                && field.TryGetInt32(out result) && result >= min && result <= max;
        }

        private static bool TryBool(JsonElement value, string key, out bool result)
        {
            result = false;
            if (!value.TryGetProperty(key, out JsonElement field)
                || field.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            result = field.GetBoolean();
            return true;
        }

        private static bool TryString(JsonElement value, string key, out string? result)
        {
            result = null;
            if (!value.TryGetProperty(key, out JsonElement field)
                || field.ValueKind != JsonValueKind.String)
                return false;
            result = field.GetString();
            return result != null && result.Length <= 96;
        }
    }
}
