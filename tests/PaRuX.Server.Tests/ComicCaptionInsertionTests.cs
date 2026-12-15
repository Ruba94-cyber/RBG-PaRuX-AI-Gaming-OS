using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicCaptionInsertionTests
{
    [Theory]
    [InlineData("Reuse the caption from comic panel 2 in a new panel after 1: Fog over the bow.", 2, 1, "Fog over the bow.")]
    [InlineData("Riusa la didascalia della vignetta 2 del fumetto in una nuova vignetta dopo la vignetta 2: Nebbia a prua.", 2, 2, "Nebbia a prua.")]
    public void Normal_chat_recognizes_exact_literal_reuse_without_requesting_a_model(string input, int source, int after, string prompt)
    {
        var request = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(request.Valid && request.EditsPanels);
        Assert.False(request.RevisesText || request.Discuss);
        Assert.Equal(source, request.Count);
        Assert.Equal(after, request.InsertCopiedCaptionAfter);
        Assert.Equal(prompt, request.AppendImagePrompt);
    }

    [Theory]
    [InlineData("Reuse the caption from comic panel 0 in a new panel after 1: Fog.")]
    [InlineData("Reuse the caption from comic panel 1 in a new panel after 13: Fog.")]
    [InlineData("Reuse the caption from comic panel 1 in a new panel after 2")]
    [InlineData("Reuse the caption from comic panel 1 in a new panel after 2:")]
    [InlineData("Reuse the caption from comic panel 1 in a new panel after 2: Fog\nClouds.")]
    public void Invalid_explicit_commands_are_recognized_but_rejected(string input) =>
        Assert.False(Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input)).Valid);

    [Fact]
    public void Adds_one_new_visual_description_and_keeps_all_original_text()
    {
        var original = Draft();
        var changed = Assert.IsType<ComicStoryDraft>(original.InsertAfterWithCopiedCaption(2, 1, "Fog over the bow."));
        Assert.Equal(changed.Title, original.Title);
        Assert.Equal(changed.Narrative, original.Narrative);
        Assert.Equal(changed.Continuity, original.Continuity);
        Assert.Equal(2, original.Panels.Length);
        Assert.Equal(original.Panels[0], changed.Panels[0]);
        Assert.Equal(new ComicStoryPanel(2, original.Panels[1].Caption, "Fog over the bow."), changed.Panels[1]);
        Assert.Equal(original.Panels[1] with { Number = 3 }, changed.Panels[2]);
    }

    [Theory]
    [InlineData(0, 1, "Fog over the bow.")]
    [InlineData(3, 1, "Fog over the bow.")]
    [InlineData(2, 3, "Fog over the bow.")]
    [InlineData(2, 1, "THE BOAT TURNS.")]
    public void Refuses_missing_positions_or_a_repeated_prompt(int source, int after, string prompt) =>
        Assert.Null(Draft().InsertAfterWithCopiedCaption(source, after, prompt));

    [Fact]
    public void Full_draft_keeps_every_existing_panel()
    {
        var full = Draft() with { Panels = Enumerable.Range(1, 12).Select(i =>
            new ComicStoryPanel(i, "Caption", "A different view " + i)).ToArray() };
        Assert.Null(full.InsertAfterWithCopiedCaption(1, 12, "Over the rooftops."));
        Assert.Equal(12, full.Panels.Length);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("different latest", false)]
    [InlineData("duplicate predecessor", false)]
    [InlineData("private", false)]
    [InlineData("alternate owner", false)]
    [InlineData("changed content", false)]
    [InlineData("wrong marker", false)]
    [InlineData("hidden attachment", false)]
    [InlineData("changed reference", false)]
    public void Matches_only_the_exact_saved_revision_and_text_only_suffix(string condition, bool accepts)
    {
        SQLitePCL.Batteries_V2.Init();
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE history(document TEXT NOT NULL);";
        command.ExecuteNonQuery();
        var saved = new Conversation { Id = Id() };
        var first = Marker(saved, Draft());
        saved.Messages.Add(first);
        var candidate = RoundTrip(saved);
        var request = new ChatMessage { MessageId = Id(), Role = "user", CharacterReferenceOwnerId = candidate.Id,
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion };
        var newDraft = Draft().InsertAfterWithCopiedCaption(2, 1, "Fog over the bow.")!;
        var revision = Marker(candidate, newDraft);
        revision.CharacterStoryPromptEditId = first.MessageId;
        candidate.Messages.Add(request);
        candidate.Messages.Add(revision);
        switch (condition)
        {
            case "different latest": saved.Messages.Add(Marker(saved, Draft())); break;
            case "duplicate predecessor": saved.Messages.Add(new() { MessageId = first.MessageId }); break;
            case "private": saved.IsIncognito = true; break;
            case "alternate owner": candidate.Id = Id(); break;
            case "changed content": saved.Messages[0].ComicStory = Draft().EditPanel(2, ComicPanelField.Caption, "A new line."); break;
            case "wrong marker": revision.CharacterStoryPromptEditId = Id(); break;
            case "hidden attachment": revision.Attachments.Add(new()); break;
            case "changed reference": revision.CharacterReferenceDigest = new string('a', 64); break;
        }
        command.CommandText = "INSERT INTO history VALUES($document);";
        command.Parameters.AddWithValue("$document", JsonSerializer.Serialize(saved));
        command.ExecuteNonQuery();
        command.CommandText = "SELECT document FROM history;";
        var durable = JsonSerializer.Deserialize<Conversation>((string)command.ExecuteScalar()!)!;
        Assert.Equal(accepts, ComicCaptionInsertion.MatchesSuffix(candidate, durable, first.MessageId!, 2, 1,
            "Fog over the bow.", request.MessageId!, revision.MessageId!));
    }

    [Fact]
    public void The_general_chat_handler_requires_a_durable_checkpoint_and_guarded_save()
    {
        var privateSource = AppSource("ChatSession.cs");
        Assert.Contains("?? ComicStoryChat.ParseLiteralPanelPair(text) ?? ComicStoryChat.ParseCaptionInsertion(text)", privateSource);
        string view = AppSource("ChatSession.ComicPanelEdit.cs");
        Assert.Contains("if (owner.IsIncognito || incompatibleInput || !command.Valid", view);
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", view);
        Assert.Contains("ComicCaptionInsertion.FromSaved(", view);
        Assert.Contains("HistoryStore.SaveComicCaptionInsertion", view);
        string history = AppSource("HistoryStore.cs");
        int a = history.IndexOf("internal static bool SaveComicCaptionInsertion", StringComparison.Ordinal);
        Assert.True(a >= 0);
        int b = history.IndexOf("internal static bool SaveComicStoryboardAppend", a, StringComparison.Ordinal);
        Assert.True(b > a);
        var guard = history[a..b];
        Assert.Contains("SaveCore(conversation, localCheckpoint: true, checkpoint", guard);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", guard);
        Assert.Contains("ComicCaptionInsertion.MatchesSuffix", guard);
    }

    private static string AppSource(string file)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path is not null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln")))
                return File.ReadAllText(Path.Combine(path.FullName, "src", "PaRuX.App", "Services", file));
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }
    private static ComicStoryDraft Draft() => new("A harbor", "The sun rises.", "Use the same lantern.",
        [new(1, "Look ahead.", "On deck."), new(2, "Stay here.", "The boat turns.")]);
    private static ChatMessage Marker(Conversation owner, ComicStoryDraft draft) => new()
    {
        Role = "assistant", MessageId = Id(), ComicStory = draft,
        CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft
    };
    private static Conversation RoundTrip(Conversation value) =>
        JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(value))!;
    private static string Id() => Guid.NewGuid().ToString("N");
}
