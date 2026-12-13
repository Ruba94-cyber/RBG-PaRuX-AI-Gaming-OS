using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryDirectionCopyTests
{
    [Theory]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2.")]
    [InlineData("Copia la regia visiva dalla scena 1 alla scena 2 dello storyboard")]
    public void Literal_direction_command_names_two_distinct_scenes(string text) =>
        Assert.Equal(new StoryCommand("direction-copy", string.Empty, 1, 2), TrySceneDirectionCopyFollowUp(text));

    [Theory]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 1")]
    [InlineData("Copy visual direction from storyboard scene 01 to scene 2")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 99")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2 and render")]
    [InlineData("Copy visual direction from storyboard scene")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2\nextra")]
    public void Invalid_explicit_directions_do_not_become_generic_requests(string text) =>
        Assert.Equal("invalid", TrySceneDirectionCopyFollowUp(text)?.Operation);

    [Theory]
    [InlineData("Can you copy visual direction from storyboard scene 1 to scene 2?")]
    [InlineData("Explain how to copy visual direction from storyboard scene 1 to scene 2.")]
    public void Questions_are_not_scene_mutations(string text) =>
        Assert.Null(TrySceneDirectionCopyFollowUp(text));

    [Fact]
    public void Policy_preserves_title_with_both_source_prompts_and_rejects_stale_visible_board()
    {
        var (owner, _, image) = Board("generated-placeholder.png");
        var reviewed = ReadStoryboard(owner)!;
        var cmd = new StoryCommand("direction-copy", string.Empty, 1, 2);
        Assert.Equal((SceneDuplicateAdmission.Allowed, "Destination | Luma wears a blue scarf | Pan left"),
            PrepareSceneDirectionCopy(owner, reviewed, cmd, image, Digest, null));
        Add(owner, StoryEdit, "Source | A different scarf | Pan left", reviewed.ScopeId, reviewed.Scenes[0].Id);
        Assert.Equal(SceneDuplicateAdmission.ChangedBoard,
            PrepareSceneDirectionCopy(owner, reviewed, cmd, image, Digest, null).Admission);
        Assert.Equal(SceneDuplicateAdmission.MissingScene,
            PrepareSceneDirectionCopy(owner, ReadStoryboard(owner)!, cmd with { Destination = 3 }, image, Digest, null).Admission);
    }

    private static readonly string Digest = new('a', 64);
    private static (Conversation Owner, ChatMessage Pin, ChatAttachment Image) Board(string path)
    {
        var owner = new Conversation();
        var pin = Add(owner, Pin, "pin");
        pin.CharacterReferenceDigest = Digest;
        var image = new ChatAttachment { LocalPath = path, FileName = Path.GetFileName(path), MediaType = "image/png", SizeBytes = 32 };
        pin.Attachments.Add(image);
        string scope = Add(owner, StoryStart, "Lighthouse").MessageId!;
        Add(owner, StoryScene, "Source | Luma wears a blue scarf | Pan left", scope);
        Add(owner, StoryScene, "Destination | Luma at sunset | Hold", scope);
        return (owner, pin, image);
    }

    private static ChatMessage Add(Conversation owner, string action, string body, string? scope = null, string? scene = null)
    {
        var row = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user", Content = body,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = owner.Id,
            CharacterStoryScopeId = scope, CharacterStorySceneId = scene };
        owner.Messages.Add(row);
        return row;
    }
}
