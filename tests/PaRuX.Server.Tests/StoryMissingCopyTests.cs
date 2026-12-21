using System.Net;
using System.Net.Http;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryMissingCopyTests
{
    internal const int Limit = 1024;
    internal static string Id() => Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("Restore the missing copy for storyboard scene 4.", 4)]
    [InlineData("Ripristina la copia mancante della scena 6 dello storyboard", 6)]
    [InlineData("/character story restore-missing-clip 2", 2)]
    [InlineData("Restore the missing copy for storyboard scene 04", 0)]
    [InlineData("Restore the missing copy for storyboard scene 13", 0)]
    [InlineData("Restore the missing copy for storyboard scene 2 and regenerate", 0)]
    public void The_action_uses_an_exact_local_ordinal(string text, int ordinal)
    {
        var route = Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(Story, route.Action);
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(ordinal == 0 ? "invalid" : RestoreMissingStoryboardClip, command.Operation);
        Assert.Equal(ordinal, command.Number);
    }

    [Theory]
    [InlineData("ordinary", true)]
    [InlineData("undersized", false)]
    [InlineData("later-attempt", false)]
    [InlineData("foreign", false)]
    [InlineData("running", false)]
    [InlineData("duplicate-job", false)]
    [InlineData("duplicate-request", false)]
    [InlineData("fork", false)]
    [InlineData("protected", false)]
    [InlineData("different-attributed-output", false)]
    public void Completed_receipt_cannot_be_substituted(string scenario, bool accept)
    {
        using var sample = new ChatStoryExportSelectionTests();
        var (owner, board, clip) = Fixture(sample);
        var reply = owner.Messages.Single(row => row.MediaJobId == clip.MediaJobId);
        switch (scenario)
        {
            case "later-attempt":
                owner.Messages.Add(new ChatMessage {Role="user",Content="Unconfirmed",CharacterReferenceAction=Video,
                    CharacterStorySceneId=board.Scenes[3].RevisionId, CharacterStoryScopeId=board.ScopeId,
                    CharacterReferenceOwnerId=owner.Id,MessageId=Id()});
                break;
            case "undersized": clip.SizeBytes=12; break;
            case "foreign": reply.CharacterReferenceOwnerId = Id(); break;
            case "running": reply.MediaJobState = ChatMediaJobReconciler.Running; break;
            case "duplicate-job": owner.Messages.Add(new ChatMessage {MediaJobId=reply.MediaJobId}); break;
            case "duplicate-request":
                owner.Messages.Add(new ChatMessage {MessageId=owner.Messages[owner.Messages.IndexOf(reply)-1].MessageId!.ToUpperInvariant()});
                break;
            case "fork": owner.ParentConversationId=Id(); break;
            case "protected": reply.SwitchedToUncensored=true; break;
            case "different-attributed-output": clip.MediaJobId=Id(); break;
        }
        var actual = CaptureCompletedStoryboardCopy(owner,board,4,Limit);
        Assert.Equal(accept,actual is not null);
        if (actual is not null)
        {
            Assert.Equal(reply.MediaJobId,actual.JobId);
            Assert.Equal(reply.CharacterReferenceDigest,actual.Digest);
            Assert.Equal(clip.Id,actual.AssetId);
            Assert.Equal(board.Scenes[3].RevisionId,actual.Request.RevisionId);
            using var invalid = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[24]) };
            invalid.Content.Headers.ContentType = new("video/mp4");
            invalid.Content.Headers.ContentLength = 24;
            invalid.Headers.Add("X-PaRuX-Story-Job", actual.JobId);
            invalid.Headers.Add("X-PaRuX-Story-SHA256", new string('B',64));
            var observed = StoryClipRecoveryBody.ReadReceipt(invalid,actual.JobId,()=>true)!;
            Assert.NotNull(observed);
            Assert.False(StoryClipRecoveryBody.MatchesOriginal(observed,new(actual.Size,actual.Digest)));
            Assert.True(StoryClipRecoveryBody.MatchesOriginal(new(actual.Size,actual.Digest.ToLowerInvariant()),new(actual.Size,actual.Digest)));
            Assert.False(StoryClipRecoveryBody.MatchesOriginal(new(actual.Size+1,actual.Digest),new(actual.Size,actual.Digest)));
        }
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-length", false)]
    [InlineData("different-length", false)]
    [InlineData("partial", false)]
    [InlineData("wrong-digest", false)]
    [InlineData("wrong-job", false)]
    public void The_retained_response_needs_independent_exact_framing_and_original_bytes(string scenario, bool expected)
    {
        string job = Id();
        string hash = new string('A', 64);
        using var response = new HttpResponseMessage(scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[64])
        };
        response.Content.Headers.ContentType = new("video/mp4");
        if (scenario != "missing-length") response.Content.Headers.ContentLength = scenario == "different-length" ? 65 : 64;
        response.Headers.Add("X-PaRuX-Story-Job", scenario == "wrong-job" ? Id() : job);
        response.Headers.Add("X-PaRuX-Story-SHA256", scenario == "wrong-digest" ? new string('B', 64) : hash);
        var actual = StoryClipRecoveryBody.ReadReceipt(response, job, () => true);
        Assert.Equal(expected, actual is not null && StoryClipRecoveryBody.MatchesOriginal(actual, new(64, hash)));
    }

    [Theory]
    [InlineData("absent", true)]
    [InlineData("current", false)]
    [InlineData("same-name-directory", false)]
    [InlineData("entry-with-unavailable-metadata", false)]
    [InlineData("parent-missing", false)]
    [InlineData("parent-changed", false)]
    [InlineData("inaccessible", false)]
    [InlineData("appeared-at-recheck", false)]
    [InlineData("wrong-leaf", false)]
    public void Only_positive_absence_of_the_exact_managed_leaf_admits(string scenario, bool accept)
    {
        var folder = Directory.CreateTempSubdirectory("px-story-missing-");
        try
        {
            string id = Id();
            string path = Path.Combine(folder.FullName, (scenario=="wrong-leaf" ? Id() : id) + ".mp4");
            if (scenario=="current") File.WriteAllBytes(path,[4,5]);
            if (scenario=="same-name-directory") Directory.CreateDirectory(path);
            int observations = 0;
            void Parent(string name)
            {
                if (scenario=="parent-missing" || (scenario=="parent-changed" && ++observations>1))
                    throw new DirectoryNotFoundException();
                Assert.Equal(folder.FullName,name);
            }
            int leafReads = 0;
            FileAttributes Leaf(string name)
            {
                if (scenario=="inaccessible") throw new UnauthorizedAccessException();
                if (scenario=="appeared-at-recheck" && ++leafReads>1) return FileAttributes.Normal;
                if (scenario=="entry-with-unavailable-metadata") throw new FileNotFoundException();
                return File.GetAttributes(name);
            }
            IEnumerable<string> Entries(string dir,string name) => scenario=="entry-with-unavailable-metadata"
                ? [path] : Directory.EnumerateFileSystemEntries(dir,name);
            Assert.Equal(accept,StoryMissingCopyPath.PositivelyAbsent(path,id,folder.FullName,Parent,Leaf,Entries));
        }
        finally {folder.Delete(recursive:true);}
    }

    [Fact]
    public void Windows_publication_uses_exact_receipt_before_one_no_replace_handle_and_no_name_cleanup()
    {
        string client = Source("StoryMediaClient.cs");
        int header = client.IndexOf("StoryClipRecoveryBody.MatchesOriginal(receipt, restoreExact)", StringComparison.Ordinal);
        int destination = client.IndexOf("private static async Task<bool> RestoreExactCopyAsync", StringComparison.Ordinal);
        int next = client.IndexOf("internal static Task AssembleAsync", destination, StringComparison.Ordinal);
        Assert.True(header >= 0 && destination > header && next > destination);
        string body = client[destination..next];
        int stage = body.IndexOf("OpenWindowsStage(stagedPath, needRead: true)", StringComparison.Ordinal);
        int copy = body.IndexOf("StoryClipRecoveryBody.CopyAsync(", StringComparison.Ordinal);
        int rename = body.IndexOf("RenameWindowsStage(stage.SafeFileHandle, final)", StringComparison.Ordinal);
        int save = body.IndexOf("committed = commit(", StringComparison.Ordinal);
        Assert.True(stage >= 0 && copy > stage && rename > copy && save > rename);
        Assert.Contains("DiscardWindowsStage(stage.SafeFileHandle)",body);
        Assert.DoesNotContain("File.Delete",body);
        Assert.DoesNotContain("File.Move",body);
    }

    internal static (Conversation Owner, Storyboard Board, ChatAttachment Clip) Fixture(ChatStoryExportSelectionTests sample)
    {
        var (owner, board, clips) = sample.OrderedFixture();
        var (reply, clip) = clips[1];
        // Exact missing managed leaf metadata; no new file is read by selection.
        clip.LocalPath=Path.Combine(sample.Root,clip.Id+".mp4");
        clip.SizeBytes=64; // Metadata fixture; only the real retained-body fixture opens an MP4.
        return (owner,board,clip);
    }

    private static string Source(string name)
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root=root.Parent)
        {
            string path=Path.Combine(root.FullName,"src","PaRuX.App","Services",name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }
}
