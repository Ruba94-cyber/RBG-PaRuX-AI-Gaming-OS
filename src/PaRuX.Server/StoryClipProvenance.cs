using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

// The generated witness is never part of MediaAsset's shared wire representation.
internal static class StoryClipProvenance
{
    internal const int MaximumClips = 12;
    internal const long MaximumBytes = 256L * 1024 * 1024;
    private static readonly ConditionalWeakTable<MediaAsset, StoryCoreOutput> Outputs = new();

    internal static StoryClipBinding? Admit(MediaJobRequest request, string owner, string type)
    {
        if (request.StoryClip is not { } binding) return null;
        if (owner != "desktop" || type != "video" || string.IsNullOrWhiteSpace(request.SourceImageBase64)
            || request.ConversationId != null || request.CreateMediaConversationAnchor || !IsId(binding.ScopeId) || !IsId(binding.RevisionId))
            throw new InvalidDataException("A story clip requires desktop ownership, an explicit video start image, and valid storyboard and revision IDs.");
        return new StoryClipBinding(binding.ScopeId.ToLowerInvariant(), binding.RevisionId.ToLowerInvariant());
    }

    internal static void RecordOutput(MediaAsset asset, string path, byte[] bytes, string outputRoot)
    {
        if (bytes.LongLength is < 12 or > MaximumBytes || !IsVideoHeader(bytes, asset.MediaType)
            || !TryOwnedOutput(path, outputRoot, asset.MediaType, out string? fullPath))
            return;
        Outputs.Add(asset, new StoryCoreOutput(fullPath!, asset.MediaType, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
    }

    internal static StoryCoreOutput? TakeOutput(MediaAsset asset) =>
        Outputs.TryGetValue(asset, out StoryCoreOutput? witness) ? witness : null;

    internal static bool ValidRequest(StoryClipCheckRequest? request)
    {
        if (request == null || !IsId(request.ScopeId) || request.Clips is not { Count: >= 1 and <= MaximumClips })
            return false;
        var jobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var revisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return request.Clips.All(item => item != null && IsId(item.JobId) && IsId(item.RevisionId)
            && IsHash(item.StartImageSha256) && IsHash(item.OutputSha256) && jobs.Add(item.JobId) && revisions.Add(item.RevisionId));
    }

    internal static bool Matches(StoryCoreClip? clip, string owner, string type, string state, string scope, StoryClipCheckItem expected) =>
        clip?.Output != null && owner == "desktop" && type == "video" && state == "completed"
        && clip.Binding != null && IsHash(clip.StartImageSha256) && EqualsId(clip.StartImageSha256, expected.StartImageSha256)
        && EqualsId(clip.Binding.ScopeId, scope)
        && EqualsId(clip.Binding.RevisionId, expected.RevisionId) && EqualsId(clip.Output.Sha256, expected.OutputSha256);

    internal static async Task<bool> VerifyAsync(StoryCoreOutput output, string outputRoot, CancellationToken ct, Stream? stage = null)
    {
        if (output.SizeBytes is < 12 or > MaximumBytes || !IsHash(output.Sha256)
            || !TryOwnedOutput(output.Path, outputRoot, output.MediaType, out string? path))
            return false;
        try
        {
            await using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != output.SizeBytes) return false;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[64 * 1024];
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
            if (!IsVideoHeader(buffer.AsSpan(0, 12), output.MediaType)) return false;
            hash.AppendData(buffer.AsSpan(0, 12));
            if (stage != null) await stage.WriteAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
            long remaining = output.SizeBytes - 12;
            while (remaining > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0) return false;
                hash.AppendData(buffer.AsSpan(0, read));
                if (stage != null) await stage.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
            return await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) == 0
                && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(output.Sha256));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool EqualsId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsId(string? value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty;
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool IsVideoHeader(ReadOnlySpan<byte> bytes, string mediaType) => bytes.Length >= 12 && (mediaType switch
    {
        "video/mp4" => bytes.Slice(4, 4).SequenceEqual("ftyp"u8),
        "video/webm" => bytes[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
        _ => false
    });

    private static bool TryOwnedOutput(string? path, string outputRoot, string type, out string? fullPath)
    {
        fullPath = null;
        string? extension = type switch { "video/mp4" => ".mp4", "video/webm" => ".webm", _ => null };
        if (extension == null || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
            string full = Path.GetFullPath(path);
            string relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative == "." || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !string.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                return false;
            if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            string directory = root;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            string? parent = Path.GetDirectoryName(relative);
            if (!string.IsNullOrEmpty(parent))
                foreach (string part in parent.Split(Path.DirectorySeparatorChar))
                {
                    directory = Path.Combine(directory, part);
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
                }
            fullPath = full;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal sealed record StoryCoreClip(StoryClipBinding Binding, string StartImageSha256, StoryCoreOutput? Output);
internal sealed record StoryCoreOutput(string Path, string MediaType, long SizeBytes, string Sha256);
