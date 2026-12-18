using System.Security.Cryptography;

namespace PaRuX.Contracts;

/// <summary>Bounds the Create upload allocation before encoding the picked audio for local Core.</summary>
public static class LocalTranscriptionUpload
{
    // 45 MiB becomes 60 MiB in base64, leaving room in Core's 64 MiB JSON request limit.
    public const int MaximumBytes = 45 * 1024 * 1024;

    public static bool IsAllowedSize(long length) => length is > 0 and <= MaximumBytes;

    /// <summary>Content observed when an existing output was explicitly selected, without retaining the audio in memory.</summary>
    public sealed class ReviewedOutput
    {
        private readonly byte[] _digest;
        private readonly int _length;

        public ReviewedOutput(byte[] bytes)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            if (!IsAllowedSize(bytes.Length))
                throw new InvalidDataException("The reviewed audio is empty or too large.");
            _length = bytes.Length;
            _digest = SHA256.HashData(bytes);
        }

        private ReviewedOutput(int length, byte[] digest) => (_length, _digest) = (length, digest);

        /// <summary>Review an exact ordinary output on the caller's already admitted local path.
        /// The selection-only step never allocates or retains the whole audio payload.</summary>
        public static async Task<ReviewedOutput> CaptureAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = file.Length;
            if (!IsAllowedSize(length))
                throw new InvalidDataException("The selected audio must be non-empty and at most 45 MiB.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] staging = new byte[(int)Math.Min(length, 64 * 1024)];
            for (long remaining = length; remaining > 0;)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(staging.Length, remaining);
                await file.ReadExactlyAsync(staging.AsMemory(0, count), ct).ConfigureAwait(false);
                hash.AppendData(staging, 0, count);
                remaining -= count;
            }
            if (await file.ReadAsync(staging.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The selected audio changed during the read.");
            ct.ThrowIfCancellationRequested();
            return new ReviewedOutput((int)length, hash.GetHashAndReset());
        }

        public bool Matches(byte[] candidate) => candidate.Length == _length
            && CryptographicOperations.FixedTimeEquals(_digest, SHA256.HashData(candidate));
    }

    public static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (!IsAllowedSize(length))
            throw new InvalidDataException("The selected audio must be non-empty and at most 45 MiB.");
        byte[] bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The selected audio changed during the read.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
}
