using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class StoryMediaClient
{
    internal const string RuntimePackageName = StoryEncoderRelease.PackageName;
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

    internal static async Task<bool> RecoverClipAsync(WorkflowQueueIdentity peer, StoryClipRecoveryRequest selection,
        Func<ChatAttachment, string, bool> commit, Func<bool> ownsVisit, CancellationToken ct,
        bool waitForNewReceipt = false)
    {
        bool OwnsPeer() => !ct.IsCancellationRequested && ownsVisit()
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;

        if (!OwnsPeer()) return false;
        using var client = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == peer.Endpoint.Port && OwnsPeer()
                ? new[] { new PaRuX.Server.ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath) }
                : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false)) { Timeout = TimeSpan.FromMinutes(2) };
        using var response = await ReadExactAsync().ConfigureAwait(false);
        if (response is null) return false;

        async Task<HttpResponseMessage?> ReadExactAsync()
        {
            // A just-completed job can briefly precede its durable journal write.
            // Poll only the exact existing receipt; do not retry an engine or another Core.
            for (int attempt = 0; OwnsPeer(); attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(peer.Endpoint, "/api/v1/media/story-clips/recover"))
                {
                    Content = JsonContent.Create(selection)
                };
                request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
                if (!OwnsPeer()) return null;
                var observed = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!waitForNewReceipt || observed.StatusCode != System.Net.HttpStatusCode.NotFound || attempt >= 3)
                    return observed;
                observed.Dispose();
                await Task.Delay((attempt + 1) * 80, ct).ConfigureAwait(false);
            }
            return null;
        }
        if (StoryClipRecoveryBody.ReadReceipt(response, selection.JobId, OwnsPeer) is not { } receipt) return false;
        long length = receipt.Length;
        string digest = receipt.Digest;

        string folder = AppPaths.GeneratedVideosDir;
        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
        StorageQuotaService.EnsureCapacity(length);
        string id = Guid.NewGuid().ToString("N");
        string partial = Path.Combine(folder, id + ".story.partial");
        string final = Path.Combine(folder, id + ".mp4");
        string? owned = null;
        try
        {
            await using (var stage = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                owned = partial;
                if (!await StoryClipRecoveryBody.CopyAsync(response, stage, receipt, OwnsPeer, ct).ConfigureAwait(false))
                    return false;
                stage.Flush(flushToDisk: true);
            }
            if (!OwnsPeer()) return false;
            StoryNarrationWav.RequireOrdinaryWindowsStagePath(partial, directory: false);
            File.Move(partial, final);
            owned = final;
            await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(final);
            if (held.Length != length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                await System.Security.Cryptography.SHA256.HashDataAsync(held, ct).ConfigureAwait(false), Convert.FromHexString(digest))
                || !OwnsPeer() || !commit(new ChatAttachment { Id = id, LocalPath = final, FileName = "story-clip.mp4",
                    MediaType = "video/mp4", SizeBytes = length, MediaJobId = selection.JobId }, digest)) return false;
            owned = null;
            return true;
        }
        finally
        {
            if (owned is not null)
            {
                try
                {
                    StoryNarrationWav.RequireOrdinaryWindowsStagePath(owned, directory: false);
                    File.Delete(owned);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
        }

    }

    internal static Task<ChatAttachment> AssembleAsync(StoryClipCheckRequest selection, CancellationToken ct) =>
        AssembleCoreAsync("assemble", selection, requireNarration: false, ct);

    internal static Task<ChatAttachment> AssembleNarratedAsync(StoryNarratedExportRequest request, CancellationToken ct) =>
        AssembleCoreAsync("assemble-narrated", request, requireNarration: true, ct);

    private static async Task<ChatAttachment> AssembleCoreAsync<T>(string route, T payload, bool requireNarration, CancellationToken ct)
    {
        using var request = Post(route);
        if (requireNarration && (request.RequestUri is not { IsAbsoluteUri: true, UserInfo.Length: 0 } endpoint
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
        if (length is < StoryExportBody.MinimumBytes or > StoryExportBody.MaximumBytes || response.Content.Headers.ContentType?.MediaType != "video/mp4"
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
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                created = true;
                if (!await StoryExportBody.TryCopyAsync(input, output, length, Convert.FromHexString(digest!), ct, requireNarration).ConfigureAwait(false))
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
