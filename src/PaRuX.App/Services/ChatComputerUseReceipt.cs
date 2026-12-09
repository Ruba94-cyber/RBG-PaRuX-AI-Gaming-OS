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
        return new LocalChatComputerUseOutcome(attemptId, Serialize(receipt, attestation));
    }

    internal static LocalChatComputerUseOutcome? CaptureDirectLaunch(Conversation owner, ChatMessage reply, bool returnedHandle)
    {
        if (owner.IsIncognito || reply.Role != "assistant") return null;
        string? scope = BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content);
        if (scope == null) return null;
        Guid attemptId = Guid.NewGuid();
        ComputerUseGuiRunReceipt receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle);
        return new LocalChatComputerUseOutcome(attemptId,
            Serialize(receipt, WindowsComputerUseReceiptKey.TrySign(scope, attemptId, receipt)));
    }

    internal static string Serialize(ComputerUseGuiRunReceipt receipt, ComputerUseReceiptBundle? attestation)
        => JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt,
            guiRunAttestation = attestation?.Run,
            guiActionAttestations = attestation?.Actions
        }, WireOptions);

    internal static string? BuildLine(string conversationId, ChatMessage reply, LocalChatComputerUseOutcome? outcome)
    {
        if (reply.IsStreaming || reply.Role != "assistant" || outcome is not { } local ||
            local.AttemptId == Guid.Empty ||
            BoundCompletedReplyId(conversationId, reply.MessageId, reply.Content) is not { } scope)
            return null;
        Guid attempt = local.AttemptId;
        string json = local.ResultJson;
        string? baseline = ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json);
        if (baseline == null) return null;
        if (!WindowsComputerUseReceiptKey.TryVerify(scope, attempt, json, out bool hasActions))
            return "Local Computer Use receipt could not be verified";
        int? actions = hasActions ? WindowsComputerUseReceiptKey.TryVerifyActions(scope, attempt, json) : null;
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
        return baseline + " · local signature verified" +
            (actions is int count ? $" · {count} signed dispatch outcomes" : "");
    }
}
