using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPreviousPanelFieldTests
{
    [Theory]
    [InlineData("Restore the previous caption for comic panel 2", 2, ComicPanelField.Caption, true)]
    [InlineData("Restore the previous image description for comic panel 12.", 12, ComicPanelField.ImagePrompt, true)]
    [InlineData("Ripristina la didascalia precedente della vignetta 1", 1, ComicPanelField.Caption, true)]
    [InlineData("Ripristina la descrizione precedente della vignetta 3.", 3, ComicPanelField.ImagePrompt, true)]
    [InlineData("Restore the previous caption for comic panel", 0, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel 0", 0, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel 02", 0, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel 13", 13, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel 2\0", 0, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel 2 and 3", 0, ComicPanelField.Caption, false)]
    [InlineData("Restore the previous caption for comic panel ２", 0, ComicPanelField.Caption, false)]
    public void Literal_restore_is_bounded_and_never_admits_a_model_route(string text, int number, ComicPanelField field, bool valid)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.RestorePanelFieldFromPrevious);
        Assert.True(command.EditsPanels);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.RevisesText);
        Assert.False(command.Discuss);
        Assert.Equal(field, command.EditPanelField);
        Assert.Equal(number, command.Count);
        Assert.Equal(valid, command.Valid);
    }

    [Theory]
    [InlineData("How do I restore the previous caption for comic panel 2?")]
    [InlineData("In the story, say: Restore the previous caption for comic panel 2.")]
    [InlineData("Restore the previous caption for comic panels 2 and 3")]
    public void Ordinary_mentions_are_not_literal_restore_commands(string text) => Assert.Null(ComicStoryChat.Parse(text));

    [Theory]
    [InlineData(ComicPanelField.Caption)]
    [InlineData(ComicPanelField.ImagePrompt)]
    public void After_reopen_one_field_is_restored_and_every_other_value_is_kept(ComicPanelField field)
    {
        var (owner, _, current) = Build();
        string currentId = current.MessageId!;
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var target = reopened.Messages.Single(m => m.MessageId == currentId);
        Assert.Null(ComicPreviousDraft.Resolve(reopened, current, requireUnchangedPinEvent: true));
        var previous = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.Resolve(reopened, target,
            requireUnchangedPinEvent: true));
        var after = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.RestorePanelField(target.ComicStory, previous, 2, field));

        Assert.Equal("The lighthouse", after.Title);
        Assert.Equal(current.ComicStory!.Narrative, after.Narrative);
        Assert.Equal(current.ComicStory.Continuity, after.Continuity);
        Assert.Equal(current.ComicStory.Panels[0], after.Panels[0]);
        Assert.Equal(current.ComicStory.Panels[2], after.Panels[2]);
        Assert.Equal(field == ComicPanelField.Caption ? "The tide turns." : "A gentle swell.", after.Panels[1].Caption);
        Assert.Equal(field == ComicPanelField.ImagePrompt ? "Waves below the lantern." : "Clouds over the harbor.", after.Panels[1].ImagePrompt);
        Assert.Equal("A gentle swell.", target.ComicStory!.Panels[1].Caption);
        Assert.NotSame(target.ComicStory.Panels, after.Panels);
        Assert.Equal(2, reopened.Messages.Count);
        Assert.Empty(target.Attachments);
    }

    [Theory]
    [InlineData("swap")]
    [InlineData("descriptions swap")]
    [InlineData("move")]
    [InlineData("insert")]
    [InlineData("remove")]
    [InlineData("other panel")]
    [InlineData("story text")]
    [InlineData("caption unchanged")]
    public void An_ordinal_cannot_borrow_a_previous_value_through_another_operation(string change)
    {
        var (owner, prior, current) = Build();
        var before = prior.ComicStory!;
        current.ComicStory = change switch
        {
            "swap" => before.SwapPanels(1, 2),
            "descriptions swap" => before.SwapPanelImagePrompts(1, 2),
            "move" => before.MovePanel(1, 3),
            "insert" => before.InsertPanelAfter(1, "The logbook opens.", "A brown logbook."),
            "remove" => before.RemovePanel(1),
            "other panel" => before.EditPanel(1, ComicPanelField.Caption, "The crew arrives."),
            "story text" => before.EditStoryText(ComicStoryTextField.Title, "The harbor lighthouse"),
            _ => before.EditPanel(2, ComicPanelField.ImagePrompt, "Clouds over the harbor.")
        };
        var snapshot = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.Resolve(owner, current, requireUnchangedPinEvent: true));
        Assert.Null(ComicPreviousDraft.RestorePanelField(current.ComicStory, snapshot, 2, ComicPanelField.Caption));
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("incognito")]
    [InlineData("duplicate predecessor")]
    [InlineData("duplicate current")]
    [InlineData("alias predecessor")]
    [InlineData("alias current")]
    [InlineData("failed predecessor")]
    [InlineData("streaming predecessor")]
    [InlineData("failed current")]
    [InlineData("streaming current")]
    [InlineData("newer draft")]
    [InlineData("competing predecessor")]
    [InlineData("different reference")]
    [InlineData("same-file repin")]
    [InlineData("clear")]
    public void Stale_or_unproven_predecessors_cannot_supply_a_replacement(string change)
    {
        var (owner, prior, current) = Build();
        switch (change)
        {
            case "fork": owner.Id = Id(); break;
            case "incognito": owner.IsIncognito = true; break;
            case "duplicate predecessor": owner.Messages.Add(new() { MessageId = prior.MessageId }); break;
            case "duplicate current": owner.Messages.Add(new() { MessageId = current.MessageId }); break;
            case "alias predecessor":
                current.CharacterStoryPromptEditId = prior.MessageId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
                owner.Messages.Add(new() { MessageId = prior.MessageId.ToUpperInvariant() });
                break;
            case "alias current":
                current.MessageId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
                owner.Messages.Add(new() { MessageId = current.MessageId.ToUpperInvariant() });
                break;
            case "failed predecessor": prior.IsError = true; break;
            case "streaming predecessor": prior.IsStreaming = true; break;
            case "failed current": current.IsError = true; break;
            case "streaming current": current.IsStreaming = true; break;
            case "newer draft": owner.Messages.Add(Marker(owner, current.ComicStory!, current.MessageId)); break;
            case "competing predecessor":
                owner.Messages.Insert(1, Marker(owner, current.ComicStory!.EditPanel(3,
                    ComicPanelField.Caption, "A moment at the harbor.")!, prior.MessageId));
                break;
            case "different reference": current.CharacterReferenceDigest = new string('a', 64); break;
            case "same-file repin":
                string imageId = Id(), digest = new string('b', 64);
                prior.CharacterStoryLifecycleParentId = current.CharacterStoryLifecycleParentId = imageId;
                prior.CharacterReferenceDigest = current.CharacterReferenceDigest = digest;
                owner.Messages.Insert(0, Pin(owner, imageId, digest));
                owner.Messages.Add(Pin(owner, imageId, digest));
                Assert.NotNull(ComicPreviousDraft.Resolve(owner, current));
                break;
            case "clear":
                owner.Messages.Insert(1, new() { Role = "user", CharacterReferenceOwnerId = owner.Id,
                    CharacterReferenceAction = "clear" });
                break;
        }
        Assert.Null(ComicPreviousDraft.Resolve(owner, current, requireUnchangedPinEvent: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Previous_panel_review_uses_both_exact_owned_snapshots(bool changedOnDisk)
    {
        var (live, _, current) = Build();
        Conversation saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(live))!;
        if (changedOnDisk)
            saved.Messages[0].ComicStory = saved.Messages[0].ComicStory!.EditPanel(2, ComicPanelField.Caption, "Another caption.");
        var result = ComicSavedPanelReview.ComparePreviousPanel(live, saved, current, 2);
        if (changedOnDisk) Assert.Null(result);
        else
        {
            Assert.NotNull(result);
            Assert.Equal("The tide turns.", result.Previous.Caption);
            Assert.Equal("A gentle swell.", result.Current.Caption);
        }
    }

    [Fact]
    public void The_original_pin_before_both_versions_is_not_a_reference_change()
    {
        var (owner, prior, current) = Build();
        string imageId = Id(), digest = new string('a', 64);
        prior.CharacterStoryLifecycleParentId = current.CharacterStoryLifecycleParentId = imageId;
        prior.CharacterReferenceDigest = current.CharacterReferenceDigest = digest;
        owner.Messages.Insert(0, Pin(owner, imageId, digest));
        var previous = ComicPreviousDraft.Resolve(owner, current, requireUnchangedPinEvent: true);
        Assert.NotNull(ComicPreviousDraft.RestorePanelField(current.ComicStory, previous, 2, ComicPanelField.Caption));
    }

    [Fact]
    public void Normal_chat_restore_stays_in_literal_local_save_before_route_selection()
    {
        const string sendPath = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, sendPath))) root = root.Parent;
        Assert.NotNull(root);
        string directory = Path.Combine(root.FullName, "src/PaRuX.App/Services");
        string send = File.ReadAllText(Path.Combine(root.FullName, sendPath));
        string session = File.ReadAllText(Path.Combine(directory, "ChatSession.ComicStory.cs"));
        string literal = File.ReadAllText(Path.Combine(directory, "ChatSession.ComicPanelEdit.cs"));
        int literalRoute = send.IndexOf("var comic = Conversation.IsIncognito ? ComicStoryChat.", StringComparison.Ordinal);
        int generalRoute = send.IndexOf(": ComicStoryChat.Parse(text);", literalRoute, StringComparison.Ordinal);
        Assert.True(literalRoute >= 0 && generalRoute > literalRoute);
        Assert.Contains("?? ComicStoryChat.ParsePreviousPanelField(text)", send[literalRoute..generalRoute]);
        Assert.True(session.IndexOf("if (command.EditsPanels)", StringComparison.Ordinal) <
            session.IndexOf("ObserveDefaultProfile()", StringComparison.Ordinal));
        Assert.Contains("ComicPreviousDraft.RestorePanelField(restoreCurrent, restorePrevious", literal);
        Assert.Contains("parent.CharacterStoryPromptEditId != precedingId", literal);
        Assert.Contains("ComicStoryChat.MatchesRequestDraft(parent.ComicStory, restoreCurrent)", literal);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", literal);
        Assert.DoesNotContain("RequestComicStoryAsync", literal);
        Assert.DoesNotContain("GenerateMedia", literal);
    }

    internal static (Conversation Owner, ChatMessage Previous, ChatMessage Current) Build()
    {
        var owner = new Conversation();
        var before = new ComicStoryDraft("The lighthouse", "Mira checks the lantern. A fishing boat crosses the quiet harbor.",
            "A bright scarf and a white tower.", [
                new(1, "Mira is ready.", "A white tower at dawn."),
                new(2, "The tide turns.", "Waves below the lantern."),
                new(3, "The boat returns.", "A small boat beside the dock.")
            ]);
        var previous = Marker(owner, before);
        var current = Marker(owner, before.EditPanelText(2, "A gentle swell.", "Clouds over the harbor.")!, previous.MessageId);
        owner.Messages.AddRange([previous, current]);
        return (owner, previous, current);
    }

    private static ChatMessage Marker(Conversation owner, ComicStoryDraft draft, string? predecessor = null) =>
        new() { Role = "assistant", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
            CharacterStoryPromptEditId = predecessor, ComicStory = draft };

    private static ChatMessage Pin(Conversation owner, string imageId, string digest) =>
        new() { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "pin",
            Attachments = [new() { Id = imageId }], CharacterReferenceDigest = digest };

    private static string Id() => Guid.NewGuid().ToString("N");
}
