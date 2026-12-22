using PaRuX.Services;

namespace PaRuX.UpdateHelper;

/// <summary>One protected pair reviewed before waiting. A second valid release
/// is not equivalent to the exact pair already admitted to that wait.</summary>
internal static class ProtectedUpdateWaitReview
{
    internal sealed record Observed(SignedAppUpdateManifest Manifest, string EnvelopeJson);

    private sealed record ExactPair(
        int Schema, string Version, string Architecture, string SourceCommit, string PackageUrl,
        string PackageSha256, long PackageSize, long Issued, string? ReleaseNotesUrl, string Envelope)
    {
        internal static ExactPair Capture(Observed value)
        {
            SignedAppUpdateManifest m = value.Manifest;
            return new(m.SchemaVersion, m.Version, m.Architecture, m.SourceCommit, m.PackageUrl,
                m.PackageSha256, m.PackageSizeBytes, m.IssuedUtc.ToBinary(), m.ReleaseNotesUrl, value.EnvelopeJson);
        }
    }

    internal static async Task RequireSameAfterExitAsync(Observed before,
        Func<Task> waitForDesktop, Func<Task<Observed>> independentlyVerifyPair)
    {
        // Freeze the complete evidence before invoking either asynchronous callback.
        ExactPair expected = ExactPair.Capture(before);
        await waitForDesktop().ConfigureAwait(false);
        Observed after = await independentlyVerifyPair().ConfigureAwait(false);
        if (ExactPair.Capture(after) != expected)
            throw new InvalidDataException("The protected update pair changed while waiting for PaRuX Desktop.");
    }

    internal static async Task<string> ReadExactEnvelopeAsync(string path, int maxBytes)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length <= 0 || length > maxBytes)
            throw new InvalidDataException("Signed update envelope size is outside the allowed bound.");
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes).ConfigureAwait(false);
        if (stream.ReadByte() != -1 || stream.Length != length)
            throw new InvalidDataException("The signed update envelope changed during verification.");
        // One exact valid UTF-8 envelope, without repairing ambiguous input.
        return new System.Text.UTF8Encoding(false, true).GetString(bytes);
    }
}
