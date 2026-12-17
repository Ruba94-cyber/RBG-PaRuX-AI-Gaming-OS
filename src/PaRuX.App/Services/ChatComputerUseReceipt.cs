using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Attest a local agent result in its original Chat message, without
/// reusing a Core task ID, granting approval, or claiming independent proof.</summary>
internal static class ChatComputerUseReceipt
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    internal static string? BoundTaskId(string? conversationId, string? messageId)
    {
        if (!TryCanonicalGuid(conversationId, out Guid conversation)
            || !TryCanonicalGuid(messageId, out Guid message))
            return null;
        byte[] digest = SHA256.HashData(Encoding.ASCII.GetBytes(
            $"PaRuX.ComputerUse.LocalChat.v1:{conversation:N}:{message:N}"));
        return new Guid(digest.AsSpan(0, 16)).ToString("N");
    }

    internal static string? BoundCompletedReplyId(string? conversationId, string? messageId, string content)
    {
        if (BoundTaskId(conversationId, messageId) is not { } pair || content.Length > 32_768)
            return null;
        try
        {
            byte[] digest = SHA256.HashData(StrictUtf8.GetBytes("PaRuX.ComputerUse.LocalChat.Completed.v1:" + pair + ":" + content));
            return new Guid(digest.AsSpan(0, 16)).ToString("N");
        }
        catch (EncoderFallbackException) { return null; }
    }

    internal static bool HasExactWriteScope(string? conversationId, string? messageId, string content,
        LocalChatComputerUseOutcome outcome) =>
        BoundCompletedReplyId(conversationId, messageId, content) is { } expected
        && string.Equals(expected, outcome.CompletedReplyScope, StringComparison.Ordinal);

    private static bool TryCanonicalGuid(string? input, out Guid id)
    {
        id = default;
        return input is { Length: 32 } && Guid.TryParseExact(input, "N", out id) && id != Guid.Empty
            && string.Equals(input, id.ToString("N"), StringComparison.Ordinal);
    }

    internal static LocalChatComputerUseOutcome? Capture(Conversation owner, ChatMessage reply,
        Func<bool, ComputerUseGuiRunReceipt> build, Func<bool> cancellationRequested)
    {
        if (owner.IsIncognito || reply.Role != "assistant") return null;
        string? scope = BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content);
        if (scope == null) return null;
        Guid attemptId = Guid.NewGuid();
        bool cancelled = cancellationRequested();
        ComputerUseGuiRunReceipt receipt = build(cancelled);
        var attestation = WindowsComputerUseReceiptKey.TrySign(scope, attemptId, receipt);
        if (!cancelled && cancellationRequested())
        {
            receipt = build(true);
            attestation = WindowsComputerUseReceiptKey.TrySign(scope, attemptId, receipt);
        }
        return new LocalChatComputerUseOutcome(attemptId, Serialize(receipt, attestation))
        { CompletedReplyScope = scope };
    }

    internal static LocalChatComputerUseOutcome? CaptureDirectLaunch(Conversation owner, ChatMessage reply, bool returnedHandle)
    {
        if (owner.IsIncognito || reply.Role != "assistant") return null;
        string? scope = BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content);
        if (scope == null) return null;
        Guid attemptId = Guid.NewGuid();
        ComputerUseGuiRunReceipt receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle);
        return new LocalChatComputerUseOutcome(attemptId,
            Serialize(receipt, WindowsComputerUseReceiptKey.TrySign(scope, attemptId, receipt)))
        { CompletedReplyScope = scope };
    }

    internal static string Serialize(ComputerUseGuiRunReceipt receipt, ComputerUseReceiptBundle? attestation)
        => JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt,
            guiRunAttestation = attestation?.Run,
            guiActionAttestations = attestation?.Actions
        }, WireOptions);

    // Keep the display cache bound to the same conversation/reply identity
    // as the verified bytes, not just to the text and receipt object.
    internal sealed class PresentationScope(Conversation owner, ChatMessage reply, LocalChatComputerUseOutcome outcome)
    {
        private readonly string _ownerId = owner.Id;
        private readonly string? _messageId = reply.MessageId;
        private readonly string _content = reply.Content;

        internal bool Matches(Conversation current, ChatMessage displayed) =>
            ReferenceEquals(owner, current) && OwnsDisplayedReceipt(current, displayed)
            && ReferenceEquals(reply, displayed) && current.Id == _ownerId && displayed.MessageId == _messageId
            && displayed.Content == _content && ReferenceEquals(displayed.LocalComputerUseReceipt, outcome)
            && DisplayedScope(current, displayed, outcome) is not null;
    }

    internal static bool IsEligibleForPresentation(Conversation owner, ChatMessage reply) =>
        !owner.IsIncognito && reply.Role == "assistant" && !reply.IsStreaming
        && reply.LocalComputerUseReceipt != null;

    internal static bool OwnsDisplayedReceipt(Conversation owner, ChatMessage reply)
    {
        if (!IsEligibleForPresentation(owner, reply) || !TryCanonicalGuid(owner.Id, out _)
            || !TryCanonicalGuid(reply.MessageId, out _) || owner.Messages is null) return false;
        try
        {
            bool found = false;
            foreach (ChatMessage message in owner.Messages)
            {
                // Reject aliases too; hydration and the renderer must never
                // choose between two spellings of the same reply identity.
                if (!string.Equals(message?.MessageId, reply.MessageId, StringComparison.OrdinalIgnoreCase)) continue;
                if (found || !ReferenceEquals(message, reply)) return false;
                found = true;
            }
            if (!found) return false;
            if (owner.Branches is not null)
                foreach (ConversationBranch branch in owner.Branches)
                    if (branch?.Messages?.Exists(message => string.Equals(message?.MessageId, reply.MessageId,
                        StringComparison.OrdinalIgnoreCase)) == true) return false;
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static string? DisplayedScope(Conversation owner, ChatMessage reply, LocalChatComputerUseOutcome outcome) =>
        ReferenceEquals(reply.LocalComputerUseReceipt, outcome)
        && BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content) is { } scope
        && string.Equals(outcome.CompletedReplyScope, scope, StringComparison.Ordinal) ? scope : null;

    /// <summary>Read-only review of the exact displayed assistant reply. A
    /// review carries the original bytes; the signature check never reloads history.</summary>
    internal sealed class DispatchReview(Conversation owner, ChatMessage reply,
        LocalChatComputerUseOutcome outcome, string scope)
    {
        private readonly string _ownerId = owner.Id;
        private readonly string? _messageId = reply.MessageId;
        private readonly string _content = reply.Content;

        internal bool Matches(Conversation current, ChatMessage displayed) =>
            ReferenceEquals(owner, current) && OwnsDisplayedReceipt(current, displayed) && current.Id == _ownerId
            && ReferenceEquals(reply, displayed) && displayed.MessageId == _messageId
            && displayed.Content == _content
            && DisplayedScope(current, displayed, outcome) == scope;

        internal ComputerUseRunAttestation.VerifiedActionDispatches? Verify() =>
            Verify(WindowsComputerUseReceiptKey.TryVerifyActionDispatches);

        internal ComputerUseRunAttestation.VerifiedActionDispatches? Verify(
            Func<string, Guid, string, ComputerUseRunAttestation.VerifiedActionDispatches?> verify)
        {
            if (!Matches(owner, reply)) return null;
            string bytes = outcome.ResultJson;
            var checkedSet = verify(scope, outcome.AttemptId, bytes);
            if (!Matches(owner, reply)) return null;
            // The cryptographic verifier's result must still reconcile with the
            // exact bounded display projection, just as in Command Center.
            return checkedSet is { } set && ComputerUseGuiReceiptPresenter.MatchesDispatchSummary(bytes, set)
                ? set : null;
        }
    }

    internal static DispatchReview? CaptureDispatchReview(Conversation owner, ChatMessage reply)
    {
        if (!OwnsDisplayedReceipt(owner, reply)
            || reply.LocalComputerUseReceipt is not { AttemptId: var attempt, ResultJson: { Length: > 0 and <= LocalChatComputerUseArchive.MaximumResultChars } json } outcome
            || attempt == Guid.Empty || DisplayedScope(owner, reply, outcome) is not { } scope
            || ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json) is null)
            return null;

        // The structure can only expose the check, not authenticate it. The
        // existing verifier checks the bound aggregate and every ordinal.
        using JsonDocument document = JsonDocument.Parse(json);
        return ReadDispatchShape(document.RootElement, document.RootElement.GetProperty("guiRunReceipt"))
            == DispatchShape.Reviewable ? new(owner, reply, outcome, scope) : null;
    }

    private enum DispatchShape { NotRecorded, Reviewable, Unreviewable }

    private static DispatchShape ReadDispatchShape(JsonElement root, JsonElement receipt)
    {
        if (!root.TryGetProperty(ComputerUseActionDeliveryPolicy.ActionAttestationsField, out JsonElement actions)
            || actions.ValueKind == JsonValueKind.Null)
            return DispatchShape.NotRecorded;
        // The general presenter already checked any non-null ordinal mask
        // against the summary; this only decides whether to offer inspection.
        int expected = receipt.GetProperty("actionsAttempted").GetInt32();
        return actions.ValueKind == JsonValueKind.Array
            && expected is > 0 and <= ComputerUseActionDeliveryPolicy.MaximumActionOrdinals
            && actions.GetArrayLength() == expected && receipt.TryGetProperty("actionDeliveryOrdinalMask", out _)
            ? DispatchShape.Reviewable : DispatchShape.Unreviewable;
    }

    internal static string? BuildLine(Conversation owner, ChatMessage reply, LocalChatComputerUseOutcome? outcome) =>
        BuildLine(owner, reply, outcome,
            (scope, attempt, json) => WindowsComputerUseReceiptKey.TryVerify(scope, attempt, json, out _));

    internal static string? BuildLine(Conversation owner, ChatMessage reply, LocalChatComputerUseOutcome? outcome,
        Func<string, Guid, string, bool> verifySummary)
    {
        if (!OwnsDisplayedReceipt(owner, reply) || outcome is not { } local || local.AttemptId == Guid.Empty
            || DisplayedScope(owner, reply, local) is not { } scope) return null;
        var review = new PresentationScope(owner, reply, local);
        Guid attempt = local.AttemptId;
        string json = local.ResultJson;
        string? baseline = ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json);
        if (baseline == null) return null;
        bool verified = verifySummary(scope, attempt, json);
        if (!review.Matches(owner, reply)) return null;
        if (!verified) return "Local Computer Use receipt could not be verified";
        // The exact receipt is already verified. Only the signed discriminator
        // selects this fixed line; never trust a launcher message as evidence.
        using JsonDocument parsed = JsonDocument.Parse(json);
        JsonElement receipt = parsed.RootElement.GetProperty("guiRunReceipt");
        if (receipt.TryGetProperty("reasonCode", out JsonElement reason)
            && reason.ValueKind == JsonValueKind.String
            && reason.GetString() == ComputerUseGuiRunTrace.LocalLaunchDispatchReason)
            baseline = receipt.GetProperty("actionsDelivered").GetInt32() == 1
                ? "Local launch returned a process handle; app effect was not verified"
                : "Local launch was attempted; no process handle was recorded";
        // A visible summary is not a request to open the existing CNG
        // key again for every per-action signature in the stored reply.
        string dispatch = ReadDispatchShape(parsed.RootElement, receipt) switch
        {
            DispatchShape.NotRecorded => "no dispatch signatures recorded",
            DispatchShape.Reviewable => "dispatch signatures require a separate check",
            _ => "dispatch signatures unverified"
        };
        return baseline + " · local run summary signature verified · " + dispatch;
    }
}
