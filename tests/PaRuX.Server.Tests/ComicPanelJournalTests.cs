using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelJournalTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
    private readonly ComicPanelScope _scope;
    private static readonly ComicStoryDraft Draft = new("The story", "A peer solved it.", "Same room",
        [new(1, "First", "An empty room"), new(2, "Second", "A bright doorway")]);

    public ComicPanelJournalTests()
    {
        string revision = Guid.NewGuid().ToString("N");
        _scope = new(Guid.NewGuid().ToString("N"), revision, revision);
        using var c = Open();
        Execute(c, "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);");
        ComicPanelJournal.EnsureSchema(c);
        Put(c, Marker(_scope));
    }
    public void Dispose()
    {
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
            try { File.Delete(_db + suffix); } catch (IOException) { }
    }

    [Fact]
    public void Reopen_retains_stable_ids_and_only_exact_committed_job_receipt()
    {
        string panelId;
        string job = Guid.NewGuid().ToString("N");
        using (var c = Open())
        {
            var init = Assert.IsType<ComicPanelJournalSnapshot>(ComicPanelJournal.Open(c, _scope, Draft, null, true));
            var first = init.Items[0];
            panelId = first.Panel.PanelId;
            var submitting = new ComicPanelState(ComicPanelPhase.Submitting, Guid.NewGuid().ToString("N"));
            Assert.True(ComicPanelJournal.Commit(c, _scope, Draft, null, first.Panel, first.State, submitting));
            Assert.False(ComicPanelJournal.Commit(c, _scope, Draft, null, first.Panel, first.State, submitting));
            Assert.True(ComicPanelJournal.Commit(c, _scope, Draft, null, first.Panel, submitting,
                submitting with { Phase = ComicPanelPhase.Accepted, JobId = job }));
        }
        using var read = Open();
        var reopened = Assert.IsType<ComicPanelJournalSnapshot>(ComicPanelJournal.Open(read, _scope, Draft, null, true));
        Assert.Equal(panelId, reopened.Items[0].Panel.PanelId);
        Assert.Equal(job, reopened.Items[0].State.JobId);
        Assert.Equal(ComicPanelPhase.Accepted, reopened.Items[0].State.Phase);
        Assert.Empty(reopened.Items.Where(i => i.State.Asset != null));
        Assert.Equal(ComicPanelPhase.NotStarted, reopened.Items[1].State.Phase);
        var invented = reopened.Items[0].State with
            { Phase = ComicPanelPhase.Completed, Asset = new("new-image", new string('a', 64), 100, "image/png") };
        Assert.False(ComicPanelJournal.Commit(read, _scope, Draft, null, reopened.Items[0].Panel, reopened.Items[0].State, invented));
    }

    [Fact]
    public void Forced_database_failure_rolls_back_without_resetting_an_accepted_attempt()
    {
        using var c = Open();
        var initial = ComicPanelJournal.Open(c, _scope, Draft, null, true)!.Items[0];
        var submitting = new ComicPanelState(ComicPanelPhase.Submitting, Guid.NewGuid().ToString("N"));
        Assert.True(ComicPanelJournal.Commit(c, _scope, Draft, null, initial.Panel, initial.State, submitting));
        var accepted = submitting with { Phase = ComicPanelPhase.Accepted, JobId = Guid.NewGuid().ToString("N") };
        Assert.True(ComicPanelJournal.Commit(c, _scope, Draft, null, initial.Panel, submitting, accepted));
        Execute(c, "CREATE TRIGGER blocked BEFORE UPDATE ON local_comic_panel_journal BEGIN SELECT RAISE(FAIL,'fixture refused save'); END;");
        Assert.False(ComicPanelJournal.Commit(c, _scope, Draft, null, initial.Panel, accepted,
            accepted with { Phase = ComicPanelPhase.Cancelled }));
        using var read = Open();
        Assert.Equal(accepted, ComicPanelJournal.Open(read, _scope, Draft, null, false)!.Items[0].State);
    }

    [Fact]
    public void Foreign_duplicate_or_newer_draft_marker_refuses_without_discarding_old_checkpoint()
    {
        using var c = Open();
        var initial = ComicPanelJournal.Open(c, _scope, Draft, null, true)!;
        Put(c, Marker(_scope) with { CharacterReferenceOwnerId = Guid.NewGuid().ToString("N") });
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        Put(c, Marker(_scope), Marker(_scope));
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        string newer = Guid.NewGuid().ToString("N");
        Put(c, Marker(_scope), Marker(_scope with { StoryId = newer, RevisionId = newer }));
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        Put(c, Marker(_scope));
        Assert.Equal(initial.Items[0].Panel.PanelId, ComicPanelJournal.Open(c, _scope, Draft, null, false)!.Items[0].Panel.PanelId);
    }

    [Fact]
    public void Corrupt_or_ambiguous_checkpoint_never_reinitializes_pending_panels()
    {
        using var c = Open();
        Assert.NotNull(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        var malformed = Encoding.UTF8.GetBytes("""{"Version":1,"Version":1}""");
        using var overwrite = c.CreateCommand();
        overwrite.CommandText = "UPDATE local_comic_panel_journal SET document_json=$blob;";
        overwrite.Parameters.AddWithValue("$blob", malformed);
        overwrite.ExecuteNonQuery();
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        using var read = c.CreateCommand();
        read.CommandText = "SELECT document_json FROM local_comic_panel_journal;";
        Assert.Equal(malformed, Assert.IsType<byte[]>(read.ExecuteScalar()));
    }

    [Fact]
    public void Reference_and_draft_have_to_match_the_saved_marker_exactly()
    {
        using var c = Open();
        var reference = new ComicPanelReference(_scope.ChatId, Guid.NewGuid().ToString("N"), new string('a', 64));
        var draftMarker = Marker(_scope) with { CharacterStoryLifecycleParentId = reference.AttachmentId,
            CharacterReferenceDigest = reference.Sha256.ToUpperInvariant() };
        Put(c, draftMarker);
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, reference, true));
        Put(c, Pin(reference), draftMarker);
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft with { Narrative = "A different story." }, reference, true));
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, reference with { Sha256 = new string('b', 64) }, true));
        Assert.NotNull(ComicPanelJournal.Open(c, _scope, Draft, reference, true));
    }

    [Theory]
    [InlineData("single", true)]
    [InlineData("selected alternate", true)]
    [InlineData("later foreign pin", true)]
    [InlineData("later owned clear", false)]
    [InlineData("later other active attachment", false)]
    [InlineData("digest differs", false)]
    [InlineData("other ordinal selected", false)]
    [InlineData("duplicate attachments", false)]
    [InlineData("format alias", false)]
    public void Durable_pin_must_still_bind_the_exact_selected_image_in_the_saved_draft(string scenario, bool available)
    {
        using var c = Open();
        var reference = new ComicPanelReference(_scope.ChatId, Guid.NewGuid().ToString("N"), new string('a', 64));
        var draftMarker = Marker(_scope) with { CharacterStoryLifecycleParentId = reference.AttachmentId,
            CharacterReferenceDigest = reference.Sha256 };
        object currentPin = Pin(reference);
        object? later = null;
        if (scenario is "selected alternate" or "other ordinal selected" or "duplicate attachments")
            currentPin = new
            {
                Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = "pin",
                CharacterReferenceOwnerId = _scope.ChatId, CharacterReferenceDigest = reference.Sha256,
                CharacterReferenceIndex = scenario == "other ordinal selected" ? 1 : 2,
                CharacterReferenceDigests = new[] { new string('b', 64), reference.Sha256 },
                Attachments = new[] {
                    new { Id = scenario == "duplicate attachments" ? reference.AttachmentId : Guid.NewGuid().ToString("N") },
                    new { Id = reference.AttachmentId }
                }
            };
        if (scenario == "later foreign pin") later = Pin(reference with { ChatId = Guid.NewGuid().ToString("N") });
        if (scenario == "later owned clear") later = new
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = "clear",
            CharacterReferenceOwnerId = _scope.ChatId
        };
        if (scenario == "later other active attachment") later = Pin(reference with { AttachmentId = Guid.NewGuid().ToString("N") });
        if (scenario == "digest differs") currentPin = Pin(reference with { Sha256 = new string('b', 64) });
        if (scenario == "format alias") currentPin = new
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = "pin",
            CharacterReferenceOwnerId = _scope.ChatId, CharacterReferenceDigest = reference.Sha256,
            attachments = new[] { new { Id = reference.AttachmentId } }
        };

        // Admission must be bound to the durable active pin, not the matching
        // string markers on this already saved draft alone.
        Put(c, Pin(reference), draftMarker);
        var saved = ComicPanelJournal.Open(c, _scope, Draft, reference, true)!;
        if (later is null) Put(c, currentPin, draftMarker);
        else Put(c, currentPin, draftMarker, later);
        Assert.Equal(available, ComicPanelJournal.Open(c, _scope, Draft, reference, false) is not null);
        Put(c, Pin(reference), draftMarker);
        Assert.Equal(saved.Items[0].Panel.PanelId, ComicPanelJournal.Open(c, _scope, Draft, reference, false)!.Items[0].Panel.PanelId);
    }

    [Fact]
    public void Draft_without_a_reference_cannot_admit_a_durable_pin_selected_after_it_but_can_follow_a_clear()
    {
        using var c = Open();
        var reference = new ComicPanelReference(_scope.ChatId, Guid.NewGuid().ToString("N"), new string('a', 64));
        Put(c, Marker(_scope), Pin(reference));
        Assert.Null(ComicPanelJournal.Open(c, _scope, Draft, null, true));
        Put(c, Pin(reference), new
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = "clear",
            CharacterReferenceOwnerId = _scope.ChatId
        }, Marker(_scope));
        Assert.NotNull(ComicPanelJournal.Open(c, _scope, Draft, null, true));
    }

    private static object Pin(ComicPanelReference reference) => new
    {
        Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = "pin",
        CharacterReferenceOwnerId = reference.ChatId, CharacterReferenceDigest = reference.Sha256,
        Attachments = new[] { new { Id = reference.AttachmentId } }
    };

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _db, Pooling = false }.ToString());
        c.Open();
        return c;
    }
    private static void Execute(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    private sealed record DraftMarker(string Role, string MessageId, string CharacterReferenceAction,
        string CharacterReferenceOwnerId, ComicStoryDraft ComicStory,
        string? CharacterStoryLifecycleParentId = null, string? CharacterReferenceDigest = null);
    private static DraftMarker Marker(ComicPanelScope s) => new("assistant", s.RevisionId, "story-comic-draft", s.ChatId, Draft);
    private void Put(SqliteConnection c, params object[] markers)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO conversations(id,document_json) VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET document_json=excluded.document_json;";
        cmd.Parameters.AddWithValue("$id", _scope.ChatId);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new { Id = _scope.ChatId, IsIncognito = false, Messages = markers }));
        cmd.ExecuteNonQuery();
    }
}
