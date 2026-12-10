using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PaRuX.Services;

/// <summary>Per-user, device-local Windows KSP signer for redacted worker receipts.
/// A signature authenticates the local producer, not independent observation or goal PASS.</summary>
internal static class WindowsComputerUseReceiptKey
{
    private const string KeyName = "PaRuX.ComputerUse.WorkerOutcome.v1";
    private static readonly object KeyGate = new();
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    internal static ComputerUseReceiptBundle? TrySign(string taskId, Guid runId, ComputerUseGuiRunReceipt receipt)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            lock (KeyGate)
            {
                using CngKey key = CngKey.Exists(KeyName, Provider)
                    ? CngKey.Open(KeyName, Provider) : CngKey.Create(CngAlgorithm.ECDsaP256, KeyName,
                        new CngKeyCreationParameters
                        {
                            Provider = Provider,
                            ExportPolicy = CngExportPolicies.None,
                            KeyUsage = CngKeyUsages.Signing
                        });
                if (!IsExpectedKey(key)) return null;
                using var signer = new ECDsaCng(key);
                ComputerUseReceiptAttestation? run = ComputerUseRunAttestation.Sign(
                    signer, taskId, runId, DateTimeOffset.UtcNow, receipt);
                if (run is null) return null;
                try { return new(run, ComputerUseRunAttestation.SignActions(signer, taskId, run, receipt)); }
                catch (Exception ex) when (Unavailable(ex)) { return new(run, null); }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal static bool TryVerify(string taskId, Guid expectedRun, string resultJson, out bool hasActionSet)
    {
        (bool verified, bool hasActions) = VerifyWithExistingKey((false, false), verifier =>
        {
            bool valid = ComputerUseRunAttestation.Verify(verifier, taskId, resultJson, DateTimeOffset.UtcNow,
                out bool present, expectedRun);
            return (valid, present);
        });
        hasActionSet = hasActions;
        return verified;
    }

    internal static int? TryVerifyActions(string taskId, Guid expectedRun, string resultJson) =>
        VerifyWithExistingKey<int?>(null, verifier =>
            ComputerUseRunAttestation.VerifyActions(verifier, taskId, resultJson, DateTimeOffset.UtcNow, expectedRun));

    internal static ComputerUseRunAttestation.VerifiedActionDispatches? TryVerifyActionDispatches(
        string taskId, Guid expectedRun, string resultJson) =>
        VerifyWithExistingKey<ComputerUseRunAttestation.VerifiedActionDispatches?>(null, verifier =>
            ComputerUseRunAttestation.VerifyActionDispatches(verifier, taskId, resultJson, DateTimeOffset.UtcNow, expectedRun));

    /// <summary>Verify an already structurally admitted envelope with the same existing local
    /// key for its run summary and every supplied action. This does not independently observe OS effects.</summary>
    internal static bool TryVerifyAcceptedEnvelope(string taskId, Guid expectedRun, string resultJson,
        int? expectedActionCount) =>
        VerifyWithExistingKey(false, verifier => ComputerUseRunAttestation.VerifyAcceptedEnvelope(
            verifier, taskId, expectedRun, resultJson, DateTimeOffset.UtcNow, expectedActionCount));

    private static T VerifyWithExistingKey<T>(T unavailable, Func<ECDsa, T> verify)
    {
        if (!OperatingSystem.IsWindows()) return unavailable;
        try
        {
            lock (KeyGate)
            {
                // Receipt content cannot enroll a key or trigger key creation.
                if (!CngKey.Exists(KeyName, Provider)) return unavailable;
                using CngKey key = CngKey.Open(KeyName, Provider);
                if (!IsExpectedKey(key)) return unavailable;
                using var verifier = new ECDsaCng(key);
                return verify(verifier);
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { return unavailable; }
    }

    private static bool IsExpectedKey(CngKey key) =>
        key.Algorithm == CngAlgorithm.ECDsaP256 && key.KeySize == 256 && !key.IsMachineKey && !key.IsEphemeral
        && key.ExportPolicy == CngExportPolicies.None && key.KeyUsage == CngKeyUsages.Signing;

    private static bool Unavailable(Exception ex) =>
        ex is CryptographicException or UnauthorizedAccessException or NotSupportedException
            or ExternalException or TypeInitializationException or InvalidOperationException or ArgumentException or System.IO.IOException
            or System.Security.SecurityException;
}
