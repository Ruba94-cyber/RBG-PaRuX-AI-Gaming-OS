using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ComputerUseReceiptAttestation(int SchemaVersion, string RunId, long RecordedUnixSeconds, string Signature);
internal sealed record ComputerUseActionAttestation(int Ordinal, bool Dispatched, string Signature);
internal sealed record ComputerUseReceiptBundle(ComputerUseReceiptAttestation Run, ComputerUseActionAttestation[]? Actions);

/// <summary>Signs only the redacted worker outcome, not arbitrary task result JSON, the goal,
/// a model claim, or the independent verifier's result. The trust key never comes from the wire.</summary>
internal static class ComputerUseRunAttestation
{
    private const int Version = 1;
    private const int MaximumResultChars = 32_768;
    private const int MaximumReceiptChars = 4_096;
    private const string Domain = "PaRuX.ComputerUse.WorkerOutcome.v1";
    private const string ActionDomain = "PaRuX.ComputerUse.ActionDelivery.v2";
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    internal static ComputerUseReceiptAttestation? Sign(ECDsa key, string taskId, Guid runId,
        DateTimeOffset recordedUtc, ComputerUseGuiRunReceipt receipt)
    {
        if (key.KeySize != 256 || !CanonicalTaskId(taskId) || runId == Guid.Empty
            || recordedUtc.ToUnixTimeSeconds() <= 0 || !KnownReceipt(receipt))
            return null;
        string run = runId.ToString("N");
        long seconds = recordedUtc.ToUnixTimeSeconds();
        string canonicalReceipt = JsonSerializer.Serialize(receipt, WireOptions);
        byte[] signature = key.SignData(Message(taskId, run, seconds, canonicalReceipt),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new ComputerUseReceiptAttestation(Version, run, seconds, Convert.ToBase64String(signature));
    }

    internal static bool Verify(ECDsa trustedKey, string taskId, string resultJson, DateTimeOffset now) =>
        Verify(trustedKey, taskId, resultJson, now, out _);

    internal static bool Verify(ECDsa trustedKey, string taskId, string resultJson, DateTimeOffset now,
        out bool hasActionSet, Guid? expectedRunId = null) =>
        VerifyCore(trustedKey, taskId, resultJson, now, out hasActionSet, expectedRunId, requireActionSetShape: false);

    private static bool VerifyCore(ECDsa trustedKey, string taskId, string resultJson, DateTimeOffset now,
        out bool hasActionSet, Guid? expectedRunId, bool requireActionSetShape)
    {
        hasActionSet = false;
        if (trustedKey.KeySize != 256 || !CanonicalTaskId(taskId)
            || string.IsNullOrEmpty(resultJson) || resultJson.Length > MaximumResultChars)
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(resultJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !UniqueFields(root, isEnvelopeRoot: true)
                || !root.TryGetProperty("guiRunReceipt", out JsonElement receipt)
                || receipt.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("guiRunAttestation", out JsonElement envelope)
                || envelope.ValueKind != JsonValueKind.Object || !UniqueFields(envelope)
                || !envelope.TryGetProperty("schemaVersion", out JsonElement version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != Version
                || !envelope.TryGetProperty("runId", out JsonElement run) || run.ValueKind != JsonValueKind.String
                || run.GetString() is not { } runId || !CanonicalTaskId(runId)
                || expectedRunId is Guid expected && !string.Equals(runId, expected.ToString("N"), StringComparison.Ordinal)
                || !envelope.TryGetProperty("recordedUnixSeconds", out JsonElement recorded)
                || recorded.ValueKind != JsonValueKind.Number || !recorded.TryGetInt64(out long seconds)
                || seconds <= 0 || seconds > now.ToUnixTimeSeconds()
                || !envelope.TryGetProperty("signature", out JsonElement rawSignature)
                || rawSignature.ValueKind != JsonValueKind.String
                || rawSignature.GetString() is not { Length: 88 } encoded)
                return false;

            int fieldCount = 0;
            foreach (JsonProperty _ in envelope.EnumerateObject()) fieldCount++;
            if (fieldCount != 4) return false;

            string receiptText = receipt.GetRawText();
            if (receiptText.Length > MaximumReceiptChars || !UniqueFields(receipt)
                || receipt.Deserialize<ComputerUseGuiRunReceipt>(WireOptions) is not { } typed || !KnownReceipt(typed)
                || !string.Equals(receiptText, JsonSerializer.Serialize(typed, WireOptions), StringComparison.Ordinal))
                return false;

            bool actionsSupplied = root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
                && actions.ValueKind != JsonValueKind.Null;
            bool boundedActionArray = actionsSupplied && actions.ValueKind == JsonValueKind.Array
                && actions.GetArrayLength() is > 0 and <= ComputerUseActionDeliveryPolicy.MaximumActionOrdinals;
            // A missing or explicit null set is historical run-only evidence. Any supplied
            // set must belong to the signed run's exact ordinal context before admission;
            // a malformed set must not be silently reclassified as historical evidence.
            if (requireActionSetShape && actionsSupplied && (!boundedActionArray
                    || typed.ActionDeliveryOrdinalMask is not uint || actions.GetArrayLength() != typed.ActionsAttempted))
                return false;

            Span<byte> signature = stackalloc byte[64];
            bool verified = TryDecodeCanonicalSignature(encoded, signature)
                && trustedKey.VerifyData(Message(taskId, runId, seconds, receiptText), signature,
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            hasActionSet = verified && boundedActionArray;
            return verified;
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Verify the exact envelope previously admitted by Core. The caller must pass
    /// a trusted local key, not any key or identity embedded in the observation.</summary>
    internal static bool VerifyAcceptedEnvelope(ECDsa trustedKey, string taskId, Guid expectedRun, string resultJson,
        DateTimeOffset now, int? expectedActionCount)
    {
        if (expectedRun == Guid.Empty || expectedActionCount is <= 0 or > ComputerUseActionDeliveryPolicy.MaximumActionOrdinals)
            return false;
        return VerifyCore(trustedKey, taskId, resultJson, now, out bool actionsPresent, expectedRun, requireActionSetShape: true)
            && actionsPresent == expectedActionCount.HasValue
            && (expectedActionCount is null || VerifyActions(trustedKey, taskId, resultJson, now, expectedRun) == expectedActionCount);
    }

    /// <summary>Sign ordered executor dispatch outcomes, not action content or OS effects.
    /// Bind to the authenticated run signature as well as its canonical summary.
    /// Separately signed envelopes in the same second cannot exchange action sets.</summary>
    internal static ComputerUseActionAttestation[]? SignActions(ECDsa key, string taskId,
        ComputerUseReceiptAttestation run, ComputerUseGuiRunReceipt receipt)
    {
        if (key.KeySize != 256 || !CanonicalTaskId(taskId) || run.SchemaVersion != Version
            || !CanonicalTaskId(run.RunId) || run.RecordedUnixSeconds <= 0 || run.Signature is not { Length: 88 }
            || !KnownReceipt(receipt)
            || receipt.ActionsAttempted == 0 || receipt.ActionDeliveryOrdinalMask is not uint mask)
            return null;

        string canonicalReceipt = JsonSerializer.Serialize(receipt, WireOptions);
        Span<byte> runSignature = stackalloc byte[64];
        if (!TryDecodeCanonicalSignature(run.Signature, runSignature)
            || !key.VerifyData(Message(taskId, run.RunId, run.RecordedUnixSeconds, canonicalReceipt), runSignature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return null;
        string receiptDigest = ReceiptDigest(canonicalReceipt);
        var actions = new ComputerUseActionAttestation[receipt.ActionsAttempted];
        for (int i = 0; i < actions.Length; i++)
        {
            int ordinal = i + 1;
            bool dispatched = (mask & (1u << i)) != 0;
            byte[] signature = key.SignData(ActionMessage(taskId, run.RunId, run.RecordedUnixSeconds,
                receiptDigest, run.Signature, ordinal, dispatched), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            actions[i] = new(ordinal, dispatched, Convert.ToBase64String(signature));
        }

        return actions;
    }

    /// <summary>Return the verified attempt count only for an entire set bound to a verified run
    /// receipt. Missing historical proofs do not mean zero attempts or authorize completion.</summary>
    internal static int? VerifyActions(ECDsa key, string taskId, string resultJson, DateTimeOffset now,
        Guid? expectedRunId = null) =>
        VerifyActionDispatches(key, taskId, resultJson, now, expectedRunId)?.Attempted;

    internal readonly record struct VerifiedActionDispatches(int Attempted, uint Mask);

    /// <summary>Expose only the redacted exact ordinal outcomes after every
    /// signature in the set passes. This authenticates dispatch records, not effects.</summary>
    internal static VerifiedActionDispatches? VerifyActionDispatches(ECDsa key, string taskId, string resultJson,
        DateTimeOffset now, Guid? expectedRunId = null)
    {
        if (!VerifyCore(key, taskId, resultJson, now, out bool actionsPresent, expectedRunId, requireActionSetShape: true)
            || !actionsPresent) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(resultJson);
            JsonElement root = document.RootElement;
            JsonElement run = root.GetProperty("guiRunAttestation");
            JsonElement receipt = root.GetProperty("guiRunReceipt");
            if (!root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
                || actions.ValueKind != JsonValueKind.Array
                || !receipt.TryGetProperty("actionDeliveryOrdinalMask", out JsonElement rawMask)
                || !rawMask.TryGetUInt32(out uint mask))
                return null;

            int expected = receipt.GetProperty("actionsAttempted").GetInt32();
            if (expected is < 1 or > ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
                || actions.GetArrayLength() != expected)
                return null;

            string runId = run.GetProperty("runId").GetString()!;
            long seconds = run.GetProperty("recordedUnixSeconds").GetInt64();
            // VerifyCore authenticated this exact canonical signature. An old
            // action set without this binding is not verified by a fallback;
            // the historic run-summary signature remains independently valid.
            string runSignature = run.GetProperty("signature").GetString()!;
            string digest = ReceiptDigest(receipt.GetRawText());
            Span<byte> signature = stackalloc byte[64];
            int i = 0;
            foreach (JsonElement row in actions.EnumerateArray())
            {
                int ordinal = i + 1;
                bool dispatched = (mask & (1u << i)) != 0;
                if (row.ValueKind != JsonValueKind.Object || !UniqueFields(row)
                    || !row.TryGetProperty("ordinal", out JsonElement o) || o.ValueKind != JsonValueKind.Number
                    || !o.TryGetInt32(out int number) || number != ordinal
                    || !row.TryGetProperty("dispatched", out JsonElement d) || d.ValueKind !=
                        (dispatched ? JsonValueKind.True : JsonValueKind.False)
                    || !row.TryGetProperty("signature", out JsonElement s) || s.ValueKind != JsonValueKind.String
                    || s.GetString() is not { Length: 88 } encoded
                    || !TryDecodeCanonicalSignature(encoded, signature))
                    return null;
                int fields = 0;
                foreach (JsonProperty _ in row.EnumerateObject()) fields++;
                if (fields != 3 || !key.VerifyData(ActionMessage(taskId, runId, seconds, digest, runSignature, ordinal, dispatched),
                    signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                    return null;
                i++;
            }
            return new VerifiedActionDispatches(expected, mask);
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool TryDecodeCanonicalSignature(string encoded, Span<byte> signature)
    {
        Span<char> canonical = stackalloc char[88];
        return Convert.TryFromBase64String(encoded, signature, out int bytes) && bytes == signature.Length
            && Convert.TryToBase64Chars(signature, canonical, out int written) && written == canonical.Length
            && encoded.AsSpan().SequenceEqual(canonical);
    }

    private static string ReceiptDigest(string receipt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(receipt)));

    private static byte[] ActionMessage(string taskId, string runId, long seconds, string digest, string runSignature,
        int ordinal, bool dispatched) =>
        Encoding.UTF8.GetBytes(string.Concat(ActionDomain, "\n", taskId, "\n", runId, "\n",
            seconds.ToString(CultureInfo.InvariantCulture), "\n", digest, "\n", runSignature, "\n",
            ordinal.ToString(CultureInfo.InvariantCulture), "\n", dispatched ? "1" : "0"));

    private static byte[] Message(string taskId, string runId, long seconds, string receiptJson) =>
        Encoding.UTF8.GetBytes(string.Concat(Domain, "\n", taskId, "\n", runId, "\n",
            seconds.ToString(CultureInfo.InvariantCulture), "\n", receiptJson));

    private static bool CanonicalTaskId(string id) =>
        id is { Length: 32 } && Guid.TryParseExact(id, "N", out Guid guid) && guid != Guid.Empty
        && string.Equals(id, guid.ToString("N"), StringComparison.Ordinal);

    private static bool UniqueFields(JsonElement obj, bool isEnvelopeRoot = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty field in obj.EnumerateObject())
            if (!seen.Add(field.Name) || (isEnvelopeRoot && !ComputerUseActionDeliveryPolicy.IsCanonicalEnvelopeField(field.Name)))
                return false;
        return true;
    }

    private static bool KnownReceipt(ComputerUseGuiRunReceipt r)
    {
        bool reason = r.Outcome switch
        {
            "cancelled" => r.ReasonCode == "execution_cancelled",
            "incomplete" => r.ReasonCode == "no_valid_completion"
                || (r.ReasonCode == ComputerUseGuiRunReceipt.LocalLaunchDispatchReason
                    && IsRedactedLocalLaunchDispatch(r)),
            "unverified" => r.ReasonCode is "assertion_count_conflict" or "missing_ui_assertion"
                or "final_readback_unverified" or "stale_assertion" or "evidence_incomplete",
            "ready_for_independent_verifier" => r.ReasonCode == "handoff_only",
            _ => false
        };
        return reason && r.SchemaVersion == 1 && r.Assurance == "executor-reported-not-independently-attested"
            && r.ReadyForIndependentVerifier == (r.Outcome == "ready_for_independent_verifier")
            && (r.Outcome == "cancelled" || r.GoalReported == (r.Outcome is "ready_for_independent_verifier" or "unverified"))
            && Count(r.ActionsAttempted) && Count(r.ActionsDelivered) && r.ActionsDelivered <= r.ActionsAttempted
            && (r.ActionDeliveryOrdinalMask is not uint mask
                || (r.ActionsAttempted <= r.StepsTaken
                    && ComputerUseActionDeliveryPolicy.IsConsistent(mask, r.ActionsAttempted, r.ActionsDelivered)))
            && Count(r.UiAssertionsPassed) && Count(r.UiAssertionsFailed)
            && Count(r.FinalReadbackChecks) && Count(r.FinalReadbackFailures) && r.FinalReadbackFailures <= r.FinalReadbackChecks
            && (!r.ReadyForIndependentVerifier || ComputerUseActionDeliveryPolicy.HasConsistentReadySummary(
                r.ActionsAttempted, r.StepsTaken, r.UiAssertionsPassed, r.FinalReadbackChecks,
                r.GuiTestRequired, r.FinalControlReadbackVerified))
            // A ready GUI summary needs positive final readback evidence and
            // can account for only one assertion outcome per attempted action.
            && (!r.ReadyForIndependentVerifier || !r.GuiTestRequired
                || (r.FinalControlReadbackVerified && r.UiAssertionsPassed > 0
                    && r.FinalReadbackFailures < r.FinalReadbackChecks
                    && r.UiAssertionsPassed + r.UiAssertionsFailed <= r.ActionsAttempted
                    && r.FinalReadbackChecks <= r.ActionsAttempted))
            && r.FinalDistinctControlsVerified is >= 0 and <= 8 && r.FinalDistinctWindowsVerified is >= 0 and <= 8
            && r.FinalDistinctWindowsVerified <= r.FinalDistinctControlsVerified
            // Match the status and verifier boundaries: signing cannot turn
            // impossible distinct-target counters into trusted observations.
            && ComputerUseActionDeliveryPolicy.HasConsistentFinalReadbackObservation(
                r.FinalControlReadbackVerified, r.FinalDistinctControlsVerified, r.FinalDistinctWindowsVerified,
                r.FinalReadbackChecks, r.FinalReadbackFailures)
            && r.FinalDistinctControlsVerified <= r.UiAssertionsPassed
            && (r.GuiTestRequired || r.FinalDistinctControlsVerified == 0)
            && (!r.GuiTestRequired || !r.ReadyForIndependentVerifier || r.FinalDistinctWindowsVerified > 0)
            && r.StepsTaken is >= 0 and <= 15;
    }

    private static bool IsRedactedLocalLaunchDispatch(ComputerUseGuiRunReceipt r) =>
        !r.GuiTestRequired && !r.FinalControlReadbackVerified && !r.GoalReported
        && !r.ReadyForIndependentVerifier && r.ActionsAttempted == 1 && r.StepsTaken == 1
        && r.ActionsDelivered is 0 or 1 && r.ActionDeliveryOrdinalMask == (uint)r.ActionsDelivered
        && r.UiAssertionsPassed == 0 && r.UiAssertionsFailed == 0 && r.FinalReadbackChecks == 0
        && r.FinalReadbackFailures == 0 && r.FinalDistinctControlsVerified == 0 && r.FinalDistinctWindowsVerified == 0;

    private static bool Count(int n) => n is >= 0 and <= 100;
}
