using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryExportSelectionTests : IDisposable
{
    private const int ImageLimit = 1024;
    private static readonly string StartDigest = new('A', 64);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("story-export-selection-fixture-");

    [Fact]
    public async Task Valid_manifest_remains_current_and_report_does_not_expose_local_selection()
    {
        var fixture = await Story();
        Assert.True(Current(fixture));
        string report = JsonSerializer.Serialize(fixture.Manifest);
        Assert.DoesNotContain(_root.FullName, report);
        Assert.DoesNotContain("LocalSelection", report);
        Assert.DoesNotContain(fixture.Clips[0].Clip.Id, report);
    }

    [Fact]
    public async Task Moved_scene_retires_selection_even_when_both_original_clips_still_exist()
    {
        var fixture = await Story();
        Add(fixture.Chat, ChatCharacterReferencePolicy.StoryMove, "1").CharacterStorySceneId = fixture.Board.Scenes[1].Id;
        Assert.False(Current(fixture));
        Assert.All(fixture.Clips, clip => Assert.True(File.Exists(clip.Clip.LocalPath)));
    }

    [Fact]
    public async Task Changed_output_digest_job_state_or_attachment_reference_retires_selection()
    {
        var fixture = await Story();
        var (reply, clip) = fixture.Clips[0];
        string digest = reply.CharacterReferenceDigest!;
        reply.CharacterReferenceDigest = new string('B', 64);
        Assert.False(Current(fixture));
        reply.CharacterReferenceDigest = digest;
        Assert.True(Current(fixture));
        reply.MediaJobState = ChatMediaJobReconciler.Cancelled;
        Assert.False(Current(fixture));
        reply.MediaJobState = ChatMediaJobReconciler.Completed;
        Assert.True(Current(fixture));
        string old = clip.LocalPath;
        clip.LocalPath = fixture.Clips[1].Clip.LocalPath;
        Assert.False(Current(fixture));
        clip.LocalPath = old;
        Assert.True(File.Exists(old));
        clip.Id = Guid.NewGuid().ToString("N");
        Assert.False(Current(fixture));
    }

    [Fact]
    public async Task Current_selection_is_provenance_only_and_does_not_claim_a_fresh_hash()
    {
        var fixture = await Story();
        byte[] changed = await File.ReadAllBytesAsync(fixture.Clips[0].Clip.LocalPath);
        changed[^1]++;
        await File.WriteAllBytesAsync(fixture.Clips[0].Clip.LocalPath, changed);
        Assert.True(Current(fixture));
        var error = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default));
        Assert.Equal("changed", error.Code);
    }

    [Fact]
    public void Desktop_rechecks_both_export_variants_and_retires_results_without_deleting_paths()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("private async Task CheckCharacterStoryAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int start = view.IndexOf("var reviewedBoard = ", begin, StringComparison.Ordinal);
        int manifest = view.IndexOf("BuildClipManifestAsync", begin, StringComparison.Ordinal);
        int guard = view.IndexOf("MatchesStoryExportSelection(owner, reviewedBoard, manifest, CharacterImageLimit)", begin, StringComparison.Ordinal);
        int narrated = view.IndexOf("movie = await StoryMediaClient.AssembleNarratedAsync(", begin, StringComparison.Ordinal);
        int silent = view.IndexOf("movie = await StoryMediaClient.AssembleAsync(", begin, StringComparison.Ordinal);
        int attach = view.IndexOf("AddCharacterMessage", silent, StringComparison.Ordinal);
        Assert.True(start > begin && manifest > start && guard > manifest && narrated > guard && silent > narrated && attach > silent);
        Assert.True(view.LastIndexOf("CheckExportSelection();", narrated, StringComparison.Ordinal) > guard);
        Assert.True(view.LastIndexOf("CheckExportSelection();", silent, StringComparison.Ordinal) > narrated);
        Assert.Contains("CheckExportSelection();", view[silent..attach]);
        Assert.DoesNotContain("File.Delete(movie.LocalPath)", view[begin..attach]);
    }

    private sealed record Fixture(Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board,
        ChatCharacterReferencePolicy.StoryClipManifest Manifest, (ChatMessage Reply, ChatAttachment Clip)[] Clips);

    private bool Current(Fixture fixture) =>
        ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, fixture.Manifest, ImageLimit);

    private async Task<Fixture> Story()
    {
        var chat = new Conversation();
        var pin = Image();
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", pin, StartDigest);
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Local fixture");
        var first = Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Still | Motion").MessageId!;
        var second = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dawn | Walk").MessageId!;
        var clips = new[] { MakeClip(chat, first, pin, 1), MakeClip(chat, second, pin, 2) };
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, ImageLimit, _root.FullName, default);
        return new(chat, board, manifest, clips);
    }

    private ChatAttachment Image()
    {
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, bytes);
        return new() { LocalPath = path, FileName = "fixture.png", MediaType = "image/png", SizeBytes = bytes.Length };
    }

    private (ChatMessage, ChatAttachment) MakeClip(Conversation chat, string revision, ChatAttachment pin, byte suffix)
    {
        var still = Image();
        Add(chat, ChatCharacterReferencePolicy.Edit, "Still", pin, StartDigest, scene: revision);
        var rendered = Add(chat, ChatCharacterReferencePolicy.Render, "Rendered", digest: StartDigest,
            role: "assistant", scene: revision);
        ChatMediaJobReconciler.BeginStep(rendered, "edit", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(rendered, Guid.NewGuid().ToString("N"));
        ChatMediaJobReconciler.ApplyCompleted(rendered, still, rendered.MediaJobId!, "scene");

        Add(chat, ChatCharacterReferencePolicy.Video, "Motion", still, StartDigest, scene: revision);
        byte[] bytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, suffix];
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(path, bytes);
        var clip = new ChatAttachment { LocalPath = path, FileName = "fixture.mp4", MediaType = "video/mp4", SizeBytes = bytes.Length };
        var reply = Add(chat, ChatCharacterReferencePolicy.VideoRender, "Clip",
            digest: Convert.ToHexString(SHA256.HashData(bytes)), role: "assistant", scene: revision);
        ChatMediaJobReconciler.BeginStep(reply, "video", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(reply, Guid.NewGuid().ToString("N"));
        ChatMediaJobReconciler.ApplyCompleted(reply, clip, reply.MediaJobId!, "scene");
        return (reply, clip);
    }

    private static ChatMessage Add(Conversation chat, string action, string content, ChatAttachment? attachment = null,
        string? digest = null, string role = "user", string? scene = null)
    {
        var item = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = role, Content = content,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = digest,
            CharacterStorySceneId = scene, Attachments = attachment is null ? [] : [attachment] };
        chat.Messages.Add(item);
        return item;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
