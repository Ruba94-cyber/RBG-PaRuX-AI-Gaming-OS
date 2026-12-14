using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StorySceneTextPersistenceTests
{
    [Theory]
    [InlineData(0, 0xD800)]
    [InlineData(1, 0xDC00)]
    [InlineData(2, 0xDBFF)]
    public void Reviewed_scene_fields_must_not_change_at_the_json_boundary(int field, int invalidCodeUnit)
    {
        string[] fields = ["Scene", "Blue sky", "Camera pans"];
        fields[field] += (char)invalidCodeUnit;
        string original = string.Join(" | ", fields);

        // These are actual UTF-16 code units, not escaped strings in xUnit's metadata.
        Assert.NotEqual(original, JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(original)));
        Assert.Equal("invalid", ParseStoryCommand("scene " + original).Operation);
        Assert.Equal("invalid", ParseStoryCommand("edit 1 " + original).Operation);
        Assert.Equal("invalid", ParseStoryCommand("insert 1 " + original).Operation);
    }

    [Fact]
    public void Title_and_single_prompt_cannot_checkpoint_a_lone_surrogate()
    {
        string invalid = "Last turn " + (char)0xD800;
        Assert.Equal("invalid", ParseStoryCommand("start " + invalid).Operation);
        Assert.Equal("invalid", ParseStoryCommand("rename-scene 1 " + invalid).Operation);
        Assert.Equal("invalid", ParseStoryCommand("edit-still 1 " + invalid).Operation);
    }

    [Fact]
    public void Exact_scene_text_including_emoji_and_literal_replacement_character_reopens_unchanged()
    {
        const string fields = "Orbit 🚀 | Earth � at twilight | Pan 🌍";
        var command = ParseStoryCommand("scene " + fields);
        Assert.Equal("scene", command.Operation);

        var chat = new Conversation();
        Add(chat, Pin, "pin").CharacterReferenceDigest = new string('a', 64);
        Add(chat, StoryStart, "A story 🚀");
        Add(chat, StoryScene, command.Text);
        var before = Assert.IsType<Storyboard>(ReadStoryboard(chat));
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Assert.IsType<Storyboard>(ReadStoryboard(reopened));
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Scenes, after.Scenes);
        Scene scene = Assert.Single(after.Scenes);
        Assert.Equal("Orbit 🚀", scene.Title);
        Assert.Equal("Earth � at twilight", scene.Still);
        Assert.Equal("Pan 🌍", scene.Motion);
    }

    private static ChatMessage Add(Conversation chat, string action, string text)
    {
        var row = new ChatMessage
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = text,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = chat.Id
        };
        chat.Messages.Add(row);
        return row;
    }
}
