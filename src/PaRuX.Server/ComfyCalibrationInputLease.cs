using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

internal sealed record ComfyCalibrationFileReceipt(string Role, long Length, string Sha256);
internal sealed record ComfyCalibrationInputReceipt(string GraphSha256, IReadOnlyList<ComfyCalibrationFileReceipt> Files);

/// <summary>Full-byte observations of the files selected for one explicit calibration. This is not a loader byte attestation.</summary>
internal sealed class ComfyCalibrationInputLease : IAsyncDisposable
{
    internal const long MaximumInputBytes = 64L * 1024 * 1024 * 1024;
    private readonly List<FileStream> _files;
    internal ComfyCalibrationInputReceipt Receipt { get; }

    private ComfyCalibrationInputLease(List<FileStream> files, ComfyCalibrationInputReceipt receipt)
    {
        _files = files;
        Receipt = receipt;
    }

    internal static async Task<ComfyCalibrationInputLease> OpenAsync(
        ComfyCalibrationHarness.CalibrationWorkflowTarget target, CancellationToken ct,
        long maximumInputBytes = MaximumInputBytes)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumInputBytes is <= 0 or > MaximumInputBytes) throw new ArgumentOutOfRangeException(nameof(maximumInputBytes));
        var files = new List<FileStream>(3);
        var roles = new List<string>(3);
        var lengthSnapshot = new List<long>(3);
        try
        {
            long total = 0;
            foreach ((string role, string? path) in new[]
            {
                ("checkpoint", target.MainPath), ("text_encoder", target.TextEncoderPath), ("vae", target.VaePath)
            })
            {
                if (path is null) continue;
                ct.ThrowIfCancellationRequested();
                RequireOrdinaryLocalFile(path);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                files.Add(stream);
                long length = stream.Length;
                if (length <= 0 || length > maximumInputBytes - total)
                    throw new InvalidDataException("Calibration input verification exceeds the local read budget.");
                total += length;
                roles.Add(role);
                lengthSnapshot.Add(length);
            }

            var observed = new List<ComfyCalibrationFileReceipt>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                FileStream stream = files[i];
                byte[] hash = await HashBoundedAsync(stream, lengthSnapshot[i], ct).ConfigureAwait(false);
                if (stream.Position != lengthSnapshot[i] || stream.Length != lengthSnapshot[i])
                    throw new InvalidDataException("A calibration input size changed during verification.");
                observed.Add(new(roles[i], lengthSnapshot[i], Convert.ToHexString(hash)));
            }

            string graph = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Workflow.ToJsonString())));
            return new ComfyCalibrationInputLease(files, new(graph, observed.ToArray()));
        }
        catch
        {
            foreach (FileStream f in files) await f.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<byte[]> HashBoundedAsync(Stream stream, long length, CancellationToken ct)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = length;
            while (remaining > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("A calibration input ended during verification.");
                remaining -= read;
                sha.AppendData(buffer.AsSpan(0, read));
            }
            return sha.GetHashAndReset();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static void RequireOrdinaryLocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("A calibration input is not a local file.");
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && (full.Length < 4 || full[1] != ':' || full.IndexOf(':', 2) >= 0
            || new DriveInfo(Path.GetPathRoot(full)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new InvalidDataException("A calibration input is not on an ordinary local drive.");
        FileAttributes attrs = File.GetAttributes(full);
        if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("A redirected or non-file calibration input cannot be verified.");
        for (DirectoryInfo? parent = new(Path.GetDirectoryName(full)!); parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A redirected calibration folder cannot be verified.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (FileStream f in _files) await f.DisposeAsync().ConfigureAwait(false);
    }
}
