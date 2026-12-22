using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Contracts;

/// <summary>Fixed-domain local transport equality only. This is not a signature, a receipt
/// verifier, or an observation of actions on the operating system.</summary>
internal static class ComputerUseReceiptObservation
{
    internal const int MaximumResultCharacters = 32_768;
    internal const int MaximumResultBytes = MaximumResultCharacters * 3;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string? Fingerprint(string? observed)
    {
        if (observed is not { Length: > 0 and <= MaximumResultCharacters }) return null;
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(observed); }
        catch (EncoderFallbackException) { return null; }
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("PaRuX.CommandCenter.ReceiptObservation.v1\0"u8);
            hash.AppendData(bytes);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal const string PendingReviewQuery = "receiptReview";
    internal const string PendingReviewValue = "verifying";

    internal static bool IsFingerprint(string? value) => value is { Length: 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool IsTerminalStatus(string? status) =>
        status is AgentTaskStatus.Completed or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled;

    internal static bool IsIndependentReviewPending(string? status, string? verificationStatus) =>
        status == AgentTaskStatus.Verifying && verificationStatus is null or "unverified";

    internal static bool IsReviewableStatus(string? status, string? verificationStatus, bool includePending = false) =>
        IsTerminalStatus(status) && IsVerificationStatus(verificationStatus)
        || includePending && IsIndependentReviewPending(status, verificationStatus);

    internal static bool IsVerificationStatus(string? status) =>
        status is null or "pass" or "fail" or "error" or "inconclusive" or "unverified";
}
