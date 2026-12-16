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

    [Theory]
    [InlineData("Duplicate comic panel 2 after panel 1 with this visual change: Fog over the bow.", "Fog over the bow.")]
    [InlineData("Duplica la vignetta 2 del fumetto dopo la vignetta 1 con questa modifica visiva: Nebbia a prua.", "Nebbia a prua.")]
    public void Explicit_duplicate_keeps_the_two_source_fields_and_adds_only_the_visible_change(string input, string change)
    {
        var original = Draft();
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.Valid && command.DuplicatePanelWithVisualChange && command.EditsPanels);
        Assert.False(command.RevisesText || command.Discuss);
        var updated = Assert.IsType<ComicStoryDraft>(ComicCaptionInsertion.Prepare(original, command.Count,
            command.InsertCopiedCaptionAfter!.Value, command.AppendImagePrompt, keepSourcePrompt: true));
        Assert.Equal(original.Panels[0], updated.Panels[0]);
        Assert.Equal(original.Panels[1] with { Number = 3 }, updated.Panels[2]);
        Assert.Equal(new ComicStoryPanel(2, original.Panels[1].Caption, original.Panels[1].ImagePrompt + "; " + change), updated.Panels[1]);
        Assert.Equal((original.Title, original.Narrative, original.Continuity), (updated.Title, updated.Narrative, updated.Continuity));
        Assert.Equal(2, original.Panels.Length);
    }

    [Theory]
    [InlineData("Duplicate comic panel 2 after panel 4.")]
    [InlineData("Duplica la vignetta 2 del fumetto dopo la vignetta 4.")]
    [InlineData("Duplicate comic panel 2 after panel 4 with this visual change:")]
    [InlineData("Duplicate comic panel 2 after panel 4 with this visual change: Fog\nbehind it.")]
    [InlineData("Duplicate comic panel 2 after panel 13 with this visual change: Fog.")]
    public void Bare_or_malformed_duplicate_is_a_local_refusal_not_a_generation_request(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.EditsPanels && command.DuplicatePanelWithVisualChange);
        Assert.False(command.Valid || command.RevisesText || command.Discuss);
    }

    [Fact]
    public void Duplicate_respects_combined_length_and_does_not_copy_an_existing_prompt_into_the_new_position()
    {
        var original = Draft();
        Assert.Null(ComicCaptionInsertion.Prepare(original, 2, 1, new string('x', 360), true));
        Assert.Null(ComicCaptionInsertion.Prepare(original, 2, 1, "", true));
        Assert.Null(ComicCaptionInsertion.Prepare(original, 2, 3, "Fog.", true));
        var already = original with { Panels = [..original.Panels, new(3, "A line", "The boat turns.; FOG.")] };
        Assert.Null(ComicCaptionInsertion.Prepare(already, 2, 1, "Fog.", true));
        var full = original with { Panels = Enumerable.Range(1, 12)
            .Select(i => new ComicStoryPanel(i, "Caption", "A view " + i)).ToArray() };
        Assert.Null(ComicCaptionInsertion.Prepare(full, 2, 12, "Fog.", true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Duplicate_suffix_checks_the_exact_durable_story_after_an_independent_source_edit(bool concurrentWrite)
    {
        var root = Directory.CreateTempSubdirectory("parux-comic-copy-");
        try
        {
            string path = Path.Combine(root.FullName, "history.sqlite");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            var saved = new Conversation { Id = Id() };
            var parent = Marker(saved, Draft());
            parent.Attachments.Add(new() { LocalPath = "original.png", SizeBytes = 19 });
            saved.Messages.Add(parent);
            using var create = db.CreateCommand();
            create.CommandText = "CREATE TABLE history(document TEXT NOT NULL); INSERT INTO history VALUES($document);";
            create.Parameters.AddWithValue("$document", JsonSerializer.Serialize(saved));
            create.ExecuteNonQuery();
            var staged = RoundTrip(saved);
            var request = new ChatMessage { MessageId = Id(), Role = "user", CharacterReferenceOwnerId = saved.Id,
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion };
            var revision = Marker(staged, ComicCaptionInsertion.Prepare(Draft(), 2, 1, "Fog.", true)!);
            revision.CharacterStoryPromptEditId = parent.MessageId;
            staged.Messages.Add(request);
            staged.Messages.Add(revision);

            if (concurrentWrite)
            {
                using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                writer.Open();
                parent.ComicStory = Draft().EditPanel(2, ComicPanelField.ImagePrompt, "Camera points toward the bridge.");
                using var edit = writer.CreateCommand();
                edit.CommandText = "UPDATE history SET document=$document;";
                edit.Parameters.AddWithValue("$document", JsonSerializer.Serialize(saved));
                Assert.Equal(1, edit.ExecuteNonQuery());
            }

            using var tx = db.BeginTransaction(deferred: false);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT document FROM history;";
            string before = (string)command.ExecuteScalar()!;
            var durable = JsonSerializer.Deserialize<Conversation>(before)!;
            bool admit = ComicCaptionInsertion.MatchesSuffix(staged, durable, parent.MessageId!, 2, 1, "Fog.",
                request.MessageId!, revision.MessageId!, keepSourcePrompt: true);
            Assert.Equal(!concurrentWrite, admit);
            if (admit)
            {
                command.CommandText = "UPDATE history SET document=$document;";
                command.Parameters.AddWithValue("$document", JsonSerializer.Serialize(staged));
                Assert.Equal(1, command.ExecuteNonQuery());
                tx.Commit();
            }
            else tx.Rollback();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT document FROM history;";
            string stored = (string)read.ExecuteScalar()!;
            if (concurrentWrite) Assert.Equal(before, stored);
            var reopened = JsonSerializer.Deserialize<Conversation>(stored)!;
            Assert.Equal(concurrentWrite ? 1 : 3, reopened.Messages.Count);
            Assert.Equal("original.png", reopened.Messages[0].Attachments.Single().LocalPath);
            if (!concurrentWrite)
            {
                Assert.Empty(reopened.Messages[2].Attachments);
                Assert.Equal("The boat turns.; Fog.", reopened.Messages[2].ComicStory!.Panels[1].ImagePrompt);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void The_general_chat_handler_requires_a_durable_checkpoint_and_guarded_save()
    {
        var privateSource = AppSource("ChatSession.cs");
        Assert.Contains("?? ComicStoryChat.ParseLiteralPanelPair(text) ?? ComicStoryChat.ParseDuplicatePanel(text)", privateSource);
        Assert.Contains("?? ComicStoryChat.ParseCaptionInsertion(text)", privateSource);
        string view = AppSource("ChatSession.ComicPanelEdit.cs");
        Assert.Contains("if (owner.IsIncognito || incompatibleInput || !command.Valid", view);
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", view);
        Assert.Contains("ComicCaptionInsertion.FromSaved(", view);
        Assert.Contains("HistoryStore.SaveComicCaptionInsertion", view);
        Assert.Contains("ComicStoryChat.MatchesRequestDraft(parent.ComicStory, duplicateSnapshot)", view);
        Assert.Contains("!duplicatePanel || OwnsDuplicateVisit()", view);
        Assert.Contains("owner.Messages.Remove(revision);", view);
        Assert.Contains("owner.Messages.Remove(request);", view);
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
