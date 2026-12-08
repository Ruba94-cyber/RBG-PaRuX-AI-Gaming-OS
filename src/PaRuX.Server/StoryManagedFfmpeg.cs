using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server;

// Only the independently reviewed Story wheel is executable. Nothing is selected from Avatar,
// PATH/WinGet, a Python process, an environment variable or an installed RECORD.
internal static class StoryManagedFfmpeg
{
    internal const long MaximumWheelBytes = 64L * 1024 * 1024;
    private const long MaximumBinaryBytes = 128L * 1024 * 1024;

    internal static readonly StoryWheelPin Release = new(StoryEncoderRelease.PackageBytes, StoryEncoderRelease.PackageSha256,
        StoryEncoderRelease.BinaryMember, StoryEncoderRelease.RecordMember, StoryEncoderRelease.BinaryBytes, StoryEncoderRelease.BinarySha256);

    internal static Task<StoryFfmpegLease?> ResolveAsync(CancellationToken ct) =>
        SupportedPlatform ? ResolveProvisionedAsync(StoryRuntimeProvisioner.CurrentVersionDirectory, Release, ct)
            : Task.FromResult<StoryFfmpegLease?>(null);

    internal static bool SupportedPlatform => OperatingSystem.IsWindows()
        && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;

    internal static async Task<StoryFfmpegLease?> ResolveProvisionedAsync(string directory, StoryWheelPin pin, CancellationToken ct)
    {
        if (!await VerifyWheelAsync(Path.Combine(directory, StoryRuntimeProvisioner.WheelName), pin, ct).ConfigureAwait(false))
            return null;
        return await OpenVerifiedBinaryAsync(Path.Combine(directory, StoryRuntimeProvisioner.BinaryName), pin, ct)
            .ConfigureAwait(false);
    }

    internal static async Task<bool> VerifyWheelAsync(string wheel, StoryWheelPin pin, CancellationToken ct, Stream? extracted = null)
    {
        try
        {
            if (pin.PackageBytes is <= 0 or > MaximumWheelBytes || pin.BinaryBytes is < 1024 * 1024 or > MaximumBinaryBytes
                || !IsUnredirectedFile(wheel)) return false;
            await using var archiveFile = new FileStream(wheel, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (archiveFile.Length != pin.PackageBytes || !CryptographicOperations.FixedTimeEquals(
                await SHA256.HashDataAsync(archiveFile, ct).ConfigureAwait(false), Convert.FromHexString(pin.PackageSha256)))
                return false;

            // Authenticate the entire archive before interpreting any entry. Its embedded RECORD is corroboration,
            // not the trust anchor: both the package and executable independently match the compiled release pin.
            archiveFile.Position = 0;
            using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read, leaveOpen: true);
            ZipArchiveEntry[] binaries = archive.Entries.Where(entry => entry.FullName == pin.BinaryMember).ToArray();
            ZipArchiveEntry[] records = archive.Entries.Where(entry => entry.FullName == pin.RecordMember).ToArray();
            if (binaries.Length != 1 || records.Length != 1 || binaries[0].Length != pin.BinaryBytes
                || records[0].Length is <= 0 or > 64 * 1024) return false;

            byte[] binaryDigest = Convert.FromHexString(pin.BinarySha256);
            await using (Stream record = records[0].Open())
            {
                byte[] recordBytes = new byte[(int)records[0].Length];
                await record.ReadExactlyAsync(recordBytes, ct).ConfigureAwait(false);
                var rows = Encoding.UTF8.GetString(recordBytes).Split('\n', StringSplitOptions.TrimEntries)
                    .Where(line => line.StartsWith(pin.BinaryMember + ",", StringComparison.Ordinal)).ToArray();
                string expectedRecord = pin.BinaryMember + ",sha256=" +
                    Convert.ToBase64String(binaryDigest).TrimEnd('=').Replace('+', '-').Replace('/', '_')
                    + "," + pin.BinaryBytes.ToString(CultureInfo.InvariantCulture);
                if (rows.Length != 1 || rows[0] != expectedRecord) return false;
            }

            await using Stream binary = binaries[0].Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[64 * 1024];
            long remaining = pin.BinaryBytes;
            while (remaining > 0)
            {
                int read = await binary.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0) return false;
                hash.AppendData(buffer.AsSpan(0, read));
                if (extracted != null) await extracted.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
            return await binary.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) == 0
                && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), binaryDigest);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException or FormatException)
        {
            return false;
        }
    }

    private static async Task<StoryFfmpegLease?> OpenVerifiedBinaryAsync(string executable, StoryWheelPin pin, CancellationToken ct)
    {
        try
        {
            if (!IsUnredirectedFile(executable)) return null;
            var input = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            bool retain = false;
            try
            {
                if (input.Length != pin.BinaryBytes || !CryptographicOperations.FixedTimeEquals(
                    await SHA256.HashDataAsync(input, ct).ConfigureAwait(false), Convert.FromHexString(pin.BinarySha256)))
                    return null;
                // Keep the installed executable open without write or delete sharing during Windows process launch.
                retain = true;
                return new StoryFfmpegLease(executable, input);
            }
            finally
            {
                if (!retain) await input.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsUnredirectedFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        for (string? directory = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(directory);
            directory = Path.GetDirectoryName(directory))
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}

internal sealed record StoryWheelPin(long PackageBytes, string PackageSha256, string BinaryMember, string RecordMember,
    long BinaryBytes, string BinarySha256);

internal sealed record StoryFfmpegLease(string Path, Stream? ReadLock = null) : IDisposable
{
    public void Dispose() => ReadLock?.Dispose();
}
