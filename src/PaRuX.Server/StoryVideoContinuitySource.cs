using System.Buffers;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record StoryIntermediateClipWitness(int Version, long SizeBytes, string Sha256);

internal sealed class VideoContinuityWitnessException()
    : IOException("The preceding story clip could not be verified. No next clip was submitted.");

internal static class StoryVideoContinuitySource
{
    internal const int Version = 1;
    private const int BufferBytes = 64 * 1024;
    private const FileAttributes NonLocal = FileAttributes.Directory | FileAttributes.ReparsePoint
        | FileAttributes.Device | FileAttributes.Offline;

    internal static async Task<T> UseAsync<T>(string original, string privateWorkspace,
        StoryIntermediateClipWitness? expected, Action<StoryIntermediateClipWitness> observed,
        Func<string, CancellationToken, Task<T>> readVerified, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected is not null && (expected.Version != Version || expected.SizeBytes is < 24 or > StoryClipProvenance.MaximumBytes
            || expected.Sha256 is not { Length: 64 } hash || !hash.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterLower(c))))
            throw new VideoContinuityWitnessException();

        string staged = Path.Combine(privateWorkspace, "verified-clip-" + Guid.NewGuid().ToString("N") + ".mp4");
        bool created = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (OperatingSystem.IsWindows() && (!EligibleNative(original) || !EligibleNativeParent(staged))
                || (File.GetAttributes(original) & NonLocal) != 0
                || (File.GetAttributes(privateWorkspace) & FileAttributes.ReparsePoint) != 0)
                throw new VideoContinuityWitnessException();
            StoryIntermediateClipWitness witnessed;
            await using (var input = OpenRead(original))
            {
                var inputId = ObserveNative(input, original);
                long length = input.Length;
                if (length is < 24 or > StoryClipProvenance.MaximumBytes || expected is not null && expected.SizeBytes != length)
                    throw new VideoContinuityWitnessException();
                await using var target = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                created = true;
                string hashValue = await DigestAsync(input, length, target, budget.Token).ConfigureAwait(false);
                RequireCurrent(input, original, inputId);
                witnessed = new(Version, length, hashValue);
                if (expected is not null && expected != witnessed)
                    throw new VideoContinuityWitnessException();
            }

            // The producer pathname is never sent to the decoder. Re-read the
            // private copy once under its retained read lease before using it.
            await using var held = OpenRead(staged);
            var heldId = ObserveNative(held, staged);
            if (held.Length != witnessed.SizeBytes
                || await DigestAsync(held, held.Length, null, budget.Token).ConfigureAwait(false) != witnessed.Sha256)
                throw new VideoContinuityWitnessException();
            held.Position = 0;
            await CompleteMp4Envelope.RequireCompleteAsync(held, budget.Token).ConfigureAwait(false);
            RequireCurrent(held, staged, heldId);
            budget.Token.ThrowIfCancellationRequested();
            observed(witnessed);
            ct.ThrowIfCancellationRequested();
            RequireCurrent(held, staged, heldId);
            T result = await readVerified(staged, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            RequireCurrent(held, staged, heldId);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VideoContinuityWitnessException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            throw new VideoContinuityWitnessException();
        }
        finally
        {
            if (created)
                try { File.Delete(staged); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static ExactCandidateFileId? ObserveNative(FileStream stream, string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!EligibleNative(path)) throw new VideoContinuityWitnessException();
        return ExactCandidateFileCustody.Read(stream, path) ?? throw new VideoContinuityWitnessException();
    }

    private static void RequireCurrent(FileStream stream, string path, ExactCandidateFileId? native)
    {
        if (native is not { } id) return;
        if (!EligibleNative(path)) throw new VideoContinuityWitnessException();
        using var current = OpenRead(path);
        if (!ExactCandidateFileCustody.MatchesPair(stream, current, path, id))
            throw new VideoContinuityWitnessException();
    }

    private static bool EligibleNative(string path) =>
        EligibleNativeParent(path) && (File.GetAttributes(path) & NonLocal) == 0;

    private static bool EligibleNativeParent(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) is { Length: 3 } root && root[1] == ':'
        && Path.GetFileName(path) is { } leaf && PaRuXPathSafety.IsSimpleFileName(leaf)
        && string.Equals(Path.GetExtension(leaf), ".mp4", StringComparison.OrdinalIgnoreCase)
        && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable
        && Path.GetDirectoryName(path) is { } parent
        && CorporatePackagePathObservation.InspectDirectoryChain(parent) == DirectoryObservation.Ordinary;

    private static async Task<string> DigestAsync(FileStream source, long length, FileStream? target, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferBytes, remaining)), ct).ConfigureAwait(false);
                if (read == 0) throw new VideoContinuityWitnessException();
                hash.AppendData(buffer, 0, read);
                if (target is not null)
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
            if (await source.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0 || source.Length != length)
                throw new VideoContinuityWitnessException();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
