using System;
using System.Collections.Generic;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Server.Orchestration;

/// <summary>
/// Core-owned preflight for desktop Computer Use results. It prevents a model
/// verifier from upgrading missing, stale or contradictory GUI worker metadata
/// into a PASS. This checks a bounded worker-produced receipt, NOT independent
/// attestation of UIA calls or proof of the entire user goal.
/// </summary>
internal static class ComputerUseResultVerifierGate
{
    private const int MaxResultCharacters = 128_000;
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);
    internal sealed record Decision(bool Allowed, string Reason, bool HasAttestation = false,
        int? ExpectedActionAttestations = null, string? ReviewReceiptJson = null);

    internal static Decision Evaluate(string? role, string? originalGoal, string? resultJson, Guid? expectedRunId = null)
    {
        if (!string.Equals(role, "computer-use", StringComparison.OrdinalIgnoreCase))
            return new Decision(true, "Not a Computer Use task.");
        if (string.IsNullOrWhiteSpace(resultJson) || resultJson.Length > MaxResultCharacters)
            return Reject("Computer Use result receipt is missing or unbounded.");

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(resultJson);
            JsonElement root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("guiRunReceipt", out JsonElement receipt)
                || receipt.ValueKind != JsonValueKind.Object)
                return Reject("Computer Use result lacks the typed completion and GUI receipt.");
            if (!HasUniqueNames(root, isEnvelopeRoot: true) || !HasUniqueNames(receipt))
                return Reject("Computer Use result or GUI receipt has ambiguous evidence fields.");

            if (!ReadBool(root, "goalReported", out bool goalReported) || !goalReported
                || !ReadBool(root, "guiTestProofRequired", out bool workerRequired)
                || !ReadBool(root, "guiTestProofSatisfied", out bool workerSatisfied)
                || !ReadBool(root, "guiFinalReadbackVerified", out bool workerReadback)
                || !ReadInt(root, "uiAssertionsPassed", 0, 100, out int workerAssertions)
                || !ReadInt(root, "stepsTaken", 0, 15, out int workerSteps))
                return Reject("Computer Use result lacks the typed completion and GUI receipt.");

            bool required = ComputerUseGuiIntentPolicy.RequiresAssertion(originalGoal);
            if (!ReadInt(receipt, "schemaVersion", 1, 1, out _)
                || !ReadString(receipt, "outcome", "ready_for_independent_verifier")
                || !ReadString(receipt, "reasonCode", "handoff_only")
                || !ReadString(receipt, "assurance", "executor-reported-not-independently-attested")
                || !ReadBool(receipt, "guiTestRequired", out bool receiptRequired)
                || !ReadBool(receipt, "goalReported", out bool receiptGoal) || !receiptGoal
                || !ReadBool(receipt, "readyForIndependentVerifier", out bool ready) || !ready
                || !ReadBool(receipt, "finalControlReadbackVerified", out bool receiptReadback)
                || !ReadInt(receipt, "actionsAttempted", 0, 100, out int attempted)
                || !ReadInt(receipt, "actionsDelivered", 0, 100, out int delivered)
                || !ReadInt(receipt, "uiAssertionsPassed", 0, 100, out int passed)
                || !ReadInt(receipt, "uiAssertionsFailed", 0, 100, out int failed)
                || !ReadInt(receipt, "finalReadbackChecks", 0, 100, out int checks)
                || !ReadInt(receipt, "finalReadbackFailures", 0, 100, out int failures)
                || !ReadInt(receipt, "stepsTaken", 0, 15, out int receiptSteps))
                return Reject("Computer Use receipt is missing required, valid typed evidence.");

            // Optional additive v1 evidence for newer desktop workers:
            // previous in-flight tasks retain their valid legacy receipts.
            // If supplied, the bounded distinct-control count must be
            // internally consistent; one invalid field must never be ignored.
            if (receipt.TryGetProperty("finalDistinctControlsVerified", out _))
            {
                if (!ReadInt(receipt, "finalDistinctControlsVerified", 0, 8,
                        out int distinctFinal)
                    || distinctFinal > passed
                    || (required && workerReadback && distinctFinal == 0)
                    || (!required && distinctFinal != 0))
                    return Reject("Distinct final GUI control counts contradict the worker evidence.");
            }

            if (receipt.TryGetProperty("finalDistinctWindowsVerified", out _))
            {
                if (!ReadInt(receipt, "finalDistinctWindowsVerified", 0, 8,
                        out int distinctWindows)
                    || (required && workerReadback && distinctWindows == 0)
                    || (!required && distinctWindows != 0)
                    || (receipt.TryGetProperty("finalDistinctControlsVerified", out _)
                        && (!ReadInt(receipt, "finalDistinctControlsVerified", 0, 8,
                            out int controlsInReceipt)
                            || distinctWindows > controlsInReceipt))
                    || distinctWindows > passed)
                    return Reject("Distinct final GUI window counts contradict worker evidence.");
            }

            if (receipt.TryGetProperty("actionDeliveryOrdinalMask", out JsonElement ordinals)
                && (ordinals.ValueKind != JsonValueKind.Number || !ordinals.TryGetUInt32(out uint mask)
                    || attempted > receiptSteps || !ComputerUseActionDeliveryPolicy.IsConsistent(mask, attempted, delivered)))
                return Reject("Computer Use action ordinals contradict the worker dispatch counts.");

            if (receiptRequired != required || workerRequired != required)
                return Reject("GUI testing requirement differs from the original user goal.");
            if (delivered > attempted || attempted > workerSteps || failures > checks
                || passed > attempted || checks > attempted
                || receiptSteps != workerSteps || workerAssertions != passed
                || receiptReadback != workerReadback || attempted == 0)
                return Reject("Computer Use receipt counters or native readback flags disagree.");

            if (required && (!workerSatisfied || !workerReadback
                || passed == 0 || passed + failed > attempted || checks == failures))
                return Reject("GUI test has no consistent fresh exact-control verification.");
            if (!required && (workerSatisfied || workerReadback))
                return Reject("Ordinary Computer Use result falsely claims GUI test evidence.");

            if (!HasConsistentOptionalAttestations(root, receipt, expectedRunId, attempted,
                    out bool hasAttestation, out int? actionCount))
                return Reject("Computer Use attestation metadata is invalid or does not bind to the current run.");

            // This projection is not itself verified. Its only review caller must first
            // verify the original envelope with the existing local key. Re-encode the
            // closed receipt type; never pass outer worker text or signature bytes.
            string? reviewReceiptJson = hasAttestation
                ? JsonSerializer.Serialize(receipt.Deserialize<ComputerUseGuiRunReceipt>(WireOptions), WireOptions)
                : null;
            return new Decision(true,
                "Bounded Computer Use execution receipt admitted for independent goal verification; no PASS implied.",
                hasAttestation, actionCount, reviewReceiptJson);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // A valid JSON envelope can still contain an escaped string
            // that cannot be decoded. It is not structured evidence.
            return Reject("Computer Use result receipt contains invalid JSON or text.");
        }
    }

    // This is a structural and ownership fence, not cryptographic verification.
    // When present, Core must also verify the exact admitted envelope using
    // an independently opened local key. Never treat provided fields as proof.
    private static bool HasConsistentOptionalAttestations(JsonElement root, JsonElement receipt,
        Guid? expectedRunId, int attempted, out bool hasRun, out int? actionCount)
    {
        actionCount = null;
        hasRun = root.TryGetProperty("guiRunAttestation", out JsonElement run)
            && run.ValueKind != JsonValueKind.Null;
        bool hasActions = root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
            && actions.ValueKind != JsonValueKind.Null;
        if (!hasRun) return !hasActions;
        if (expectedRunId is not Guid expected || expected == Guid.Empty || run.ValueKind != JsonValueKind.Object
            || !HasUniqueNames(run) || run.GetPropertyCount() != 4
            || !ReadInt(run, "schemaVersion", 1, 1, out _)
            || !ReadString(run, "runId", expected.ToString("N"))
            || !run.TryGetProperty("recordedUnixSeconds", out JsonElement timestamp)
            || timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out long seconds)
            || seconds <= 0 || seconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            || !HasCanonicalSignatureShape(run))
            return false;
        if (!hasActions) return true;
        if (actions.ValueKind != JsonValueKind.Array || attempted is < 1 or > ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
            || actions.GetArrayLength() != attempted
            || !receipt.TryGetProperty("actionDeliveryOrdinalMask", out JsonElement rawMask)
            || rawMask.ValueKind != JsonValueKind.Number || !rawMask.TryGetUInt32(out uint mask))
            return false;

        int ordinal = 0;
        foreach (JsonElement action in actions.EnumerateArray())
        {
            bool expectedDispatch = (mask & (1u << ordinal)) != 0;
            ordinal++;
            if (action.ValueKind != JsonValueKind.Object || !HasUniqueNames(action) || action.GetPropertyCount() != 3
                || !ReadInt(action, "ordinal", ordinal, ordinal, out _)
                || !ReadBool(action, "dispatched", out bool dispatched) || dispatched != expectedDispatch
                || !HasCanonicalSignatureShape(action))
                return false;
        }
        actionCount = attempted;
        return true;
    }

    private static bool HasCanonicalSignatureShape(JsonElement row)
    {
        if (!row.TryGetProperty("signature", out JsonElement signature) || signature.ValueKind != JsonValueKind.String
            || signature.GetString() is not { Length: 88 } encoded) return false;
        Span<byte> bytes = stackalloc byte[64];
        Span<char> canonical = stackalloc char[88];
        return Convert.TryFromBase64String(encoded, bytes, out int decoded) && decoded == bytes.Length
            && Convert.TryToBase64Chars(bytes, canonical, out int written) && written == canonical.Length
            && encoded.AsSpan().SequenceEqual(canonical);
    }

    private static bool HasUniqueNames(JsonElement obj, bool isEnvelopeRoot = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in obj.EnumerateObject())
            if (!seen.Add(property.Name) || (isEnvelopeRoot && !ComputerUseActionDeliveryPolicy.IsCanonicalEnvelopeField(property.Name)))
                return false;
        return true;
    }

    private static Decision Reject(string reason) => new(false, reason);

    private static bool ReadString(JsonElement item, string name, string expected) =>
        item.TryGetProperty(name, out JsonElement field)
        && field.ValueKind == JsonValueKind.String
        && string.Equals(field.GetString(), expected, StringComparison.Ordinal);

    private static bool ReadBool(JsonElement item, string name, out bool value)
    {
        value = false;
        if (!item.TryGetProperty(name, out JsonElement field)
            || field.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = field.GetBoolean();
        return true;
    }

    private static bool ReadInt(JsonElement item, string name, int min, int max, out int result)
    {
        result = 0;
        return item.TryGetProperty(name, out JsonElement field)
            && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out result)
            && result >= min && result <= max;
    }
}
