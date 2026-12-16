using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProtectedComicPanelArchiveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("comic-private-test-");
    private readonly ComicPanelScope _scope = new(Id(), Id(), Id());
    private string ArchivePath => Path.Combine(_root.FullName, "protected-fixture.sqlite");
    private DateTimeOffset _clock = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private string JournalPath => Path.Combine(_root.FullName, "history-fixture.sqlite");
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGOo/w8AAgABf//RyUkAAAAASUVORK5CYII=");
    private static string Id() => Guid.NewGuid().ToString("N");
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private SqliteConnection Open(string path, bool write = true)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
        }.ToString());
        c.Open();
        return c;
    }

    private ProtectedComicPanelArchive Archive(Func<byte[], byte[], byte[]>? unprotect = null) =>
        new(mode => mode == ProtectedComicPanelOpenMode.CreateForAcceptedPanel || File.Exists(ArchivePath)
                ? Open(ArchivePath) : null,
            FixtureTransform, unprotect ?? FixtureTransform, () => _clock);

    // Reversible inert test transform (not encryption). Windows DPAPI remains untested here.
    private static byte[] FixtureTransform(byte[] data, byte[] identity) =>
        data.Select((value, i) => (byte)(value ^ identity[i % identity.Length] ^ 0x5a)).ToArray();

    private ProtectedComicPanelKey Key(byte[] png) =>
        new(_scope, Hash([5]), Id(), Id(), Id(), null, new(Id(), Hash(png), png.Length, "image/png"));

    [Fact]
    public void Separate_reopened_archive_returns_only_exact_verified_png_and_never_plaintext_storage()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        Assert.Equal(png, Archive().Read(key, () => true, default));
        Assert.Null(Archive().Read(key with { DraftSha256 = Hash([6]) }, () => true, default));
        Assert.Null(Archive().Read(key with { Scope = key.Scope with { ChatId = Id() } }, () => true, default));
        Assert.Null(Archive().Read(key with { Asset = key.Asset with { Sha256 = Hash([8]) } }, () => true, default));
        Assert.Null(Archive().Read(key with { JobId = Id() }, () => true, default));
        Assert.Null(Archive().Read(key, () => false, default));
        using var c = Open(ArchivePath, false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT payload FROM private_comic_panel_pixels;";
        Assert.False(png.AsSpan().SequenceEqual((byte[])cmd.ExecuteScalar()!));
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("wrong-job")]
    [InlineData("wrong-attempt")]
    [InlineData("wrong-panel")]
    [InlineData("wrong-draft")]
    [InlineData("wrong-scope")]
    [InlineData("wrong-reference")]
    [InlineData("owner-retired")]
    [InlineData("old-without-descriptor")]
    [InlineData("corrupt-descriptor")]
    [InlineData("corrupt-payload")]
    [InlineData("expired")]
    [InlineData("deleted")]
    public void Recovery_needs_exact_accepted_identity_and_both_live_protected_parts(string condition)
    {
        byte[] png = Png();
        var key = Key(png) with { Reference = new(_scope.ChatId, Id(), Hash([90])) };
        Assert.True(Archive().TryStage(key, png, () => true, default));
        ProtectedComicPanelAttempt attempt = ProtectedComicPanelAttempt.From(key);
        if (condition == "wrong-job") attempt = attempt with { JobId = Id() };
        if (condition == "wrong-attempt") attempt = attempt with { AttemptId = Id() };
        if (condition == "wrong-panel") attempt = attempt with { PanelId = Id() };
        if (condition == "wrong-draft") attempt = attempt with { DraftSha256 = Hash([91]) };
        if (condition == "wrong-scope") attempt = attempt with { Scope = attempt.Scope with { RevisionId = Id() } };
        if (condition == "wrong-reference") attempt = attempt with { Reference = key.Reference! with { Sha256 = Hash([92]) } };
        if (condition == "old-without-descriptor")
        {
            using var connection = Open(ArchivePath);
            Execute(connection, "DROP TABLE private_comic_panel_recovery;");
            Assert.Equal(png, Archive().Read(key, () => true, default)); // old explicit reads remain compatible
        }
        if (condition == "corrupt-descriptor")
        {
            using var connection = Open(ArchivePath);
            Execute(connection, "UPDATE private_comic_panel_recovery SET descriptor=zeroblob(length(descriptor));");
        }
        if (condition == "corrupt-payload")
        {
            using var connection = Open(ArchivePath);
            Execute(connection, "UPDATE private_comic_panel_pixels SET payload=zeroblob(length(payload));");
        }
        if (condition == "expired") _clock += ProtectedComicPanelArchive.Retention;
        if (condition == "deleted")
            Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(key.Scope.ChatId, default));

        using var recovered = Archive().Recover(attempt, () => condition != "owner-retired", default);
        if (condition != "exact")
        {
            Assert.Null(recovered);
            return;
        }

        Assert.NotNull(recovered);
        Assert.Equal(key.Asset, recovered.Asset);
        Assert.Equal(png, recovered.Payload);
        using var read = Open(ArchivePath, false);
        using var query = read.CreateCommand();
        query.CommandText = "SELECT descriptor FROM private_comic_panel_recovery;";
        Assert.False(JsonSerializer.SerializeToUtf8Bytes(key.Asset).AsSpan().SequenceEqual((byte[])query.ExecuteScalar()!));
        recovered.Dispose();
        Assert.All(recovered.Payload, value => Assert.Equal(0, value));
    }

    [Fact]
    public void Failed_descriptor_insert_rolls_back_pixels_and_retention_without_evicting_an_existing_panel()
    {
        byte[] png = Png();
        var first = Key(png);
        Assert.True(Archive().TryStage(first, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, "CREATE TRIGGER refuse_descriptor BEFORE INSERT ON private_comic_panel_recovery BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        var second = Key(png);
        Assert.False(Archive().TryStage(second, png, () => true, default));
        Assert.Equal(1, Count());
        using var read = Open(ArchivePath, false);
        using var cmd = read.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM private_comic_panel_retention;";
        Assert.Equal(1L, cmd.ExecuteScalar());
        Assert.Null(Archive().Recover(ProtectedComicPanelAttempt.From(second), () => true, default));
        using var firstResult = Archive().Recover(ProtectedComicPanelAttempt.From(first), () => true, default);
        Assert.Equal(png, firstResult?.Payload);
    }

    [Fact]
    public void Recovery_checks_the_same_descriptor_after_unprotecting_the_image()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        int attempts = 0;
        var changed = Archive((bytes, entropy) =>
        {
            if (++attempts == 2)
            {
                using var c = Open(ArchivePath);
                Execute(c, "DELETE FROM private_comic_panel_recovery;");
            }
            return FixtureTransform(bytes, entropy);
        });
        Assert.Null(changed.Recover(ProtectedComicPanelAttempt.From(key), () => true, default));
        Assert.Equal(2, attempts);
        // The original bytes can still satisfy a legacy caller who already has the exact asset.
        Assert.Equal(png, Archive().Read(key, () => true, default));
    }

    [Fact]
    public void Duplicate_receipt_dimensions_and_binding_cannot_replace_or_reuse_an_exact_panel()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        var unrelated = Key(png);
        Assert.False(Archive().TryStage(key, png, () => true, default));
        Assert.False(Archive().TryStage(key with { JobId = unrelated.JobId, AttemptId = unrelated.AttemptId }, png, () => true, default));
        Assert.False(Archive().TryStage(unrelated with { AttemptId = key.AttemptId }, png, () => true, default));
        Assert.False(Archive().TryStage(unrelated with { JobId = key.JobId }, png, () => true, default));
        Assert.False(Archive().TryStage(unrelated with { Asset = key.Asset }, png, () => true, default));
        Assert.False(Archive().TryStage(unrelated with
            { Reference = new(_scope.ChatId, unrelated.Asset.AttachmentId, unrelated.Asset.Sha256) }, png, () => true, default));
        Assert.Equal(png, Archive().Read(key, () => true, default));
        Assert.Equal(1, Count());
    }

    [Theory]
    [InlineData("bad-digest")]
    [InlineData("wrong-type")]
    [InlineData("bad-key")]
    [InlineData("non-png")]
    [InlineData("large-dimensions")]
    [InlineData("too-many-pixels")]
    [InlineData("missing-trailer")]
    [InlineData("wrong-length")]
    public void Malformed_or_unbounded_payload_never_creates_archive(string condition)
    {
        byte[] png = Png();
        if (condition == "non-png") png = [0xff, 0xd8, 0xff, 0xd9];
        if (condition == "missing-trailer") png = png[..^12];
        if (condition == "large-dimensions") BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 8193);
        if (condition == "too-many-pixels")
        {
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 8192);
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 8192);
        }
        var k = Key(png);
        k = condition switch
        {
            "bad-digest" => k with { Asset = k.Asset with { Sha256 = Hash([1]) } },
            "wrong-length" => k with { Asset = k.Asset with { Length = png.Length + 1 } },
            "wrong-type" => k with { Asset = k.Asset with { MediaType = "image/jpeg" } },
            "bad-key" => k with { PanelId = "not-a-canonical-key" },
            _ => k
        };
        Assert.False(Archive().TryStage(k, png, () => true, default));
        Assert.False(File.Exists(ArchivePath));
    }

    [Fact]
    public void Final_ownership_failure_and_SQLite_abort_leave_no_partially_saved_receipt_or_bytes()
    {
        byte[] png = Png();
        var key = Key(png);
        int checks = 0;
        Assert.False(Archive().TryStage(key, png, () => ++checks < 5, default));
        Assert.Equal(5, checks);
        Assert.Null(Archive().Read(key, () => true, default));
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, "CREATE TRIGGER refused BEFORE INSERT ON private_comic_panel_pixels BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        var other = Key(png);
        Assert.False(Archive().TryStage(other, png, () => true, default));
        Assert.Null(Archive().Read(other, () => true, default));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Changed_or_lost_ownership_and_cancellation_during_read_never_yield_unprotected_bytes()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        bool current = true;
        Assert.Null(Archive((data, binding) =>
        {
            current = false;
            return FixtureTransform(data, binding);
        }).Read(key, () => current, default));
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Archive((data, binding) =>
        {
            stop.Cancel();
            return FixtureTransform(data, binding);
        }).Read(key, () => true, stop.Token));
        using (var c = Open(ArchivePath)) Execute(c, "UPDATE private_comic_panel_pixels SET payload=zeroblob(length(payload));");
        Assert.Null(Archive().Read(key, () => true, default));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("job")]
    [InlineData("attempt")]
    [InlineData("attachment")]
    [InlineData("panel")]
    [InlineData("mutated-protector-input")]
    public void Replacing_the_backing_during_unprotect_refuses_the_original_even_if_its_PNG_hash_was_valid(string field)
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        var read = Archive((data, entropy) =>
        {
            byte[] original = FixtureTransform(data, entropy);
            using var c = Open(ArchivePath);
            using var command = c.CreateCommand();
            command.CommandText = field switch
            {
                "job" => "UPDATE private_comic_panel_pixels SET job=$replacement;",
                "attempt" => "UPDATE private_comic_panel_pixels SET attempt=$replacement;",
                "attachment" => "UPDATE private_comic_panel_pixels SET attachment=$replacement;",
                "panel" => "UPDATE private_comic_panel_pixels SET panel=$replacement;",
                _ => "UPDATE private_comic_panel_pixels SET payload=zeroblob(length(payload));"
            };
            command.Parameters.AddWithValue("$replacement", Id());
            Assert.Equal(1, command.ExecuteNonQuery());
            if (field == "mutated-protector-input") Array.Clear(data);
            return original;
        });
        Assert.Null(read.Read(key, () => true, default));
        Assert.Equal(1, Count()); // Reference change is a refusal, not authority to delete.
    }

    [Fact]
    public void Identical_retained_bytes_remain_readable_after_a_non_divergent_rewrite()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        var read = Archive((data, entropy) =>
        {
            using var c = Open(ArchivePath);
            Execute(c, "UPDATE private_comic_panel_pixels SET payload=payload;");
            return FixtureTransform(data, entropy);
        });
        Assert.Equal(png, read.Read(key, () => true, default));
    }

    [Fact]
    public void The_exact_saved_accepted_journal_can_stage_a_panel_but_cannot_complete_or_disclose_it_after_replacement()
    {
        byte[] png = Png();
        string revision = Id();
        var scope = new ComicPanelScope(Id(), revision, revision);
        var draft = new ComicStoryDraft("Railway", "The light returns.", "The same lighthouse.",
            [new ComicStoryPanel(1, "The light returns.", "Lighthouse on the coast.")]);
        using var history = Open(JournalPath);
        Execute(history, "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);");
        ComicPanelJournal.EnsureSchema(history);
        void Persist(string id, bool incognito = false)
        {
            using var write = history.CreateCommand();
            write.CommandText = "INSERT OR REPLACE INTO conversations(id,document_json) VALUES($id,$doc);";
            write.Parameters.AddWithValue("$id", scope.ChatId);
            write.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(new
            {
                Id = scope.ChatId, IsIncognito = incognito,
                Messages = new[]{new { Role = "assistant", MessageId = id,
                    CharacterReferenceAction = "story-comic-draft", CharacterReferenceOwnerId = scope.ChatId, ComicStory = draft }}
            }));
            write.ExecuteNonQuery();
        }
        Persist(revision);
        var snapshot = ComicPanelJournal.Open(history, scope, draft, null, true)!;
        var panel = snapshot.Items[0];
        var submit = new ComicPanelState(ComicPanelPhase.Submitting, Id());
        var accepted = submit with { Phase = ComicPanelPhase.Accepted, JobId = Id() };
        Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel.Panel, panel.State, submit));
        Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel.Panel, submit, accepted));
        var key = new ProtectedComicPanelKey(scope, snapshot.DraftSha256, panel.Panel.PanelId,
            accepted.AttemptId!, accepted.JobId!, null, new(Id(), Hash(png), png.Length, "image/png"));
        bool Owns() => ComicPanelJournal.Open(history, scope, draft, null, false) is { } current
            && current.DraftSha256 == key.DraftSha256 && current.Items.Single() == new ComicPanelItem(panel.Panel, accepted);
        Assert.True(Archive().TryStage(key, png, Owns, default));
        Assert.Equal(accepted, ComicPanelJournal.Open(history, scope, draft, null, false)!.Items.Single().State);
        Assert.False(ComicPanelJournal.Commit(history, scope, draft, null, panel.Panel, accepted,
            accepted with { Asset = key.Asset, Phase = ComicPanelPhase.Completed }));
        Assert.Equal(png, Archive().Read(key, Owns, default));
        bool OwnsReopenedAttempt()
        {
            using var reopened = Open(JournalPath);
            return ComicPanelJournal.Open(reopened, scope, draft, null, false) is { } current
                && current.DraftSha256 == key.DraftSha256
                && current.Items.Single() == new ComicPanelItem(panel.Panel, accepted);
        }
        using (var recovered = Archive().Recover(ProtectedComicPanelAttempt.From(key), OwnsReopenedAttempt, default))
        {
            Assert.NotNull(recovered);
            Assert.Equal(key.Asset, recovered.Asset);
            Assert.Equal(png, recovered.Payload);
        }
        Persist(Id());
        Assert.Null(Archive().Read(key, Owns, default));
        Assert.Null(Archive().Recover(ProtectedComicPanelAttempt.From(key), OwnsReopenedAttempt, default));
        Persist(revision, incognito: true);
        Assert.Null(Archive().Read(key, Owns, default));
        Persist(revision);
        Execute(history, """UPDATE conversations SET document_json=json_set(document_json,'$.isIncognito',json('true'));""");
        Assert.Null(Archive().Read(key, Owns, default));
        Assert.Equal(1, Count()); // Retention and old-database restore remain unimplemented; no destructive guess.
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("known-unconfirmed")]
    [InlineData("unknown-unconfirmed")]
    [InlineData("different-job")]
    [InlineData("different-attempt")]
    [InlineData("different-panel")]
    [InlineData("terminal")]
    [InlineData("retires-during-decrypt")]
    public void Staged_bytes_recover_only_from_a_current_exact_known_job_after_reopen(string condition)
    {
        byte[] png = Png();
        string revision = Id();
        var scope = new ComicPanelScope(Id(), revision, revision);
        var draft = new ComicStoryDraft("Railway", "The light returns.", "The same lighthouse.",
            [new ComicStoryPanel(1, "The light returns.", "Lighthouse on the coast.")]);
        ComicPanelPlan panel;
        ComicPanelState state;
        ProtectedComicPanelAttempt original;
        var asset = new ComicPanelAsset(Id(), Hash(png), png.Length, "image/png");
        bool unknown = condition == "unknown-unconfirmed";
        using (var history = Open(JournalPath))
        {
            Execute(history, "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);");
            ComicPanelJournal.EnsureSchema(history);
            using var write = history.CreateCommand();
            write.CommandText = "INSERT INTO conversations(id,document_json) VALUES($id,$doc);";
            write.Parameters.AddWithValue("$id", scope.ChatId);
            write.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(new
            {
                Id = scope.ChatId, IsIncognito = false,
                Messages = new[]{new { Role = "assistant", MessageId = revision,
                    CharacterReferenceAction = "story-comic-draft", CharacterReferenceOwnerId = scope.ChatId, ComicStory = draft }}
            }));
            write.ExecuteNonQuery();
            var initial = ComicPanelJournal.Open(history, scope, draft, null, true)!;
            panel = initial.Items.Single().Panel;
            var submit = new ComicPanelState(ComicPanelPhase.Submitting, Id());
            Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel, initial.Items.Single().State, submit));
            if (unknown)
            {
                state = submit with { Phase = ComicPanelPhase.Unconfirmed };
                Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel, submit, state));
                original = new(scope, initial.DraftSha256, panel.PanelId, state.AttemptId!, Id(), null);
            }
            else
            {
                var accepted = submit with { Phase = ComicPanelPhase.Accepted, JobId = Id() };
                Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel, submit, accepted));
                original = Assert.IsType<ProtectedComicPanelAttempt>(
                    ComicPanelJournal.BindProtectedAttempt(history, scope, draft, null, panel, accepted, recoverKnownJob: false));
                var key = new ProtectedComicPanelKey(scope, original.DraftSha256, panel.PanelId, original.AttemptId,
                    original.JobId, null, asset);
                Assert.True(Archive().TryStage(key, png, () =>
                    ComicPanelJournal.BindProtectedAttempt(history, scope, draft, null, panel, accepted, recoverKnownJob: false) == original,
                    default));

                state = accepted;
                if (condition != "accepted")
                {
                    state = state with { Phase = condition == "terminal" ? ComicPanelPhase.Cancelled : ComicPanelPhase.Unconfirmed };
                    Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, panel, accepted, state));
                    Assert.Null(ComicPanelJournal.BindProtectedAttempt(history, scope, draft, null, panel, accepted, recoverKnownJob: true));
                    Assert.Null(ComicPanelJournal.BindProtectedAttempt(history, scope, draft, null, panel, state, recoverKnownJob: false));
                }
            }
        }

        ComicPanelPlan presentedPanel = condition == "different-panel" ? panel with { PanelId = Id() } : panel;
        ComicPanelState presented = condition switch
        {
            "different-job" => state with { JobId = Id() },
            "different-attempt" => state with { AttemptId = Id() },
            _ => state
        };
        ProtectedComicPanelAttempt? Bind()
        {
            using var reopened = Open(JournalPath);
            return ComicPanelJournal.BindProtectedAttempt(reopened, scope, draft, null, presentedPanel, presented, recoverKnownJob: true);
        }
        var attempt = Bind();
        if (condition is "accepted" or "known-unconfirmed" or "retires-during-decrypt")
        {
            Assert.Equal(original, attempt);
            var archive = Archive((data, entropy) =>
            {
                if (condition == "retires-during-decrypt")
                {
                    using var reopened = Open(JournalPath);
                    Assert.True(ComicPanelJournal.Commit(reopened, scope, draft, null, panel, state,
                        state with { Phase = ComicPanelPhase.Cancelled }));
                }
                return FixtureTransform(data, entropy);
            });
            using var recovered = archive.Recover(attempt!, () => Bind() == attempt, default);
            if (condition == "retires-during-decrypt")
                Assert.Null(recovered);
            else
            {
                Assert.Equal(asset, recovered?.Asset);
                Assert.Equal(png, recovered?.Payload);
                using var reopened = Open(JournalPath);
                Assert.Equal(state, ComicPanelJournal.Open(reopened, scope, draft, null, false)!.Items.Single().State);
            }
            Assert.Equal(1, Count());
        }
        else
        {
            Assert.Null(attempt);
            Assert.Equal(!unknown, File.Exists(ArchivePath));
        }
    }

    [Fact]
    public void Existing_staged_png_migrates_without_becoming_adopted_until_the_exact_request()
    {
        byte[] png = Png();
        var key = Key(png);
        var attempt = ProtectedComicPanelAttempt.From(key);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        // Recreate a pre-adoption archive. Its existing protected payload remains valid.
        using (var c = Open(ArchivePath))
            Execute(c, "DROP TABLE private_comic_panel_adoption;");
        Assert.Null(Archive().RecoverAdoptedPrivate(attempt, () => true, default));
        Assert.Equal(0, AdoptionCount());
        using (var staged = Archive().Recover(attempt, () => true, default))
            Assert.Equal(png, staged?.Payload);

        Assert.True(Archive().TryAdoptPrivate(attempt, () => true, default));
        _clock += TimeSpan.FromDays(2);
        Assert.True(Archive().TryAdoptPrivate(attempt, () => true, default));
        Assert.Equal(1, AdoptionCount());
        Assert.Equal(1, Count());
        using (var adopted = Archive().RecoverAdoptedPrivate(attempt, () => true, default))
        {
            Assert.Equal(key.Asset, adopted?.Asset);
            Assert.Equal(png, adopted?.Payload);
        }
        Assert.Null(Archive().RecoverAdoptedPrivate(attempt with { JobId = Id() }, () => true, default));
        Assert.Null(Archive().RecoverAdoptedPrivate(attempt, () => false, default));
        _clock += TimeSpan.FromDays(5);
        Assert.False(Archive().TryAdoptPrivate(attempt, () => true, default));
        Assert.Null(Archive().RecoverAdoptedPrivate(attempt, () => true, default));
        Assert.Equal(1, Archive().ExpireChatCiphertext(key.Scope.ChatId, default));
        Assert.Equal(0, AdoptionCount());
        Assert.Equal(1, Count()); // no deletion or replacement of the prior identity
    }

    [Theory]
    [InlineData("replace ciphertext")]
    [InlineData("replace descriptor")]
    [InlineData("lose owner")]
    [InlineData("insert aborts")]
    public void Adoption_does_not_commit_a_marker_when_the_final_storage_or_ownership_check_fails(string change)
    {
        byte[] png = Png();
        var key = Key(png);
        var attempt = ProtectedComicPanelAttempt.From(key);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        if (change == "insert aborts")
        {
            using var c = Open(ArchivePath);
            Execute(c, "CREATE TRIGGER refused BEFORE INSERT ON private_comic_panel_adoption BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        }

        bool owner = true;
        int reads = 0;
        var archive = Archive((data, entropy) =>
        {
            if (++reads == 2)
            {
                if (change == "lose owner") owner = false;
                string? statement = change switch
                {
                    "replace ciphertext" => "UPDATE private_comic_panel_pixels SET payload=zeroblob(length(payload));",
                    "replace descriptor" => "UPDATE private_comic_panel_recovery SET descriptor=zeroblob(length(descriptor));",
                    _ => null
                };
                if (statement is not null)
                {
                    using var c = Open(ArchivePath);
                    Execute(c, statement);
                }
            }
            return FixtureTransform(data, entropy);
        });
        Assert.False(archive.TryAdoptPrivate(attempt, () => owner, default));
        Assert.Equal(0, AdoptionCount());
        Assert.Equal(1, Count());
        Assert.Null(Archive().RecoverAdoptedPrivate(attempt, () => true, default));
    }

    [Fact]
    public void Ownership_retirement_after_the_SQL_insert_rolls_back_the_adoption()
    {
        byte[] png = Png();
        var key = Key(png);
        var attempt = ProtectedComicPanelAttempt.From(key);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, """
                CREATE TRIGGER retire_adoption AFTER INSERT ON private_comic_panel_adoption
                BEGIN SELECT fixture_retire(); END;
                """);

        bool owner = true;
        var archive = new ProtectedComicPanelArchive(_ =>
        {
            var c = Open(ArchivePath);
            c.CreateFunction("fixture_retire", () =>
            {
                owner = false;
                return 0;
            });
            return c;
        }, FixtureTransform, FixtureTransform, () => _clock);
        Assert.False(archive.TryAdoptPrivate(attempt, () => owner, default));
        Assert.False(owner); // the insert ran, then its transaction rolled back
        Assert.Equal(0, AdoptionCount());
        Assert.Equal(1, Count());
        using var stage = Archive().Recover(attempt, () => true, default);
        Assert.Equal(png, stage?.Payload);
    }

    [Fact]
    public void A_same_transaction_backing_change_cannot_be_committed_with_its_old_adoption_receipt()
    {
        byte[] png = Png();
        var key = Key(png);
        var attempt = ProtectedComicPanelAttempt.From(key);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, """
                CREATE TRIGGER change_backing AFTER INSERT ON private_comic_panel_adoption
                BEGIN UPDATE private_comic_panel_pixels SET payload=zeroblob(length(payload)) WHERE binding=NEW.binding; END;
                """);

        Assert.False(Archive().TryAdoptPrivate(attempt, () => true, default));
        Assert.Equal(0, AdoptionCount());
        using var stage = Archive().Recover(attempt, () => true, default);
        Assert.Equal(png, stage?.Payload); // the trigger's backing mutation rolled back too
    }

    [Fact]
    public void Conflicting_receipt_is_not_rewritten_and_delete_invalidates_only_its_chat()
    {
        byte[] png = Png();
        var first = Key(png);
        var second = Key(png) with { Scope = _scope with { ChatId = Id() } };
        var firstAttempt = ProtectedComicPanelAttempt.From(first);
        var secondAttempt = ProtectedComicPanelAttempt.From(second);
        Assert.True(Archive().TryStage(first, png, () => true, default));
        Assert.True(Archive().TryStage(second, png, () => true, default));
        Assert.True(Archive().TryAdoptPrivate(firstAttempt, () => true, default));
        Assert.True(Archive().TryAdoptPrivate(secondAttempt, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, """
                UPDATE private_comic_panel_adoption SET descriptor_sha256=zeroblob(32) WHERE binding=(
                    SELECT binding FROM private_comic_panel_pixels ORDER BY rowid LIMIT 1);
                """);
        Assert.False(Archive().TryAdoptPrivate(firstAttempt, () => true, default));
        Assert.Null(Archive().RecoverAdoptedPrivate(firstAttempt, () => true, default));
        using (var stillAdopted = Archive().RecoverAdoptedPrivate(secondAttempt, () => true, default))
            Assert.Equal(png, stillAdopted?.Payload);
        Assert.Equal(2, AdoptionCount());
        Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(first.Scope.ChatId, default));
        Assert.Equal(1, AdoptionCount());
        Assert.False(Archive().TryAdoptPrivate(firstAttempt, () => true, default));
    }

    private int AdoptionCount()
    {
        using var c = Open(ArchivePath, write: false);
        using var command = c.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM private_comic_panel_adoption;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Theory]
    [InlineData("accepted", true, true)]
    [InlineData("known unconfirmed", true, true)]
    [InlineData("not adopted", false, true)]
    [InlineData("another panel", false, false)]
    [InlineData("no journal", false, false)]
    [InlineData("private history", false, false)]
    [InlineData("wrong marker", false, false)]
    [InlineData("lost visit", false, false)]
    [InlineData("terminal", false, false)]
    [InlineData("retires during decrypt", false, true)]
    public void Read_only_history_proves_the_exact_adopted_panel_without_altering_history_or_returning_bytes(
        string scenario, bool verified, bool opensArchive)
    {
        byte[] png = Png();
        string revision = Id();
        var scope = new ComicPanelScope(Id(), revision, revision);
        var draft = new ComicStoryDraft("Railway", "The light returns.", "The same lighthouse.",
            [new(1, "The light returns.", "Lighthouse on the coast."), new(2, "All clear.", "Ship reaches port.")]);
        ComicPanelItem first = null!;
        void Persist(SqliteConnection writer, string marker, bool incognito = false)
        {
            using var command = writer.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO conversations(id,document_json) VALUES($id,$doc);";
            command.Parameters.AddWithValue("$id", scope.ChatId);
            command.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(new
            {
                Id = scope.ChatId, IsIncognito = incognito,
                Messages = new[]{new { Role = "assistant", MessageId = marker,
                    CharacterReferenceAction = "story-comic-draft", CharacterReferenceOwnerId = scope.ChatId, ComicStory = draft }}
            }));
            command.ExecuteNonQuery();
        }
        using (var history = Open(JournalPath))
        {
            Execute(history, "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);");
            Persist(history, revision);
            if (scenario != "no journal")
            {
                ComicPanelJournal.EnsureSchema(history);
                var snapshot = ComicPanelJournal.Open(history, scope, draft, null, true)!;
                first = snapshot.Items[0];
                var submit = new ComicPanelState(ComicPanelPhase.Submitting, Id());
                var accepted = submit with { Phase = ComicPanelPhase.Accepted, JobId = Id() };
                Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, first.Panel, first.State, submit));
                Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, first.Panel, submit, accepted));
                var key = new ProtectedComicPanelKey(scope, snapshot.DraftSha256, first.Panel.PanelId,
                    accepted.AttemptId!, accepted.JobId!, null, new(Id(), Hash(png), png.Length, "image/png"));
                Assert.True(Archive().TryStage(key, png, () => true, default));
                if (scenario != "not adopted")
                    Assert.True(Archive().TryAdoptPrivate(ProtectedComicPanelAttempt.From(key), () => true, default));
                if (scenario is "known unconfirmed" or "terminal")
                {
                    var next = accepted with { Phase = scenario == "terminal" ? ComicPanelPhase.Cancelled : ComicPanelPhase.Unconfirmed };
                    Assert.True(ComicPanelJournal.Commit(history, scope, draft, null, first.Panel, accepted, next));
                }
                if (scenario == "private history") Persist(history, revision, incognito: true);
                if (scenario == "wrong marker") Persist(history, Id());
            }
        }

        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(JournalPath)));
        byte[]? lastPixels = null;
        int reads = 0, archiveOpens = 0;
        var archive = Archive((data, entropy) =>
        {
            byte[] decoded = FixtureTransform(data, entropy);
            if (++reads == 2)
            {
                lastPixels = decoded;
                if (scenario == "retires during decrypt")
                {
                    using var writer = Open(JournalPath);
                    Persist(writer, Id());
                }
            }
            return decoded;
        });
        using (var history = Open(JournalPath, write: false))
        {
            Assert.Equal(verified, ComicPanelJournal.VerifyAdoptedPrivate(history, scope, draft, null,
                scenario == "another panel" ? 2 : 1, () => { archiveOpens++; return archive; },
                () => scenario != "lost visit", default));
        }
        Assert.Equal(opensArchive ? 1 : 0, archiveOpens);
        if (lastPixels is not null) Assert.All(lastPixels, pixel => Assert.Equal(0, pixel));
        string after = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(JournalPath)));
        Assert.Equal(scenario != "retires during decrypt", before == after);
    }

    [Theory]
    [InlineData("accepted", true, true)]
    [InlineData("known unconfirmed", true, true)]
    [InlineData("missing staged payload", false, true)]
    [InlineData("wrong durable job", false, false)]
    [InlineData("newer marker during decrypt", false, true)]
    [InlineData("replaced pin", false, false)]
    [InlineData("pin cleared", false, false)]
    [InlineData("pin replaced during decrypt", false, true)]
    [InlineData("pin replaced after adoption", true, true)]
    [InlineData("deleted", false, false)]
    [InlineData("lost visit", false, false)]
    public void Read_only_saved_attempt_can_adopt_only_its_exact_staged_private_payload(
        string scenario, bool adopted, bool opensArchive)
    {
        byte[] png = Png();
        string revision = Id();
        var scope = new ComicPanelScope(Id(), revision, revision);
        var draft = new ComicStoryDraft("Railway", "The light returns.", "The same lighthouse.",
            [new(1, "The light returns.", "Lighthouse on the coast.")]);
        var reference = new ComicPanelReference(scope.ChatId, Id(), Hash("reference"u8.ToArray()));
        void Persist(SqliteConnection writer, string marker, ComicPanelReference pin, bool clear = false)
        {
            using var command = writer.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO conversations(id,document_json) VALUES($id,$doc);";
            command.Parameters.AddWithValue("$id", scope.ChatId);
            command.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(new
            {
                Id = scope.ChatId, IsIncognito = false,
                Messages = new object[]
                {
                    new { Role = "user", MessageId = Id(), CharacterReferenceAction = clear ? "clear" : "pin",
                        CharacterReferenceOwnerId = scope.ChatId, CharacterReferenceDigest = pin.Sha256,
                        Attachments = new[] { new { Id = pin.AttachmentId } } },
                    new { Role = "assistant", MessageId = marker, CharacterReferenceAction = "story-comic-draft",
                        CharacterReferenceOwnerId = scope.ChatId, CharacterStoryLifecycleParentId = reference.AttachmentId,
                        CharacterReferenceDigest = reference.Sha256, ComicStory = draft }
                }
            }));
            command.ExecuteNonQuery();
        }

        ComicPanelPlan panel;
        ComicPanelState state;
        ProtectedComicPanelAttempt expected;
        using (var history = Open(JournalPath))
        {
            Execute(history, "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);");
            Persist(history, revision, reference);
            ComicPanelJournal.EnsureSchema(history);
            var snapshot = ComicPanelJournal.Open(history, scope, draft, reference, true)!;
            var item = snapshot.Items[0];
            panel = item.Panel;
            var submit = new ComicPanelState(ComicPanelPhase.Submitting, Id(), Reference: reference);
            state = submit with { Phase = ComicPanelPhase.Accepted, JobId = Id() };
            Assert.True(ComicPanelJournal.Commit(history, scope, draft, reference, panel, item.State, submit));
            Assert.True(ComicPanelJournal.Commit(history, scope, draft, reference, panel, submit, state));
            var key = new ProtectedComicPanelKey(scope, snapshot.DraftSha256, panel.PanelId, state.AttemptId!, state.JobId!,
                reference, new(Id(), Hash(png), png.Length, "image/png"));
            if (scenario != "missing staged payload") Assert.True(Archive().TryStage(key, png, () => true, default));
            expected = ProtectedComicPanelAttempt.From(key);
            if (scenario == "known unconfirmed")
            {
                var unconfirmed = state with { Phase = ComicPanelPhase.Unconfirmed };
                Assert.True(ComicPanelJournal.Commit(history, scope, draft, reference, panel, state, unconfirmed));
                state = unconfirmed;
            }
            if (scenario == "wrong durable job") expected = expected with { JobId = Id() };
            if (scenario == "replaced pin") Persist(history, revision, reference with { AttachmentId = Id() });
            if (scenario == "pin cleared") Persist(history, revision, reference, clear: true);
            if (scenario == "deleted") Execute(history, "DELETE FROM conversations;");
        }

        int unprotectCalls = 0, archiveOpens = 0;
        byte[]? pixels = null;
        var archive = Archive((data, entropy) =>
        {
            var decoded = FixtureTransform(data, entropy);
            if (++unprotectCalls == 2)
            {
                pixels = decoded;
                if (scenario == "newer marker during decrypt")
                {
                    using var writer = Open(JournalPath);
                    Persist(writer, Id(), reference);
                }
                if (scenario == "pin replaced during decrypt")
                {
                    using var writer = Open(JournalPath);
                    Persist(writer, revision, reference with { AttachmentId = Id() });
                }
            }
            return decoded;
        });
        byte[] historyBefore = File.ReadAllBytes(JournalPath);
        using (var history = Open(JournalPath, write: false))
        {
            Assert.Equal(adopted, ComicPanelJournal.TryAdoptStagedPrivate(history, scope, draft, reference, panel, state,
                expected, () => { archiveOpens++; return archive; }, () => scenario != "lost visit", default));
            if (adopted)
            {
                Assert.Equal(state, ComicPanelJournal.Open(history, scope, draft, reference, false)!.Items.Single().State);
                Assert.True(ComicPanelJournal.VerifyAdoptedPrivate(history, scope, draft, reference, 1, () => Archive(), () => true, default));
                if (scenario == "pin replaced after adoption")
                {
                    using var writer = Open(JournalPath);
                    Persist(writer, revision, reference with { AttachmentId = Id() });
                    Assert.False(ComicPanelJournal.VerifyAdoptedPrivate(history, scope, draft, reference, 1,
                        () => throw new InvalidOperationException("A replaced durable pin must not open the archive"), () => true, default));
                }
            }
        }
        Assert.Equal(opensArchive ? 1 : 0, archiveOpens);
        if (pixels is not null) Assert.All(pixels, pixel => Assert.Equal(0, pixel));
        Assert.Equal(scenario is not ("newer marker during decrypt" or "pin replaced during decrypt" or "pin replaced after adoption"), historyBefore.AsSpan().SequenceEqual(File.ReadAllBytes(JournalPath)));
        Assert.Equal(adopted ? 1 : 0, File.Exists(ArchivePath) ? AdoptionCount() : 0);
    }

    [Fact]
    public void The_archive_refuses_capacity_without_evicting_recoverable_receipts()
    {
        byte[] png = Png();
        var archive = Archive();
        var first = Key(png);
        Assert.True(archive.TryStage(first, png, () => true, default));
        for (int i = 1; i < 256; i++)
            Assert.True(archive.TryStage(Key(png), png, () => true, default));
        var overflow = Key(png);
        Assert.False(archive.TryStage(overflow, png, () => true, default));
        Assert.Null(archive.Read(overflow, () => true, default));
        Assert.Equal(256, Count());
        Assert.Equal(png, archive.Read(first, () => true, default));
    }

    [Fact]
    public void Deleting_an_unrelated_chat_never_creates_a_missing_archive()
    {
        Assert.Equal(ProtectedComicPanelDeletion.Invalid, Archive().InvalidateDeletedChat("other path", default));
        Assert.Equal(ProtectedComicPanelDeletion.Absent, Archive().InvalidateDeletedChat(Id(), default));
        Assert.Equal(0, Archive().ExpireChatCiphertext(Id(), default));
        Assert.False(File.Exists(ArchivePath));
    }

    [Fact]
    public void Durable_chat_tombstone_retires_bytes_and_refuses_a_later_restored_proof()
    {
        byte[] png = Png();
        var key = Key(png);
        var other = Key(png);
        other = other with { Scope = other.Scope with { ChatId = Id() } };
        Assert.True(Archive().TryStage(key, png, () => true, default));
        Assert.True(Archive().TryStage(other, png, () => true, default));
        Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(_scope.ChatId, default));
        Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(_scope.ChatId, default));
        Assert.Null(Archive().Read(key, () => true, default));
        Assert.False(Archive().TryStage(key, png, () => true, default));
        Assert.False(Archive().TryStage(Key(png), png, () => true, default));
        Assert.Equal(png, Archive().Read(other, () => true, default));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Deletion_after_the_accepted_panel_was_read_but_before_release_refuses_plaintext()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        var read = Archive((data, entropy) =>
        {
            Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(_scope.ChatId, default));
            return FixtureTransform(data, entropy);
        });
        Assert.Null(read.Read(key, () => true, default));
        Assert.Equal(0, Count());
    }

    [Fact]
    public void Failed_exact_delete_rolls_back_both_tombstone_and_ciphertext()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, "CREATE TRIGGER refused BEFORE DELETE ON private_comic_panel_pixels BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        Assert.Equal(ProtectedComicPanelDeletion.Unavailable, Archive().InvalidateDeletedChat(_scope.ChatId, default));
        Assert.Equal(png, Archive().Read(key, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, "DROP TRIGGER refused;");
        Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(_scope.ChatId, default));
        Assert.Null(Archive().Read(key, () => true, default));
    }

    [Fact]
    public void Bounded_tombstones_seal_instead_of_eviction_that_could_revive_deleted_chats()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath))
            Execute(c, """
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<1024)
                INSERT INTO private_comic_deleted_chats(chat) SELECT printf('%032x',i) FROM seq;
                """);
        // Saturation is conservative for other chats, not an eviction of a prior denial.
        Assert.Equal(ProtectedComicPanelDeletion.Invalidated, Archive().InvalidateDeletedChat(Id(), default));
        Assert.Null(Archive().Read(key, () => true, default));
        Assert.False(Archive().TryStage(Key(png), png, () => true, default));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Expiry_is_owner_bounded_and_sticky_across_clock_rollback_without_reusing_identity()
    {
        byte[] png = Png();
        var archive = Archive();
        var original = _clock;
        var first = Key(png);
        Assert.True(archive.TryStage(first, png, () => true, default));
        for (int i = 0; i < 16; i++)
            Assert.True(archive.TryStage(Key(png), png, () => true, default));
        var other = Key(png);
        other = other with { Scope = other.Scope with { ChatId = Id() } };
        Assert.True(archive.TryStage(other, png, () => true, default));
        _clock += ProtectedComicPanelArchive.Retention;
        Assert.Null(archive.Read(first, () => true, default)); // Exact boundary.
        _clock = original;
        Assert.Null(Archive().Read(first, () => true, default));
        Assert.Equal(16, Archive().ExpireChatCiphertext(_scope.ChatId, default));
        Assert.Equal(2, CountPayloads());
        Assert.Equal(1, Archive().ExpireChatCiphertext(_scope.ChatId, default));
        Assert.Equal(1, CountPayloads()); // Other chat's ciphertext was not swept.
        Assert.Equal(18, Count());
        Assert.False(Archive().TryStage(first, png, () => true, default));
        Assert.Equal(1, Archive().ExpireChatCiphertext(other.Scope.ChatId, default));
        Assert.Equal(0, CountPayloads());
    }

    [Fact]
    public void Tampering_with_retention_or_an_unaged_legacy_row_cannot_extend_access()
    {
        byte[] png = Png();
        var key = Key(png);
        Assert.True(Archive().TryStage(key, png, () => true, default));
        using (var c = Open(ArchivePath)) Execute(c, "UPDATE private_comic_panel_retention SET expires_ticks=expires_ticks+1024;");
        Assert.Null(Archive().Read(key, () => true, default));
        using (var c = Open(ArchivePath)) Execute(c, "DELETE FROM private_comic_panel_retention;");
        Assert.Null(Archive().Read(key, () => true, default));
        Assert.Equal(1, Archive().ExpireChatCiphertext(_scope.ChatId, default));
        Assert.Equal(0, CountPayloads());
        Assert.False(Archive().TryStage(key, png, () => true, default));
    }

    private int CountPayloads()
    {
        using var c = Open(ArchivePath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM private_comic_panel_pixels WHERE length(payload)>0;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public void Production_archive_path_and_owner_gate_remain_separate_from_backup_and_activation()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string directory = Path.Combine(root.FullName, "src", "PaRuX.App", "Services");
        string device = File.ReadAllText(Path.Combine(directory, "ProtectedComicPanelArchive.Device.cs"));
        string seam = File.ReadAllText(Path.Combine(directory, "ChatSession.ComicPanelJournal.cs"));
        string backup = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "BackupService.cs"));
        Assert.Contains("Path.Combine(local, \"PaRuX.Private\", \"comic-panels-v1\"", device);
        Assert.Contains("DataProtectionScope.CurrentUser", device);
        Assert.Contains("Under(archive, desktop)", device);
        Assert.DoesNotContain("comic-panels-v1", backup);
        Assert.DoesNotContain("ProtectedComicPanelArchive", backup);
        Assert.Contains("ConversationRevision != visit", seam);
        Assert.Contains("ComicPanelJournal.BindProtectedAttempt(history, scope, draft, reference, panel, state, recoverKnownJob)", seam);
        Assert.Contains("panel, state, visit, recoverKnownJob: true, out var current", seam);
        Assert.Contains("panel, accepted, visit, recoverKnownJob: false, out var current", seam);
        string journal = File.ReadAllText(Path.Combine(directory, "ComicPanelJournal.cs"));
        Assert.Contains("Open(connection, scope, draft, reference, initialize: false)", journal);
        Assert.Contains("item.Panel == panel && item.State == state", journal);
        Assert.Contains("ForCurrentDevice().Recover(attempt", seam);
        Assert.Contains("current == attempt, ct", seam);
        Assert.DoesNotContain("CreateAsync(", seam);
        Assert.DoesNotContain("RunAsync(", seam);
    }

    [Fact]
    public void The_production_diagnostic_uses_only_read_only_history_and_returns_no_attachment()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string directory = Path.Combine(root.FullName, "src", "PaRuX.App", "Services");
        string session = File.ReadAllText(Path.Combine(directory, "ChatSession.ComicPanelJournal.cs"));
        int adopt = session.IndexOf("private bool TryAdoptStagedComicPanel", StringComparison.Ordinal);
        int adoptionEnd = session.IndexOf("// Local diagnostic seam.", StringComparison.Ordinal);
        Assert.True(adopt >= 0 && adoptionEnd > adopt);
        string adoption = session[adopt..adoptionEnd];
        Assert.Contains("owner.IsIncognito", adoption);
        Assert.Contains("visit == ConversationRevision", adoption);
        Assert.Contains("ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))", adoption);
        Assert.Contains("HistoryStore.OpenHistoryInspection()", adoption);
        Assert.Contains("ComicPanelJournal.TryAdoptStagedPrivate", adoption);
        Assert.DoesNotContain("Publish", adoption);
        Assert.DoesNotContain("Commit(", adoption);
        Assert.DoesNotContain("CreateAsync", adoption);
        int a = session.IndexOf("internal bool VerifyAdoptedComicPanel", StringComparison.Ordinal);
        Assert.True(a >= 0);
        int b = session.IndexOf("// Dormant deletion prerequisite.", a, StringComparison.Ordinal);
        Assert.True(b > a);
        var diagnostic = session[a..b];
        Assert.Contains("!ReferenceEquals(owner, Conversation)", diagnostic);
        Assert.Contains("owner.IsIncognito", diagnostic);
        Assert.Contains("ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))", diagnostic);
        Assert.Contains("visit == ConversationRevision", diagnostic);
        Assert.Contains("HistoryStore.OpenHistoryInspection()", diagnostic);
        Assert.Contains("ComicPanelJournal.VerifyAdoptedPrivate", diagnostic);
        Assert.DoesNotContain("AttachmentId", diagnostic);
        Assert.DoesNotContain("CreateAsync", diagnostic);
        Assert.DoesNotContain("Commit(", diagnostic);
        string history = File.ReadAllText(Path.Combine(directory, "HistoryStore.cs"));
        int open = history.IndexOf("internal static SqliteConnection OpenHistoryInspection()", StringComparison.Ordinal);
        Assert.True(open >= 0);
        int next = history.IndexOf("internal static NamedStoryboardCheckpoint?", open, StringComparison.Ordinal);
        Assert.True(next > open);
        var readonlyOpen = history[open..next];
        Assert.Contains("OpenHistoryInspection() => OpenExistingHistory(SqliteOpenMode.ReadOnly)", readonlyOpen);
        Assert.Contains("DataSource = AppPaths.DatabaseFile, Mode = mode", readonlyOpen);
        Assert.DoesNotContain("EnsureSchema", readonlyOpen);
        Assert.DoesNotContain("CreateDailyBackup", readonlyOpen);
    }

    private int Count()
    {
        using var c = Open(ArchivePath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM private_comic_panel_pixels;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void Execute(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _root.Delete(recursive: true);
}
