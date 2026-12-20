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
