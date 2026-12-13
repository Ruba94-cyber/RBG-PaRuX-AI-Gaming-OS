using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatCharacterReferenceReviewTests
{
    private static ChatAttachment Image(string name, string? path = null) => new()
    {
        FileName = name, LocalPath = path ?? $"C:\\Fixture\\{name}", SizeBytes = 92
    };
    private static ChatMessage Pin(Conversation chat, params ChatAttachment[] images) => new()
    {
        Role = "user", CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = "pin",
        CharacterReferenceDigest = new string(images.Length > 1 ? 'b' : 'a', 64),
        CharacterReferenceDigests = images.Length > 1 ? [new('a',64), new('b',64)] : null,
        CharacterReferenceIndex = images.Length > 1 ? 2 : null, Attachments = images.ToList()
    };

    [Theory]
    [InlineData("Show character references")]
    [InlineData("Mostra i riferimenti del personaggio.")]
    [InlineData("/character show references")]
    public void The_intent_is_recognized_with_or_without_a_pin(string text)
    {
        foreach (bool hasPin in new[] { false, true })
            Assert.Equal(("show-references", string.Empty), ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin));
    }

    [Theory]
    [InlineData("Can you show character references?")]
    [InlineData("Show character references?")]
    [InlineData("Explain how to show character references")]
    public void Ordinary_questions_and_prose_are_not_claimed(string text) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, true).Action);

    [Fact]
    public void Reopened_history_reports_the_current_order_and_single_active_reference()
    {
        var chat = new Conversation();
        chat.Messages.Add(Pin(chat, Image("Luma day.png"), Image("Luma night.png")));
        chat.Messages.Add(Pin(new Conversation(), Image("Foreign.png")));
        var restored = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        string before = JsonSerializer.Serialize(restored);
        var review = ChatCharacterReferencePolicy.ReadReferenceReview(restored, 1024);
        Assert.True(review.HasPin);
        Assert.Collection(review.Rows,
            row => Assert.Equal((1, "Luma day.png", false), (row.Number, row.DisplayName, row.Active)),
            row => Assert.Equal((2, "Luma night.png", true), (row.Number, row.DisplayName, row.Active)));
        Assert.Equal(before, JsonSerializer.Serialize(restored));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("clear")]
    [InlineData("private")]
    public void Cleared_inherited_and_private_history_does_not_expose_a_pin(string scenario)
    {
        var chat = new Conversation();
        chat.Messages.Add(Pin(chat, Image("Luma.png")));
        if (scenario == "foreign") chat = new Conversation { Messages = chat.Messages };
        if (scenario == "private") chat.IsIncognito = true;
        if (scenario == "clear") chat.Messages.Add(new ChatMessage
        {
            Role = "user", CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = "clear"
        });
        var review = ChatCharacterReferencePolicy.ReadReferenceReview(chat,1024);
        Assert.False(review.HasPin);
        Assert.Empty(review.Rows);
    }

    [Theory]
    [InlineData("bad-digest")]
    [InlineData("unpaired-index")]
    [InlineData("same-path")]
    [InlineData("same-id")]
    [InlineData("invalid-image")]
    public void Invalid_latest_set_never_falls_back_to_an_older_pin(string scenario)
    {
        var chat = new Conversation();
        chat.Messages.Add(Pin(chat, Image("Older.png")));
        var first=Image("Luma.png");
        var second=Image("Luma night.png");
        var latest=Pin(chat,first,second);
        chat.Messages.Add(latest);
        if (scenario == "bad-digest") latest.CharacterReferenceDigest = new string('a',64);
        if (scenario == "unpaired-index") latest.CharacterReferenceIndex = null;
        if (scenario == "same-path") second.LocalPath = first.LocalPath;
        if (scenario == "same-id") second.Id = first.Id;
        if (scenario == "invalid-image") second.SizeBytes = 0;
        var review = ChatCharacterReferencePolicy.ReadReferenceReview(chat,1024);
        Assert.True(review.HasPin);
        Assert.Empty(review.Rows);
    }

    [Theory]
    [InlineData("C:\\Private\\Luma.png")]
    [InlineData("../Luma.png")]
    [InlineData("Luma\nACTIVE.png")]
    [InlineData("Luma\u202e.png")]
    [InlineData("[Luma](https://example.invalid)")]
    public void Path_or_spoof_like_names_are_not_exposed_but_the_ordinal_survives(string name)
    {
        var chat = new Conversation();
        chat.Messages.Add(Pin(chat,Image(name,"C:\\Fixture\\actual.png")));
        var row=Assert.Single(ChatCharacterReferencePolicy.ReadReferenceReview(chat,1024).Rows);
        Assert.True(row.Active);
        Assert.Equal(1,row.Number);
        Assert.Null(row.DisplayName);
    }
}
