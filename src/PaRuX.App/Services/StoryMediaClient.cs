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

    internal static async Task<SceneCheck?> CheckCurrentSceneAsync(WorkflowQueueIdentity peer, string scope,
        StoryClipCheckItem expected, long expectedBytes, bool includeSubmittedVideoRoute, Func<bool> ownsVisit, CancellationToken ct)
    {
        bool OwnsPeer() => !ct.IsCancellationRequested && ownsVisit()
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
        if (!OwnsPeer()) return null;

        using var client = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == peer.Endpoint.Port && OwnsPeer()
                ? new[] { new PaRuX.Server.ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath) }
                : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false)) { Timeout = TimeSpan.FromSeconds(30) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(peer.Endpoint, "/api/v1/media/story-clips/validate"))
        {
            Content = JsonContent.Create(new StoryClipCheckRequest(scope, [expected])
                { IncludeSubmittedVideoRoute = includeSubmittedVideoRoute })
        };
        request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
        if (!OwnsPeer()) return null;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        SceneCheck? observed = await ReadCurrentSceneCheckAsync(response, expected, expectedBytes, OwnsPeer, deadline.Token).ConfigureAwait(false);
        return !includeSubmittedVideoRoute && observed is not null ? new SceneCheck(null) : observed;
    }

    internal sealed record SceneCheck(StorySubmittedVideoRoute? Route);

    internal static async Task<SceneCheck?> ReadCurrentSceneCheckAsync(HttpResponseMessage response,
        StoryClipCheckItem expected, long expectedBytes, Func<bool> ownsVisit, CancellationToken ct)
    {
        const int cap = 4096;
        if (!ownsVisit() || ct.IsCancellationRequested || response.StatusCode != System.Net.HttpStatusCode.OK
            || response.Content.Headers.ContentRange is not null || response.Content.Headers.Contains("Content-Range")
            || response.Content.Headers.ContentLength is <= 0 or > cap
            || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        try
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buffer = new byte[cap + 1];
            int read = await body.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, throwOnEndOfStream: false,
                cancellationToken: ct).ConfigureAwait(false);
            if (!ownsVisit() || ct.IsCancellationRequested || read is <= 0 or > cap
                || response.Content.Headers.ContentLength is { } length && length != read) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, read), new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = json.RootElement;
            if (!Unique(root, "status", out var status) || String(status) != "verified-not-assembled"
                || !Unique(root, "clips", out var clips) || clips.ValueKind != JsonValueKind.Array || clips.GetArrayLength() != 1)
                return null;
            JsonElement clip = clips[0];
            if (!Unique(clip, "jobId", out var id) || String(id) != expected.JobId
                || !Unique(clip, "revisionId", out var revision) || String(revision) != expected.RevisionId
                || !Unique(clip, "sizeBytes", out var size) || size.ValueKind != JsonValueKind.Number
                || !size.TryGetInt64(out long bytes) || bytes <= 0 || bytes != expectedBytes
                || !Unique(clip, "sha256", out var hash) || !string.Equals(String(hash), expected.OutputSha256, StringComparison.OrdinalIgnoreCase))
                return null;

            // Old Core can confirm the bytes while knowing nothing about submitted models.
            // Malformed or ambiguous optional attribution never changes the byte verdict.
            StorySubmittedVideoRoute? route = null;
            if (response.Headers.CacheControl?.NoStore == true && Unique(clip, "submittedVideoRoute", out var fields)
                && Unique(fields, "primary", out var primary) && Unique(fields, "secondary", out var secondary)
                && Unique(fields, "buildTag", out var tag) && Unique(fields, "buildVariant", out var variant)
                && (secondary.ValueKind is JsonValueKind.Null or JsonValueKind.String)
                && String(primary) is { } primaryName && String(tag) is { } buildTag && String(variant) is { } buildVariant)
            {
                var candidate = new StorySubmittedVideoRoute(primaryName, String(secondary), buildTag, buildVariant);
                if (candidate.HasSafeLabels()) route = candidate;
            }
            return ownsVisit() && !ct.IsCancellationRequested ? new SceneCheck(route) : null;
        }
        catch (JsonException) { return null; }

        static string? String(JsonElement field) => field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        static bool Unique(JsonElement container, string name, out JsonElement field)
        {
            field = default;
            if (container.ValueKind != JsonValueKind.Object) return false;
            foreach (JsonProperty property in container.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!property.NameEquals(name) || field.ValueKind != JsonValueKind.Undefined) return false;
                field = property.Value;
            }
            return field.ValueKind != JsonValueKind.Undefined;
        }
    }

    internal static async Task<bool> RecoverClipAsync(WorkflowQueueIdentity peer, StoryClipRecoveryRequest selection,
        Func<ChatAttachment, string, bool> commit, Func<bool> ownsVisit, CancellationToken ct,
        bool waitForNewReceipt = false, StoryClipRecoveryBody.Receipt? restoreExact = null)
    {
        if (restoreExact is not null && (waitForNewReceipt || !OperatingSystem.IsWindows())) return false;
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
        if (restoreExact is not null)
            return StoryClipRecoveryBody.MatchesOriginal(receipt, restoreExact)
                && await RestoreExactCopyAsync(response, selection.JobId, receipt, commit, OwnsPeer, ct).ConfigureAwait(false);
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

    // Existing retained-output transport. The separately admitted restored
    // copy is created and optionally removed only through its held handle.
    private static async Task<bool> RestoreExactCopyAsync(HttpResponseMessage response, string jobId,
        StoryClipRecoveryBody.Receipt receipt, Func<ChatAttachment, string, bool> commit,
        Func<bool> ownsPeer, CancellationToken ct)
    {
        string folder = AppPaths.GeneratedVideosDir;
        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
        StorageQuotaService.EnsureCapacity(receipt.Length);
        string id = Guid.NewGuid().ToString("N");
        string stagedPath = Path.Combine(folder, id + ".story-restored.partial");
        string final = Path.Combine(folder, id + ".mp4");
        if (!ownsPeer()) return false;
        using var stage = DocumentFileIntake.OpenWindowsStage(stagedPath, needRead: true);
        bool committed = false;
        try
        {
            DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, stagedPath);
            if (!await StoryClipRecoveryBody.CopyAsync(response, stage, receipt, ownsPeer, ct).ConfigureAwait(false)) return false;
            stage.Flush(flushToDisk: true);
            stage.Position = 0;
            byte[] digest = await System.Security.Cryptography.SHA256.HashDataAsync(stage, ct).ConfigureAwait(false);
            if (stage.Length != receipt.Length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                digest, Convert.FromHexString(receipt.Digest)) || !ownsPeer()) return false;

            StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
            if (!ownsPeer() || !DocumentFileIntake.RenameWindowsStage(stage.SafeFileHandle, final)) return false;
            DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, final);
            if (!ownsPeer()) return false;
            committed = commit(new ChatAttachment { Id = id, LocalPath = final, FileName = "story-clip.mp4",
                MediaType = "video/mp4", SizeBytes = receipt.Length, MediaJobId = jobId }, receipt.Digest);
            return committed;
        }
        finally
        {
            if (!committed) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
        }
    }

    internal static Task AssembleAsync(WorkflowQueueIdentity peer, StoryClipCheckRequest selection,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit, CancellationToken ct) =>
        AssembleCoreAsync(peer, "assemble", selection, requireNarration: false, ownsVisit, ownsSelection, commit, ct);

    internal static Task AssemblePortraitAsync(WorkflowQueueIdentity peer, StoryClipCheckRequest selection,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit, CancellationToken ct) =>
        AssembleCoreAsync(peer, "assemble-portrait", selection, requireNarration: false, ownsVisit, ownsSelection, commit, ct,
            requirePortraitCanvas: true);

    internal static Task AssembleFadeJoinsAsync(WorkflowQueueIdentity peer, StoryClipCheckRequest selection,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit,
        Func<CancellationToken, Task> recheckDerivedSources, CancellationToken ct) =>
        AssembleCoreAsync(peer, "assemble-fade-joins", selection, requireNarration: false, ownsVisit, ownsSelection, commit, ct,
            recheckDerivedSources: recheckDerivedSources, requireFadeJoins: true);

    internal static Task AssembleNarratedAsync(WorkflowQueueIdentity peer, StoryNarratedExportRequest request,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit, CancellationToken ct,
        Func<CancellationToken, Task>? recheckDerivedSources = null) =>
        AssembleCoreAsync(peer, "assemble-narrated", request, requireNarration: true, ownsVisit, ownsSelection, commit, ct, recheckDerivedSources: recheckDerivedSources);

    internal static Task AssembleNarratedPortraitAsync(WorkflowQueueIdentity peer, StoryNarratedExportRequest request,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit, CancellationToken ct) =>
        AssembleCoreAsync(peer, "assemble-narrated-portrait", request, requireNarration: true, ownsVisit, ownsSelection, commit, ct,
            requirePortraitCanvas: true);

    private static async Task AssembleCoreAsync<T>(WorkflowQueueIdentity peer, string route, T payload, bool requireNarration,
        Func<bool> ownsVisit, Func<bool> ownsSelection, Func<ChatAttachment, string, Func<bool>, bool> commit, CancellationToken ct, bool requirePortraitCanvas = false,
        Func<CancellationToken, Task>? recheckDerivedSources = null, bool requireFadeJoins = false)
    {
        bool holdsLastFrame = payload is StoryNarratedExportRequest { HoldLastFrameForNarration: true };
        if ((holdsLastFrame || requireFadeJoins) != (recheckDerivedSources is not null)
            || (requireFadeJoins && (requireNarration || requirePortraitCanvas)))
            throw new StoryMediaException("invalid_story_narration");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(6));
        CancellationToken token = limit.Token;
        bool OwnsPeer() => !token.IsCancellationRequested && ownsVisit()
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
        bool IsCurrent() => OwnsPeer() && ownsSelection();
        if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
        string folder = AppPaths.GeneratedVideosDir;
        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
        using var client = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == peer.Endpoint.Port && OwnsPeer()
                ? new[] { new PaRuX.Server.ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath) }
                : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(peer.Endpoint, "/api/v1/media/story-clips/" + route))
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
        if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
        if ((int)response.StatusCode is >= 400 and <= 599)
        {
            string? code = await ReadSmallStringAsync(response.Content, "code", token);
            throw new StoryMediaException(code ?? "story_assembly_failed");
        }

        if (holdsLastFrame
            && (!response.Headers.TryGetValues(StoryNarratedExportRequest.NarrationHoldHeader, out var modes)
                || !modes.SequenceEqual(new[] { StoryNarratedExportRequest.NarrationHoldMode }, StringComparer.Ordinal)))
            throw new StoryMediaException("invalid_story_output");
        if (requireFadeJoins
            && (!response.Headers.TryGetValues(StoryFadeJoinContract.HeaderName, out var fadeModes)
                || !fadeModes.SequenceEqual(new[] { StoryFadeJoinContract.Mode }, StringComparer.Ordinal)))
            throw new StoryMediaException("invalid_story_output");
        if (StoryExportBody.ReadReceipt(response) is not { } receipt) throw new StoryMediaException("invalid_story_output");
        StorageQuotaService.EnsureCapacity(receipt.Length);
        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
        string id = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(folder, id + ".story.partial");
        string final = Path.Combine(folder, id + ".mp4");
        if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
        using var output = DocumentFileIntake.OpenWindowsStage(staging, needRead: true);
        bool committed = false;
        try
        {
            // Validate, publish, and roll back using only the file this attempt exclusively opened.
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, staging);
            await using (Stream input = await response.Content.ReadAsStreamAsync(token))
            {
                if (!await StoryExportBody.TryCopyAsync(input, output, receipt.Length,
                    Convert.FromHexString(receipt.Digest), token, requireNarration, requirePortraitCanvas))
                    throw new StoryMediaException(IsCurrent() ? "invalid_story_output" : "story_export_selection_changed");
            }
            if (recheckDerivedSources is not null)
            {
                if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
                await recheckDerivedSources(token);
            }
            await Task.Run(() => output.Flush(flushToDisk: true), token);
            if (!IsCurrent()) throw new StoryMediaException("story_export_selection_changed");
            StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
            if (!DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, final))
                throw new StoryMediaException("story_assembly_failed");
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, final);
            var movie = new ChatAttachment { Id = id, LocalPath = final, FileName = "story.mp4",
                MediaType = "video/mp4", SizeBytes = receipt.Length };
            if (!IsCurrent() || !commit(movie, receipt.Digest, OwnsPeer)) throw new StoryMediaException("story_export_history_unavailable");
            committed = true;
        }
        finally
        {
            if (!committed) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle);
        }
    }

    internal static async Task ShareCommittedMovieAsync(ChatAttachment movie, string digest,
        Func<bool> ownsPublication, Func<Task> share)
    {
        if (!ownsPublication()) return;
        try
        {
            // The stage has closed. Protect the exact verified file again while ordinary opt-in
            // history sync and artifact capture inspect it. A changed or unavailable file is not sent.
            await StoryExportBody.ShareCommittedAsync(() => StoryNarrationWav.OpenOrdinaryWindowsStageRead(movie.LocalPath),
                movie.SizeBytes, digest, ownsPublication, share).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or InvalidDataException or HttpRequestException) { }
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
