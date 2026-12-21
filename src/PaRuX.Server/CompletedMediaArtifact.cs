using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Reads one exact bounded snapshot for inline media results, without reopening the artifact.</summary>
internal static class CompletedMediaArtifact
{
    internal const long MaximumInlineBytes = 512L * 1024 * 1024;

    internal static async Task<byte[]> ReadFileAsync(string path, long maxArtifactBytes, bool requireMp4, CancellationToken ct,
        bool requirePng = false, CompleteMp4Envelope.ReviewedStoryShape? reviewedStoryShape = null)
    {
        ct.ThrowIfCancellationRequested();
        if (requirePng && !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw InvalidPng();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadAsync(input, maxArtifactBytes, requireMp4, ct, requirePng, reviewedStoryShape).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadAsync(Stream input, long maxArtifactBytes, bool requireMp4, CancellationToken ct,
        bool requirePng = false, CompleteMp4Envelope.ReviewedStoryShape? reviewedStoryShape = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!input.CanRead || !input.CanSeek || input.Position != 0)
            throw InvalidArtifact();
        long length = input.Length;
        if (length <= 0) throw InvalidArtifact();
        if (!FitsArtifactBudget(length, maxArtifactBytes))
            throw new InvalidOperationException(
                $"Generated media is {length:N0} bytes, exceeding the active execution profile artifact budget of {maxArtifactBytes:N0} bytes.");
        if (length > MaximumInlineBytes)
            throw new InvalidOperationException("The generated file exceeds the 512 MiB inline result limit.");

        byte[] bytes = new byte[(int)length];
        try { await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw InvalidArtifact(); }
        if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || input.Length != length)
            throw InvalidArtifact();
        if (requireMp4)
        {
            // Validate the bytes being sent, rather than a second pathname/handle observation.
            using var snapshot = new MemoryStream(bytes, writable: false);
            await CompleteMp4Envelope.RequireCompleteAsync(snapshot, ct, reviewedStoryShape: reviewedStoryShape).ConfigureAwait(false);
        }
        if (requirePng && !LocalPngEnvelope.IsComplete(bytes, maxArtifactBytes))
            throw InvalidPng();
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static bool FitsArtifactBudget(long artifactBytes, long maxArtifactBytes) =>
        artifactBytes >= 0 && maxArtifactBytes > 0 && artifactBytes <= maxArtifactBytes;

    private static InvalidDataException InvalidPng() =>
        new("The generated still image does not have a complete PNG envelope. No inline result was published.");

    private static InvalidDataException InvalidArtifact() =>
        new("The generated media is empty or changed during finalization. No inline result was published.");
}
