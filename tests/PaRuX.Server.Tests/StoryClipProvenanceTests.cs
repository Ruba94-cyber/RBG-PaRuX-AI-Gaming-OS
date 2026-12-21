using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryClipProvenanceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-story-clips-");

    [Theory]
    [InlineData(null, true)]
    [InlineData("device:test", true)]
    [InlineData("web:test", true)]
    [InlineData("apikey:test", true)]
    [InlineData("desktop", false)]
    public async Task Private_receipt_route_denies_unverified_and_peer_owners_before_reading_body(string? owner, bool loopback)
    {
        DefaultHttpContext context = new();
        context.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
        context.Items["PaRuXOwner"] = owner;
        IResult result = await StoryClipValidationEndpoints.Validate(context, null!);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        IResult recovery = await StoryClipValidationEndpoints.Recover(context, null!);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(recovery).StatusCode);
        IResult assembly = await StoryClipValidationEndpoints.Assemble(context, null!);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(assembly).StatusCode);
        IResult narrated = await StoryClipValidationEndpoints.AssembleNarrated(context, null!);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(narrated).StatusCode);
        IResult setup = await StoryClipValidationEndpoints.ProvisionRuntime(context);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(setup).StatusCode);
        IResult create = ConversationMediaEndpoints.AcceptJob(context, new MediaJobRequest
        {
            StoryClip = new StoryClipBinding(NewId(), NewId())
        }, null!, () => throw new InvalidOperationException("The private job must not be admitted."));
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(create).StatusCode);
    }

    [Fact]
    public async Task Validation_refuses_oversized_chunked_body_without_a_job_lookup()
    {
        DefaultHttpContext context = new();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "desktop";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(new byte[8193]);
        IResult result = await StoryClipValidationEndpoints.Validate(context, null!);
        Assert.Equal(413, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task Narrated_export_refuses_oversized_and_duplicate_json_before_media_lookup()
    {
        DefaultHttpContext Context(Stream body)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = "desktop";
            context.Request.ContentType = "application/json";
            context.Request.Body = body;
            return context;
        }

        using var tooLarge = new MemoryStream(new byte[StoryNarratedExportRequest.MaximumJsonBytes + 1]);
        IResult oversize = await StoryClipValidationEndpoints.AssembleNarrated(Context(tooLarge), null!);
        Assert.Equal(413, Assert.IsAssignableFrom<IStatusCodeHttpResult>(oversize).StatusCode);
        using var duplicate = new MemoryStream(
            "{\"selection\":null,\"selection\":null,\"narration\":[]}"u8.ToArray());
        IResult malformed = await StoryClipValidationEndpoints.AssembleNarrated(Context(duplicate), null!);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(malformed).StatusCode);
    }

    [Fact]
    public async Task Core_admission_and_completion_write_exact_receipts_that_survive_restart_without_wire_leakage()
    {
        byte[] startingImage = new byte[24];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(startingImage, 0);
        "IHDR"u8.CopyTo(startingImage.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(startingImage.AsSpan(16), 1280);
        BinaryPrimitives.WriteInt32BigEndian(startingImage.AsSpan(20), 720);
        byte[] clipBytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, 1];
        string outputPath = Path.Combine(_root.FullName, "clip.mp4");
        File.WriteAllBytes(outputPath, clipBytes);
        var binding = new StoryClipBinding(NewId(), NewId());
        var request = new MediaJobRequest
        {
            Type = "video", Prompt = "One scene", Width = 1280, Height = 720,
            StoryClip = binding, SourceImageBase64 = Convert.ToBase64String(startingImage)
        };

        var store = new MediaJobStore(Path.Combine(_root.FullName, "state"));
        var jobs = new MediaJobService(null!, store, generateOverride: (_, _, _) =>
        {
            var asset = new MediaAsset { MediaType = "video/mp4", Base64Data = Convert.ToBase64String(clipBytes) };
            StoryClipProvenance.RecordOutput(asset, outputPath, clipBytes, _root.FullName);
            return Task.FromResult(asset);
        });
        Assert.Throws<InvalidDataException>(() => jobs.Create(request, "device:test"));
        Assert.Throws<InvalidDataException>(() => StoryClipProvenance.Admit(new MediaJobRequest
            { Type = "video", StoryClip = binding }, "desktop", "video"));

        string id = jobs.Create(request, "desktop").Id;
        MediaJobRecord? record = null;
        for (int i = 0; i < 100; i++)
        {
            record = store.Load().SingleOrDefault(item => item.Id == id && item.Status == "completed");
            if (record != null) break;
            await Task.Delay(20);
        }
        Assert.NotNull(record);
        string startHash = Convert.ToHexString(SHA256.HashData(startingImage));
        string outputHash = Convert.ToHexString(SHA256.HashData(clipBytes));
        Assert.Equal(binding, record.StoryClip?.Binding);
        Assert.Equal(startHash, record.StoryClip?.StartImageSha256);
        Assert.Equal(outputHash, record.StoryClip?.Output?.Sha256);

        var restarted = new MediaJobService(null!, store);
        await restarted.RecoverAsync(new ComfyWorkflowRunner(null!, null!, null!), default);
        var clip = new StoryClipCheckItem(id, binding.RevisionId, startHash, outputHash);
        var check = new StoryClipCheckRequest(binding.ScopeId, [clip]);
        var receipt = await restarted.VerifyStoryClipsAsync(check, default, _root.FullName);
        Assert.NotNull(receipt);
        Assert.Equal("verified-not-assembled", receipt.Status);
        Assert.Equal(outputHash, Assert.Single(receipt.Clips).Sha256);
        string shared = JsonSerializer.Serialize(restarted.Get(id));
        Assert.DoesNotContain(binding.ScopeId, shared);
        Assert.DoesNotContain(binding.RevisionId, shared);
        Assert.DoesNotContain(outputPath, shared);
        Assert.DoesNotContain(outputPath, JsonSerializer.Serialize(receipt));

        Assert.False(StoryClipProvenance.ValidRequest(check with { Clips = [clip, clip] }));
        Assert.Null(await restarted.VerifyStoryClipsAsync(check with { ScopeId = NewId() }, default, _root.FullName));
        Assert.Null(await restarted.VerifyStoryClipsAsync(check with { Clips = [clip with { RevisionId = NewId() }] }, default, _root.FullName));
        Assert.Null(await restarted.VerifyStoryClipsAsync(check with { Clips = [clip with { StartImageSha256 = new string('F', 64) }] }, default, _root.FullName));
        clipBytes[^1]++;
        File.WriteAllBytes(outputPath, clipBytes);
        Assert.Null(await restarted.VerifyStoryClipsAsync(check, default, _root.FullName));
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("legacy", false)]
    [InlineData("changed-loader", false)]
    [InlineData("path", false)]
    [InlineData("wrong-build", false)]
    [InlineData("unexpected-secondary", false)]
    [InlineData("multi-without-witness", false)]
    [InlineData("unadmitted-clip", false)]
    [InlineData("unsupported-start-image-family", false)]
    public async Task Single_scene_opt_in_binds_submitted_route_to_the_exact_completed_story_bytes(
        string scenario, bool attributed)
    {
        const string model = "wan-ti2v-5b.safetensors";
        const string label = "v0.9.9", variant = "nvidia";
        var family = VideoFamilyContracts.Wan;
        var binding = new StoryClipBinding(NewId(), NewId());
        byte[] clipBytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, 1];
        string path = Path.Combine(_root.FullName, "clip.mp4");
        File.WriteAllBytes(path, clipBytes);
        string startHash = new string('A', 64), outputHash = Convert.ToHexString(SHA256.HashData(clipBytes));
        string client = "parux-" + NewId(), prompt = Guid.NewGuid().ToString("D");
        var record = new MediaJobRecord
        {
            Id = NewId(), Owner = "desktop", Type = "video", Status = "completed", HasSourceImage = true,
            StoryClip = new StoryCoreClip(binding, startHash, new(path, "video/mp4", clipBytes.Length, outputHash)),
            VideoFamilyId = family.FamilyId,
            VideoClips = [new() { FrameCount = 17, ClientId = client, PromptId = prompt }],
            ClientIds = [client], PromptIds = [prompt],
            VideoStartImageRoute = new("standard", ModelCapabilityIds.VideoGenerate, null, null, false,
                family.FamilyId, model, "fixture.json", "fixture.json", "1", "UNETLoader", "unet_name", false,
                null, new(label, variant), 640, 352, 16, 17, "17"),
            Provenance = MediaJobProvenanceFactory.WithSubmittedVideoModels(
                MediaJobProvenanceFactory.Create("ComfyUI", $"ComfyUI|{label}|{variant}", null), model, null)
        };
        switch (scenario)
        {
            case "legacy": record.VideoStartImageRoute = null; break;
            case "changed-loader": record.Provenance.ModelFileName = "another.safetensors"; break;
            case "path":
                record.Provenance.ModelFileName = "folder/" + model;
                record.VideoStartImageRoute = record.VideoStartImageRoute! with { Checkpoint = record.Provenance.ModelFileName };
                break;
            case "wrong-build":
                record.VideoStartImageRoute = record.VideoStartImageRoute! with { RuntimeBuild = new("v0.8.8", variant) };
                break;
            case "unexpected-secondary": record.Provenance.SecondaryModelFileName = "foreign.safetensors"; break;
            case "multi-without-witness":
                string nextClient = "parux-" + NewId(), nextPrompt = Guid.NewGuid().ToString("D");
                record.VideoClips.Add(new() { FrameCount = 17, ClientId = nextClient, PromptId = nextPrompt });
                record.ClientIds.Add(nextClient);
                record.PromptIds.Add(nextPrompt);
                break;
            case "unadmitted-clip": record.PromptIds.Clear(); break;
            case "unsupported-start-image-family":
                record.VideoFamilyId = VideoFamilyContracts.Wan14B.FamilyId;
                record.VideoStartImageRoute = record.VideoStartImageRoute! with { Family = record.VideoFamilyId };
                break;
        }
        var store = new MediaJobStore(Path.Combine(_root.FullName, "state"));
        store.Save(() => [record]);
        var service = new MediaJobService(null!, store);
        var check = new StoryClipCheckRequest(binding.ScopeId, [new(record.Id, binding.RevisionId, startHash, outputHash)]);
        var unchanged = await service.VerifyStoryClipsAsync(check, default, _root.FullName);
        Assert.NotNull(unchanged);
        Assert.Null(Assert.Single(unchanged.Clips).SubmittedVideoRoute);
        var optedIn = check with { IncludeSubmittedVideoRoute = true };
        var answer = await service.VerifyStoryClipsAsync(optedIn, default, _root.FullName);
        Assert.NotNull(answer);
        var receipt = Assert.Single(answer.Clips);
        Assert.Equal(clipBytes.Length, receipt.SizeBytes);
        Assert.Equal(outputHash, receipt.Sha256);
        Assert.Equal(attributed ? new StorySubmittedVideoRoute(model, null, label, variant) : null, receipt.SubmittedVideoRoute);
        Assert.DoesNotContain(path, JsonSerializer.Serialize(answer));

        Assert.Null(await service.VerifyStoryClipsAsync(optedIn with
        {
            Clips = [check.Clips[0] with { StartImageSha256 = new string('B', 64) }]
        }, default, _root.FullName));
        clipBytes[^1]++;
        File.WriteAllBytes(path, clipBytes);
        Assert.Null(await service.VerifyStoryClipsAsync(optedIn, default, _root.FullName));
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    public void Dispose() => _root.Delete(recursive: true);
}
