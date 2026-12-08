using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class StoryMediaClient
{
    internal const string RuntimePackageName = StoryEncoderRelease.PackageName;
    private const long MaximumBytes = 128L * 1024 * 1024;
    private const long MaximumWheelBytes = 64L * 1024 * 1024;
    private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(6));

    private static HttpRequestMessage Post(string suffix)
    {
        ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
        var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint.TrimEnd('/') + "/api/v1/media/story-clips/" + suffix);
        request.Headers.Add("X-PaRuX-Token", server.Token);
        return request;
    }

    // Only the explicit desktop file chooser calls this method; no chat-typed or model-selected path is accepted.
    internal static async Task<bool> ProvisionRuntimeAsync(string localPath, CancellationToken ct)
    {
        if (!string.Equals(Path.GetFileName(localPath), RuntimePackageName, StringComparison.OrdinalIgnoreCase)
            || !Path.IsPathFullyQualified(localPath) || localPath.StartsWith(@"\\", StringComparison.Ordinal)
            || localPath.StartsWith("//", StringComparison.Ordinal))
            throw new StoryMediaException("invalid_wheel");
        string root = Path.GetPathRoot(localPath) ?? string.Empty;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable)
            || !IsUnredirected(localPath, isDirectory: false))
            throw new StoryMediaException("invalid_wheel");

        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != StoryEncoderRelease.PackageBytes || file.Length > MaximumWheelBytes) throw new StoryMediaException("invalid_wheel");
        using var request = Post("runtime");
        request.Content = new StreamContent(file);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = file.Length;
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new StoryMediaException((int)response.StatusCode is 422 or 413 ? "invalid_wheel" : "wheel_unavailable");
        string? status = await ReadSmallStringAsync(response.Content, "status", ct).ConfigureAwait(false);
        return status switch
        {
            "runtime-provisioned" => true,
            "runtime-already-verified" => false,
            _ => throw new StoryMediaException("wheel_unavailable")
        };
    }

    internal static async Task<bool> VerifyCoreClipAsync(string scope, StoryClipCheckItem expected, CancellationToken ct)
    {
        using var request = Post("validate");
        request.Content = JsonContent.Create(new StoryClipCheckRequest(scope, [expected]));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 4096) return false;
        try
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buffer = new byte[4097];
            int read = await body.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, throwOnEndOfStream: false,
                cancellationToken: ct).ConfigureAwait(false);
            if (read is <= 0 or > 4096) return false;
            var result = JsonSerializer.Deserialize<StoryClipCheckResult>(buffer.AsSpan(0, read), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return result is { Status: "verified-not-assembled", Clips.Count: 1 }
                && result.Clips[0] is { SizeBytes: > 0 } actual
                && actual.JobId == expected.JobId && actual.RevisionId == expected.RevisionId
                && string.Equals(actual.Sha256, expected.OutputSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    internal static Task<ChatAttachment> AssembleAsync(StoryClipCheckRequest selection, CancellationToken ct) =>
        AssembleCoreAsync("assemble", selection, requireLocal: false, ct);

    internal static Task<ChatAttachment> AssembleNarratedAsync(StoryNarratedExportRequest request, CancellationToken ct) =>
        AssembleCoreAsync("assemble-narrated", request, requireLocal: true, ct);

    private static async Task<ChatAttachment> AssembleCoreAsync<T>(string route, T payload, bool requireLocal, CancellationToken ct)
    {
        using var request = Post(route);
        if (requireLocal && (request.RequestUri is not { IsAbsoluteUri: true, UserInfo.Length: 0 } endpoint
            || endpoint.Scheme is not ("http" or "https")
            || !System.Net.IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var address)
            || !System.Net.IPAddress.IsLoopback(address)))
            throw new StoryMediaException("invalid_story_narration");
        request.Content = JsonContent.Create(payload);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? code = await ReadSmallStringAsync(response.Content, "code", ct).ConfigureAwait(false);
            throw new StoryMediaException(code ?? "story_assembly_failed");
        }

        long length = response.Content.Headers.ContentLength ?? 0;
        if (length is < 12 or > MaximumBytes || response.Content.Headers.ContentType?.MediaType != "video/mp4"
            || !response.Headers.TryGetValues("X-PaRuX-Story-SHA256", out var digests))
            throw new StoryMediaException("invalid_story_output");
        string[] hashes = digests.Take(2).ToArray();
        string? digest = hashes.Length == 1 ? hashes[0] : null;
        if (!ChatCharacterReferencePolicy.IsDigest(digest)) throw new StoryMediaException("invalid_story_output");

        StorageQuotaService.EnsureCapacity(length);
        string folder = AppPaths.GeneratedVideosDir;
        if (!Directory.Exists(folder) || !IsUnredirected(folder, isDirectory: true)) throw new StoryMediaException("managed_storage_unavailable");
        string id = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(folder, id + ".story.partial");
        string final = Path.Combine(folder, id + ".mp4");
        bool created = false;
        try
        {
            await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                byte[] buffer = new byte[64 * 1024];
                await input.ReadExactlyAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
                if (!buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new StoryMediaException("invalid_story_output");
                await output.WriteAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
                hash.AppendData(buffer.AsSpan(0, 12));
                long remaining = length - 12;
                while (remaining > 0)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
                    if (read == 0) throw new StoryMediaException("invalid_story_output");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                }
                if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0
                    || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest!)))
                    throw new StoryMediaException("invalid_story_output");
                output.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(staging, final); // complete bytes only; never replace another file
            created = false;
            return new ChatAttachment { LocalPath = final, FileName = "story.mp4", MediaType = "video/mp4", SizeBytes = length };
        }
        finally
        {
            if (created) { try { File.Delete(staging); } catch { } }
        }
    }

    private static async Task<string?> ReadSmallStringAsync(HttpContent content, string key, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 4096) return null;
        try
        {
            await using Stream body = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buffer = new byte[4097];
            int read = await body.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, throwOnEndOfStream: false,
                cancellationToken: ct).ConfigureAwait(false);
            if (read is <= 0 or > 4096) return null;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, read));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsUnredirected(string path, bool isDirectory)
    {
        FileAttributes flags = File.GetAttributes(path);
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0
            || flags.HasFlag(FileAttributes.Directory) != isDirectory) return false;
        for (string? directory = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(directory);
            directory = Path.GetDirectoryName(directory))
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}

internal sealed class StoryMediaException(string code) : IOException(code)
{
    internal string Code { get; } = code;
}
