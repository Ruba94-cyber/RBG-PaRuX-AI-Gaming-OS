using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardMotionStillReuseTests
{
    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMomBkKAALbAV/erNcfAAAAAElFTkSuQmCC");
    internal const int Limit = 1024;

    internal static Conversation CreateStory(string directory)
    {
        var owner = new Conversation();
        var pin = Image();
        var still = Image();
        string digest = Convert.ToHexString(SHA256.HashData(Png));
        Add(Pin, "Reference", attachment: pin, proof: digest);
        string scope = Add(StoryStart, "Lighthouse").MessageId!;
        Add(StoryScene, "Porch | Dawn | Pan", scope);
        Add(StoryScene, "Roof | Dusk | Hold", scope);
        Scene prior = ReadStoryboard(owner)!.Scenes[0];
        Add(Edit, prior.Still, scope, prior.RevisionId, pin, digest);
        ChatMessage render = Add(Render, "Recorded still", scope, prior.RevisionId, proof: digest, assistant: true);
        string job = Guid.NewGuid().ToString("N");
        ChatMediaJobReconciler.BeginStep(render, "edit", false);
        ChatMediaJobReconciler.SetJobId(render, job);
        ChatMediaJobReconciler.ApplyCompleted(render, still, job, "Recorded still");
        return owner;

        ChatAttachment Image()
        {
            string id = Guid.NewGuid().ToString("N");
            string path = Path.Combine(directory, id + ".png");
            File.WriteAllBytes(path, Png);
            return new() { Id = id, LocalPath = path, FileName = Path.GetFileName(path), MediaType = "image/png", SizeBytes = Png.Length };
        }

        ChatMessage Add(string action, string text, string? scopeId = null, string? revisionId = null,
            ChatAttachment? attachment = null, string? proof = null, bool assistant = false)
        {
            var row = new ChatMessage
            {
                Role = assistant ? "assistant" : "user", MessageId = Guid.NewGuid().ToString("N"), Content = text,
                CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = action,
                CharacterStoryScopeId = scopeId, CharacterStorySceneId = revisionId, CharacterReferenceDigest = proof,
                Attachments = attachment is null ? [] : [attachment]
            };
            owner.Messages.Add(row);
            return row;
        }
    }

    [Theory]
    [InlineData("two-motion-edits", true)]
    [InlineData("changed-source", false)]
    [InlineData("newer-target", false)]
    [InlineData("altered-ancestor", false)]
    [InlineData("late-adoption-marker", false)]
    [InlineData("reactivation", false)]
    [InlineData("visual-edit", false)]
    public void The_original_direct_adoption_can_be_retained_only_through_the_same_motion_lineage(string mode, bool allowed)
    {
        var folder = Directory.CreateTempSubdirectory("parux-adopt-motion-");
        try
        {
            var owner = CreateAdoptedStory(folder.FullName);
            var original = ReadStoryboard(owner)!.Scenes[1];
            var (initial, digest) = ChooseActiveStoryboardStill(owner, Limit, original.RevisionId, ReadStoryboard(owner)!.ScopeId);
            Assert.NotNull(initial);
            var first = StageAdoptedMotion(owner, folder.FullName, "Dolly");
            Assert.NotNull(ChooseActiveStoryboardStill(owner, Limit, first.Reviewed.RevisionId, first.Board.ScopeId).Still);
            var second = StageAdoptedMotion(owner, folder.FullName, "Orbit");
            switch (mode)
            {
                case "changed-source":
                    owner.Messages.Add(new ChatMessage { Role = "user", CharacterReferenceAction = Edit,
                        CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = second.Board.ScopeId,
                        CharacterStorySceneId = second.Board.Scenes[0].RevisionId, Content = "Later source request" }); break;
                case "newer-target":
                    owner.Messages.Add(new ChatMessage { Role = "user", CharacterReferenceAction = Edit,
                        CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = second.Board.ScopeId,
                        CharacterStorySceneId = first.Reviewed.RevisionId, Content = "Later unconfirmed target request" }); break;
                case "altered-ancestor":
                    first.Edit.CharacterStoryStillReuseReceipt = first.Proof.Anchor with { Sha256 = new string('1', 64) }; break;
                case "late-adoption-marker":
                    var marker = owner.Messages.Single(row => row.CharacterReferenceAction == StorySceneStillAdoption);
                    owner.Messages.Remove(marker);
                    owner.Messages.Add(marker); break;
                case "reactivation":
                    var close = new ChatMessage { Role = "user", MessageId = Guid.NewGuid().ToString("N"),
                        CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StoryClose,
                        CharacterStoryScopeId = second.Board.ScopeId, Content = "close" };
                    owner.Messages.Add(close);
                    owner.Messages.Add(new ChatMessage { Role = "user", MessageId = Guid.NewGuid().ToString("N"),
                        CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StoryReopen,
                        CharacterStoryScopeId = second.Board.ScopeId, CharacterStoryLifecycleParentId = close.MessageId,
                        CharacterReferenceDigest = second.Proof.PinDigest, Content = "reopen" });
                    Assert.NotNull(ReadStoryboard(owner)?.ReopenedById);
                    break;
                case "visual-edit":
                    second.Edit.Content = $"{second.Reviewed.Title} | A different image | {second.Reviewed.Motion}"; break;
            }
            var board = ReadStoryboard(owner)!;
            var (still, proof) = ChooseActiveStoryboardStill(owner, Limit, board.Scenes[1].RevisionId, board.ScopeId);
            if (allowed)
            {
                Assert.Equal(initial.Id, still?.Id);
                Assert.Equal(digest, proof);
                Assert.Equal("Orbit", board.Scenes[1].Motion);
                Assert.Equal(original.Still, board.Scenes[1].Still);
                Assert.Single(owner.Messages.Where(row => row.CharacterReferenceAction == StorySceneStillAdoption));
            }
            else Assert.Null(still);
        }
        finally { folder.Delete(true); }
    }

    internal static Conversation CreateAdoptedStory(string folder)
    {
        var owner = CreateStory(folder);
        var receipt = CaptureSceneStillAdoption(owner, 1, 2, Limit)!;
        Assert.NotNull(receipt);
        owner.Messages.Add(new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), Content = "Reviewed association",
            CharacterReferenceAction = StorySceneStillAdoption, CharacterReferenceOwnerId = receipt.OwnerId,
            CharacterReferenceDigest = receipt.PinDigest, CharacterReferenceIndex = receipt.PinIndex,
            CharacterStoryScopeId = receipt.Scope, CharacterStoryLifecycleParentId = receipt.Activation ?? receipt.Scope,
            CharacterStoryStillAdoptionPinId = receipt.PinId, CharacterStorySceneId = receipt.Target.RevisionId,
            CharacterStoryStillParentRevisionId = receipt.Source.RevisionId, CharacterStoryStillReuseReceipt = receipt.Anchor
        });
        return owner;
    }

    internal static (Storyboard Board, Scene Reviewed, WholeSceneStillReuse Proof, string Fields, ChatMessage Edit)
        StageAdoptedMotion(Conversation owner, string folder, string motion)
    {
        var board = ReadStoryboard(owner)!;
        var prior = board.Scenes[1];
        var proposed = prior with { Motion = motion };
        var proof = ReviewWholeSceneStillReuse(owner, Clone(owner), board, 2, proposed, Limit,
            source => IsManagedSource(source, folder, folder))!;
        Assert.NotNull(proof);
        string fields = $"{proposed.Title} | {proposed.Still} | {proposed.Motion}";
        var edit = new ChatMessage
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = fields,
            CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = owner.Id,
            CharacterStorySceneId = prior.Id, CharacterStoryScopeId = board.ScopeId,
            CharacterReferenceDigest = proof.PinDigest, CharacterStoryStillParentRevisionId = proof.ParentRevision,
            CharacterStoryStillReuseReceipt = proof.Anchor
        };
        owner.Messages.Add(edit);
        owner.Messages.Add(new ChatMessage { Role = "assistant", Content = "Verified motion edit",
            CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = owner.Id });
        return (board, proposed with { RevisionId = edit.MessageId!, StillAnchor = proof.Anchor, StillLineage = proof.Lineage }, proof, fields, edit);
    }

    [Theory]
    [InlineData("Edit storyboard scene 1: Porch | Dawn | Dolly")]
    [InlineData("Change the motion prompt for storyboard scene named \"Porch\": Dolly")]
    public void Whole_and_named_edits_review_the_same_owned_still_when_only_motion_changes(string input)
    {
        var folder = Directory.CreateTempSubdirectory("parux-motion-still-");
        try
        {
            var owner = CreateStory(folder.FullName);
            var board = ReadStoryboard(owner)!;
            var saved = Clone(owner);
            StoryCommand command = ParseStoryCommand(Parse(input, RouteKind.ChatNormal, hasPin: true).Prompt);
            if (command.Operation == NamedSceneMotionEdit)
                command = BindNamedStoryboardMotionEdit(board, command, 1)!;
            var (pin, digest) = ChooseEditSource(owner, null, Limit);
            var (admission, candidate) = PrepareWholeSceneEdit(owner, board, command, pin, digest, null);
            Assert.Equal(SceneDuplicateAdmission.Allowed, admission);
            var proof = ReviewWholeSceneStillReuse(owner, saved, board, 1, candidate!, Limit, Managed);
            Assert.NotNull(proof);
            var prior = board.Scenes[0];
            var (still, sha) = ChooseActiveStoryboardStill(owner, Limit, prior.RevisionId, board.ScopeId);
            Assert.Equal(prior.RevisionId, proof.ParentRevision);
            Assert.Equal(prior.RevisionId, proof.Lineage);
            Assert.Equal(MakeStillReuseReceipt(still, sha), proof.Anchor);
            Assert.Equal("Dolly", candidate!.Motion);

            Assert.Null(ReviewWholeSceneStillReuse(owner, saved, board, 1, candidate with { Still = "Night" }, Limit, Managed));
            Assert.Null(ReviewWholeSceneStillReuse(owner, saved, board, 1, candidate with { Title = "Different" }, Limit, Managed));
            Assert.Null(ReviewWholeSceneStillReuse(owner, saved, board, 2, candidate, Limit, Managed));
            Assert.Null(ReviewWholeSceneStillReuse(owner, CreateStory(folder.FullName), board, 1, candidate, Limit, Managed));
            string pinPath = pin!.LocalPath;
            File.Delete(pinPath);
            Assert.Null(ReviewWholeSceneStillReuse(owner, saved, board, 1, candidate, Limit, Managed));
        }
        finally { folder.Delete(recursive: true); }

        bool Managed(ChatAttachment item) => IsManagedSource(item, folder.FullName, folder.FullName);
    }

    [Fact]
    public void Changed_or_later_unconfirmed_reference_does_not_fall_back_to_an_old_still()
    {
        var folder = Directory.CreateTempSubdirectory("parux-motion-still-stale-");
        try
        {
            var owner = CreateStory(folder.FullName);
            var board = ReadStoryboard(owner)!;
            var prior = board.Scenes[0];
            var next = prior with { Motion = "Orbit" };
            var saved = Clone(owner);
            saved.Messages[0].Attachments[0].Id = Guid.NewGuid().ToString("N");
            Assert.Null(ReviewWholeSceneStillReuse(owner, saved, board, 1, next, Limit, Managed));
            var laterRequest = Clone(owner).Messages[^2];
            laterRequest.MessageId = Guid.NewGuid().ToString("N");
            owner.Messages.Add(laterRequest);
            Assert.Null(ReviewWholeSceneStillReuse(owner, Clone(owner), board, 1, next, Limit, Managed));
        }
        finally { folder.Delete(recursive: true); }

        bool Managed(ChatAttachment item) => IsManagedSource(item, folder.FullName, folder.FullName);
    }

    [Fact]
    public async Task Reused_animation_source_verifies_the_full_png_and_hash_on_the_same_read()
    {
        var folder = Directory.CreateTempSubdirectory("parux-motion-png-");
        try
        {
            var owner = CreateStory(folder.FullName);
            var source = owner.Messages[^1].Attachments[0];
            string digest = Convert.ToHexString(SHA256.HashData(Png));
            Assert.Equal(Convert.ToBase64String(Png), await ReadSourceAsync(source, digest, Limit, default, requireCompletePng: true));

            byte[] corrupt = (byte[])Png.Clone();
            corrupt[^1] ^= 0x02; // Same length and signature, but corrupted final PNG CRC.
            File.WriteAllBytes(source.LocalPath, corrupt);
            await Assert.ThrowsAsync<IOException>(() => ReadSourceAsync(source, digest, Limit, default, requireCompletePng: true));
            digest = Convert.ToHexString(SHA256.HashData(corrupt));
            await Assert.ThrowsAsync<IOException>(() => ReadSourceAsync(source, digest, Limit, default, requireCompletePng: true));
            Assert.Equal(Convert.ToBase64String(corrupt), await ReadSourceAsync(source, digest, Limit, default));
        }
        finally { folder.Delete(recursive: true); }
    }

    internal static Conversation Clone(Conversation owner) =>
        JsonSerializer.Deserialize<Conversation>(JsonSerializer.SerializeToUtf8Bytes(owner))!;
}
