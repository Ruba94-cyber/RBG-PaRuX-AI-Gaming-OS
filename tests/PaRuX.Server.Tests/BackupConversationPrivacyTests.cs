using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupConversationPrivacyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-backup-retained-");
    private string Source => Path.Combine(_root.FullName, "source.db");
    private string Stage => Path.Combine(_root.FullName, "stage #1 %.db");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transferable_backup_includes_only_retained_conversations_and_no_legacy_row_fragments(bool paired)
    {
        Seed(paired);
        byte[] sourceBytes = File.ReadAllBytes(Source);
        Assert.Contains("DELETED_PRIVATE_SENTINEL", Encoding.UTF8.GetString(sourceBytes));
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Equal(2, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.Equal(sourceBytes, File.ReadAllBytes(Source));

        using var blob = new MemoryStream();
        using (var zip = new ZipArchive(blob, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntryFromFile(Stage, "conversations.db");
        blob.Position = 0;
        using var archive = new ZipArchive(blob, ZipArchiveMode.Read);
        ZipArchiveEntry entry = Assert.Single(archive.Entries);
        ArchiveContainsOnlyRetainedRows(entry);
        Assert.DoesNotContain(new[] { "-wal", "-shm", "-journal" }, suffix => File.Exists(Stage + suffix));

        // Reopening the exact exported member must retain the ordinary schema and data.
        string restored = Path.Combine(_root.FullName, "restored.db");
        entry.ExtractToFile(restored);
        using var exported = Connect(restored);
        using var cmd = exported.CreateCommand();
        cmd.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal("explicit,legacy", cmd.ExecuteScalar());
        string table = paired ? "conversation_media_refs" : "local_chat_computer_use";
        cmd.CommandText = $"SELECT group_concat(conversation_id) FROM {table};";
        Assert.Equal("explicit", cmd.ExecuteScalar());
    }

    [Fact]
    public void Private_local_rollback_copy_keeps_original_rows_and_only_public_copy_filters()
    {
        Seed(paired: true);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] copied = File.ReadAllBytes(Stage);
        Assert.Equal(7, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: true, default));
        Assert.Equal(copied, File.ReadAllBytes(Stage));
        Assert.Contains("CURRENT_PRIVATE_SENTINEL", Encoding.UTF8.GetString(copied));
    }

    [Fact]
    public void Device_comic_journal_is_local_only_without_blocking_portable_backup_or_restore()
    {
        Seed(paired: false);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE local_comic_panel_journal(chat_id TEXT NOT NULL, revision_id TEXT NOT NULL, document_json BLOB NOT NULL,
                    PRIMARY KEY(chat_id,revision_id), FOREIGN KEY(chat_id) REFERENCES conversations(id) ON DELETE CASCADE);
                INSERT INTO local_comic_panel_journal VALUES('explicit','COMIC_DEVICE_JOURNAL_SENTINEL',x'1234');
                """;
            command.ExecuteNonQuery();
        }

        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] privateCopy = File.ReadAllBytes(Stage);
        string privateStage = Path.Combine(_root.FullName, "private-stage.db");
        File.WriteAllBytes(privateStage, privateCopy);
        Assert.Equal(7, BackupService.PrepareConversationArchive(privateStage, privateRollbackSnapshot: true, default));
        Assert.Equal(privateCopy, File.ReadAllBytes(privateStage));
        Assert.Contains("COMIC_DEVICE_JOURNAL_SENTINEL", Encoding.UTF8.GetString(privateCopy));
        Assert.Equal(2, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.DoesNotContain("COMIC_DEVICE_", Encoding.UTF8.GetString(File.ReadAllBytes(Stage)));
        File.WriteAllBytes(Stage, privateCopy); // A manually imported local copy is not trusted rollback authority.
        ConversationBackupPrivacy.PreparePortableImport(Stage, default);
        Assert.DoesNotContain("COMIC_DEVICE_", Encoding.UTF8.GetString(File.ReadAllBytes(Stage)));
        using var export = Connect(Stage);
        using var query = export.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('local_comic_panel_journal','local_comic_panel_deletions');";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal("explicit,legacy", query.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verified_ordinary_storyboard_resume_stays_local_and_is_never_transferred(bool portableImport)
    {
        Seed(paired: false);
        string chat = new('c', 32), attempt = new('d', 32), digest = new('e', 64), revision = new('f', 32);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO conversations VALUES
                  ($chat,'local story chat','fixture','fixture','{"IsIncognito":false,"Text":"Ordinary story"}');
                INSERT INTO local_story_render_resume VALUES ($chat,$attempt,$digest,$selection,1);
                """;
            command.Parameters.AddWithValue("$chat", chat);
            command.Parameters.AddWithValue("$attempt", attempt);
            command.Parameters.AddWithValue("$digest", digest);
            command.Parameters.AddWithValue("$selection", "[\"" + revision + "\"]");
            Assert.Equal(2, command.ExecuteNonQuery());
        }
        byte[] original = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] legacyMember = File.ReadAllBytes(Stage);
        string rollback = Path.Combine(_root.FullName, "private-story-rollback.db");
        File.WriteAllBytes(rollback, legacyMember);
        Assert.Equal(8, BackupService.PrepareConversationArchive(rollback, privateRollbackSnapshot: true, default));
        Assert.Equal(legacyMember, File.ReadAllBytes(rollback));
        Assert.Contains(digest, Encoding.UTF8.GetString(legacyMember));

        if (portableImport)
        {
            using var stream = new MemoryStream();
            using (var writer = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (Stream member = writer.CreateEntry("conversations.db").Open())
                member.Write(legacyMember);
            byte[] reviewedArchive = stream.ToArray();
            stream.Position = 0;
            using (var reader = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                Assert.Single(reader.Entries).ExtractToFile(Stage, overwrite: true);
            ConversationBackupPrivacy.PreparePortableImport(Stage, default);
            Assert.Equal(reviewedArchive, stream.ToArray());
        }
        else
        {
            Assert.Equal(3, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        }

        string raw = Encoding.UTF8.GetString(File.ReadAllBytes(Stage));
        Assert.DoesNotContain(digest, raw);
        Assert.DoesNotContain(attempt, raw);
        Assert.DoesNotContain(revision, raw);
        Assert.Equal(original, File.ReadAllBytes(Source));
        using var result = Connect(Stage);
        using var query = result.CreateCommand();
        query.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='local_story_render_resume';";
        Assert.Null(query.ExecuteScalar());
        query.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal(chat + ",explicit,legacy", query.ExecuteScalar());
        query.CommandText = "SELECT conversation_id FROM local_chat_computer_use;";
        Assert.Equal("explicit", query.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_history_keeps_legacy_unconfirmed_receipts_but_not_scoped_receipt_data(bool import)
    {
        Seed(paired: false);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            // Test the receipt table by itself, without other device-only import triggers.
            command.CommandText = """
                DROP TABLE local_story_render_resume;
                ALTER TABLE local_chat_computer_use ADD COLUMN reply_scope TEXT NULL;
                INSERT INTO local_chat_computer_use VALUES
                  ('explicit','scoped','bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb','SCOPED_EVIDENCE_SENTINEL','12345678901234567890123456789012'),
                  ('explicit','malformed','cccccccccccccccccccccccccccccccc','MALFORMED_SCOPE_SENTINEL',''),
                  ('explicit','blob','dddddddddddddddddddddddddddddddd','BLOB_SCOPE_SENTINEL',x'0123456789'),
                  ('private','scoped','eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee','PRIVATE_SCOPE_SENTINEL','legacy-nonnull');
                """;
            command.ExecuteNonQuery();
        }
        byte[] source = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] archiveMember = File.ReadAllBytes(Stage);
        string rollback = Path.Combine(_root.FullName, "private-receipts.db");
        File.WriteAllBytes(rollback, archiveMember);
        Assert.Equal(7, BackupService.PrepareConversationArchive(rollback, privateRollbackSnapshot: true, default));
        Assert.Equal(archiveMember, File.ReadAllBytes(rollback));
        Assert.Contains("SCOPED_EVIDENCE_SENTINEL", Encoding.UTF8.GetString(archiveMember));

        if (import)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (Stream member = zip.CreateEntry("conversations.db").Open()) member.Write(archiveMember);
            byte[] originalZip = stream.ToArray();
            stream.Position = 0;
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                Assert.Single(zip.Entries).ExtractToFile(Stage, overwrite: true);
            ConversationBackupPrivacy.PreparePortableImport(Stage, default);
            Assert.Equal(originalZip, stream.ToArray());
        }
        else
        {
            Assert.Equal(2, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        }

        Assert.Equal(source, File.ReadAllBytes(Source));
        string raw = Encoding.UTF8.GetString(File.ReadAllBytes(Stage));
        foreach (string withheld in new[] { "SCOPED_EVIDENCE_", "MALFORMED_SCOPE_", "BLOB_SCOPE_", "PRIVATE_SCOPE_", "reply_scope" })
            Assert.DoesNotContain(withheld, raw);
        using var result = Connect(Stage);
        using var query = result.CreateCommand();
        query.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal("explicit,legacy", query.ExecuteScalar());
        query.CommandText = "SELECT result_json FROM local_chat_computer_use;";
        Assert.Equal("retained-ref", query.ExecuteScalar());
        query.CommandText = "SELECT count(*) FROM local_chat_computer_use;";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public void Portable_legacy_evidence_is_still_unconfirmed_after_the_actual_app_migrates_it()
    {
        Seed(paired: false);
        string ownerId = new('a', 32), messageId = new('b', 32);
        const string content = "Ordinary synthetic assistant reply";
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            PaRuX.Services.LocalChatComputerUseArchive.EnsureSchema(db);
            var scope = PaRuX.Services.ChatComputerUseReceipt.BoundCompletedReplyId(ownerId, messageId, content)!;
            Assert.NotNull(scope);
            command.CommandText = """
                INSERT INTO conversations VALUES ($owner,'ordinary','fixture','fixture','{"IsIncognito":false}');
                INSERT INTO local_chat_computer_use VALUES
                    ($owner,$id,'cccccccccccccccccccccccccccccccc','SCOPED_HYDRATION_SENTINEL',$scope),
                    ($owner,'dddddddddddddddddddddddddddddddd','eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee','LEGACY_UNCONFIRMED_SENTINEL',NULL);
                """;
            command.Parameters.AddWithValue("$owner", ownerId);
            command.Parameters.AddWithValue("$id", messageId);
            command.Parameters.AddWithValue("$scope", scope);
            command.ExecuteNonQuery();
            var sourceOwner = new PaRuX.Models.Conversation { Id = ownerId };
            var sourceReply = new PaRuX.Models.ChatMessage { MessageId = messageId, Role = "assistant", Content = content };
            PaRuX.Services.LocalChatComputerUseArchive.Hydrate(db, ownerId, sourceOwner, new[] { sourceReply });
            Assert.Equal("SCOPED_HYDRATION_SENTINEL", sourceReply.LocalComputerUseReceipt?.ResultJson);
        }
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Equal(3, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        using var result = Connect(Stage);
        PaRuX.Services.LocalChatComputerUseArchive.EnsureSchema(result);
        var owner = new PaRuX.Models.Conversation { Id = ownerId };
        var earlier = new PaRuX.Models.ChatMessage { MessageId = new string('d', 32), Role = "assistant", Content = content };
        var scoped = new PaRuX.Models.ChatMessage { MessageId = messageId, Role = "assistant", Content = content };
        PaRuX.Services.LocalChatComputerUseArchive.Hydrate(result, ownerId, owner, new[] { earlier, scoped });
        Assert.Null(earlier.LocalComputerUseReceipt);
        Assert.Null(scoped.LocalComputerUseReceipt);
        Assert.Equal("LEGACY_UNCONFIRMED_SENTINEL", PaRuX.Services.LocalChatComputerUseArchive.Read(
            result, ownerId, earlier.MessageId!)?.ResultJson);
        Assert.Null(PaRuX.Services.LocalChatComputerUseArchive.Read(result, ownerId, messageId));
    }

    [Fact]
    public void Empty_current_scoped_schema_does_not_block_portable_history()
    {
        Seed(paired: false);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "DELETE FROM local_chat_computer_use; ALTER TABLE local_chat_computer_use ADD COLUMN reply_scope TEXT NULL;";
            command.ExecuteNonQuery();
        }
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Equal(2, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
    }

    [Theory]
    [InlineData("CREATE VIEW local_chat_computer_use AS SELECT id AS message_id FROM conversations;")]
    [InlineData("CREATE TABLE Local_chat_computer_use(conversation_id TEXT,message_id TEXT,attempt_id TEXT,result_json TEXT,reply_scope TEXT);")]
    [InlineData("CREATE TABLE local_chat_computer_use(conversation_id TEXT,message_id TEXT,attempt_id TEXT,result_json TEXT,Reply_scope TEXT);")]
    [InlineData("CREATE TABLE local_chat_computer_use(conversation_id TEXT,message_id TEXT,attempt_id TEXT,result_json TEXT,reply_scope BLOB);")]
    [InlineData("CREATE TABLE local_chat_computer_use(conversation_id TEXT,message_id TEXT,attempt_id TEXT,result_json TEXT,reply_scope TEXT, unknown BLOB);")]
    public void Portable_restore_refuses_unrecognized_receipt_schema_without_changing_either_copy(string schema)
    {
        Seed(paired: false);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "DROP TABLE local_story_render_resume; DROP TABLE local_chat_computer_use;" + schema;
            command.ExecuteNonQuery();
        }
        byte[] source = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] member = File.ReadAllBytes(Stage);
        Assert.Throws<InvalidDataException>(() => ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        Assert.Equal(member, File.ReadAllBytes(Stage));
        Assert.Throws<InvalidDataException>(() => BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.Equal(member, File.ReadAllBytes(Stage));
        Assert.Equal(source, File.ReadAllBytes(Source));
    }

    [Theory]
    [InlineData("CREATE TABLE Local_story_render_resume(conversation_id TEXT,attempt_id TEXT,board_sha256 TEXT,selected_revisions_json TEXT,next_only INTEGER);")]
    [InlineData("CREATE VIEW local_story_render_resume AS SELECT id AS conversation_id FROM conversations;")]
    [InlineData("CREATE TABLE local_story_render_resume(conversation_id TEXT,unexpected BLOB);")]
    [InlineData("CREATE TABLE local_story_render_resume(conversation_id TEXT,attempt_id TEXT,board_sha256 TEXT,selected_revisions_json TEXT,next_only INTEGER,schema_version INTEGER);")]
    public void Ambiguous_incoming_storyboard_resume_shape_refuses_before_replacing_the_owned_stage(string schema)
    {
        Seed(paired: true);
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = schema;
            command.ExecuteNonQuery();
        }
        byte[] original = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] staged = File.ReadAllBytes(Stage);
        Assert.Throws<InvalidDataException>(() => ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        Assert.Equal(staged, File.ReadAllBytes(Stage));
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Theory]
    [InlineData("CREATE TABLE unexpected(content TEXT);")]
    [InlineData("ALTER TABLE conversations RENAME COLUMN document_json TO unknown_shape;")]
    [InlineData("CREATE TABLE local_comic_panel_deletions(chat TEXT, pending INTEGER, unexpected TEXT);")]
    [InlineData("CREATE TABLE Local_comic_panel_deletions(chat TEXT, pending INTEGER);")]
    [InlineData("CREATE VIEW local_comic_panel_journal AS SELECT id AS chat_id, title AS revision_id, document_json FROM conversations;")]
    public void Unsupported_legacy_layout_refuses_before_creating_a_transferable_snapshot(string change)
    {
        Seed(paired: false);
        using (var db = Connect(Source))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = change;
            cmd.ExecuteNonQuery();
        }
        byte[] originals = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Throws<InvalidDataException>(() => BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.Equal(originals, File.ReadAllBytes(Source));
    }

    [Theory]
    [InlineData("CREATE TABLE Local_comic_panel_journal(chat_id TEXT, revision_id TEXT, document_json BLOB);")]
    [InlineData("CREATE VIEW local_comic_panel_journal AS SELECT id AS chat_id,title AS revision_id,document_json FROM conversations;")]
    [InlineData("CREATE TABLE local_comic_panel_deletions(chat TEXT, pending INTEGER);")]
    public void Incoming_unrecognized_device_comic_layout_is_rejected_without_changing_staging(string addition)
    {
        Seed(paired: false);
        using (var source = Connect(Source))
        using (var command = source.CreateCommand())
        {
            command.CommandText = addition;
            command.ExecuteNonQuery();
        }
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] before = File.ReadAllBytes(Stage);
        Assert.Throws<InvalidDataException>(() => ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        Assert.Equal(before, File.ReadAllBytes(Stage));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Plain_portable_history_is_projected_even_without_device_only_tables(bool keepMediaReferences)
    {
        Seed(paired: true);
        if (!keepMediaReferences)
        {
            using var source = Connect(Source);
            using var drop = source.CreateCommand();
            drop.CommandText = "DROP TABLE conversation_media_refs;";
            drop.ExecuteNonQuery();
        }
        byte[] sourceBytes = File.ReadAllBytes(Source);
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Contains("CURRENT_PRIVATE_SENTINEL", Encoding.UTF8.GetString(File.ReadAllBytes(Stage)));
        Assert.Contains("DELETED_PRIVATE_SENTINEL", Encoding.UTF8.GetString(sourceBytes));

        Assert.Equal(2, ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        Assert.Equal(sourceBytes, File.ReadAllBytes(Source));
        string importedBytes = Encoding.UTF8.GetString(File.ReadAllBytes(Stage));
        Assert.Contains("RETAINED_SENTINEL", importedBytes);
        Assert.DoesNotContain("PRIVATE_SENTINEL", importedBytes);
        Assert.DoesNotContain("WITHHELD_REFERENCE", importedBytes);
        Assert.DoesNotContain("ORPHAN_REFERENCE", importedBytes);
        using var import = Connect(Stage);
        using var command = import.CreateCommand();
        command.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal("explicit,legacy", command.ExecuteScalar());
        if (keepMediaReferences)
        {
            command.CommandText = "SELECT group_concat(job_id) FROM conversation_media_refs;";
            Assert.Equal("retained-ref", command.ExecuteScalar());
        }
    }

    [Fact]
    public void Already_projected_portable_history_keeps_ordinary_rows_and_exact_counts_after_reopen()
    {
        Seed(paired: true);
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Equal(2, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.Equal(2, ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        using var import = Connect(Stage);
        using var command = import.CreateCommand();
        command.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM conversations ORDER BY id);";
        Assert.Equal("explicit,legacy", command.ExecuteScalar());
    }

    [Fact]
    public void Unknown_plain_history_layout_cannot_enter_portable_restore()
    {
        Seed(paired: true);
        using (var source = Connect(Source))
        using (var command = source.CreateCommand())
        {
            command.CommandText = "CREATE TABLE unexpected(content TEXT);";
            command.ExecuteNonQuery();
        }
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] before = File.ReadAllBytes(Stage);
        Assert.Throws<InvalidDataException>(() => ConversationBackupPrivacy.PreparePortableImport(Stage, default));
        Assert.Equal(before, File.ReadAllBytes(Stage));
    }

    [Fact]
    public void Legacy_schema_defaults_checks_and_partial_indexes_are_never_transferred()
    {
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE conversations(
                    id TEXT PRIMARY KEY COLLATE NOCASE,
                    title TEXT NOT NULL DEFAULT 'DEFAULT_PRIVATE_SENTINEL',
                    created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL,
                    document_json TEXT NOT NULL CHECK(document_json <> 'CHECK_PRIVATE_SENTINEL'));
                CREATE INDEX legacy_partial ON conversations(title) WHERE title <> 'INDEX_PRIVATE_SENTINEL';
                CREATE TABLE conversation_media_refs(sequence INTEGER PRIMARY KEY,
                    conversation_id TEXT NOT NULL COLLATE NOCASE,device_id TEXT NOT NULL,job_id TEXT NOT NULL);
                INSERT INTO conversation_media_refs VALUES
                    (1,'safe','fixture','canonical'), (2,'SAFE','fixture','COLLATION_PRIVATE_SENTINEL');
                CREATE TRIGGER legacy_trigger AFTER DELETE ON conversations
                    BEGIN UPDATE conversations SET title='TRIGGER_PRIVATE_SENTINEL'; END;
                INSERT INTO conversations VALUES
                    ('safe','safe','fixture','fixture','{"IsIncognito":false,"Text":"RETAINED_SENTINEL"}'),
                    ('private','private','fixture','fixture','{"IsIncognito":true}');
                """;
            command.ExecuteNonQuery();
        }

        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Equal(1, BackupService.PrepareConversationArchive(Stage, privateRollbackSnapshot: false, default));
        Assert.DoesNotContain("PRIVATE_SENTINEL", Encoding.UTF8.GetString(File.ReadAllBytes(Stage)));
        using var export = Connect(Stage);
        using var query = export.CreateCommand();
        query.CommandText = "SELECT title FROM conversations;";
        Assert.Equal("safe", query.ExecuteScalar());
        query.CommandText = "SELECT group_concat(job_id) FROM conversation_media_refs;";
        Assert.Equal("canonical", query.ExecuteScalar());
    }

    [Fact]
    public void Ambiguous_legacy_parent_ids_fail_closed_even_when_one_row_was_private()
    {
        using (var db = Connect(Source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE conversations(id TEXT,title TEXT,created_utc TEXT,updated_utc TEXT,document_json TEXT);
                INSERT INTO conversations VALUES
                    ('same','retained','fixture','fixture','{"IsIncognito":false}'),
                    ('same','private','fixture','fixture','{"IsIncognito":true}');
                """;
            command.ExecuteNonQuery();
        }
        BackupService.BackupSqliteFileTo(Source, Stage);
        Assert.Throws<InvalidDataException>(() => BackupService.PrepareConversationArchive(
            Stage, privateRollbackSnapshot: false, default));
    }

    [Fact]
    public void Cancelled_preparation_does_not_change_the_owned_stage()
    {
        Seed(paired: true);
        BackupService.BackupSqliteFileTo(Source, Stage);
        byte[] staged = File.ReadAllBytes(Stage);
        Assert.Throws<OperationCanceledException>(() => BackupService.PrepareConversationArchive(
            Stage, privateRollbackSnapshot: false, new CancellationToken(canceled: true)));
        Assert.Equal(staged, File.ReadAllBytes(Stage));
    }

    private static void ArchiveContainsOnlyRetainedRows(ZipArchiveEntry entry)
    {
        Assert.Equal("conversations.db", entry.Name);
        using Stream data = entry.Open();
        using var bytes = new MemoryStream();
        data.CopyTo(bytes);
        string content = Encoding.UTF8.GetString(bytes.ToArray());
        Assert.Contains("RETAINED_SENTINEL", content);
        Assert.DoesNotContain("PRIVATE_SENTINEL", content);
        Assert.DoesNotContain("WITHHELD_REFERENCE", content);
        Assert.DoesNotContain("ORPHAN_REFERENCE", content);
    }

    private void Seed(bool paired)
    {
        using var db = Connect(Source);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA secure_delete=OFF;
            PRAGMA foreign_keys=OFF;
            CREATE TABLE conversations(id TEXT PRIMARY KEY,title TEXT NOT NULL,created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,document_json TEXT NOT NULL);
            INSERT INTO conversations VALUES
              ('explicit','explicit','fixture','fixture','{"IsIncognito":false,"Text":"RETAINED_SENTINEL"}'),
              ('legacy','legacy','fixture','fixture','{"Text":"Legacy retained content"}'),
              ('private','private','fixture','fixture','{"IsIncognito":true,"Text":"CURRENT_PRIVATE_SENTINEL"}'),
              ('wrong-case','wrong-case','fixture','fixture','{"isincognito":false,"Text":"CASED_PRIVATE_SENTINEL"}'),
              ('duplicate','duplicate','fixture','fixture','{"IsIncognito":false,"IsIncognito":true,"Text":"DUPLICATE_PRIVATE_SENTINEL"}'),
              ('non-boolean','non-boolean','fixture','fixture','{"IsIncognito":"false","Text":"TYPE_PRIVATE_SENTINEL"}'),
              ('malformed','malformed','fixture','fixture','INVALID_PRIVATE_SENTINEL'),
              ('deleted','deleted','fixture','fixture','{"IsIncognito":true,"Text":"DELETED_PRIVATE_SENTINEL"}');
            DELETE FROM conversations WHERE id='deleted';
            """;
        cmd.ExecuteNonQuery();
        if (paired)
        {
            cmd.CommandText = ConversationStore.ConversationMediaSchema + """
                INSERT INTO conversation_media_refs VALUES
                  (1,'explicit','fixture','retained-ref'),
                  (2,'private','fixture','WITHHELD_REFERENCE'),
                  (3,'orphan','fixture','ORPHAN_REFERENCE');
                """;
        }
        else
        {
            cmd.CommandText = """
                CREATE TABLE local_chat_computer_use(conversation_id TEXT NOT NULL,message_id TEXT NOT NULL,
                    attempt_id TEXT NOT NULL,result_json TEXT NOT NULL,
                    PRIMARY KEY(conversation_id,message_id), FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE);
                CREATE TABLE local_story_render_resume(conversation_id TEXT PRIMARY KEY,attempt_id TEXT NOT NULL,
                    board_sha256 TEXT NOT NULL,selected_revisions_json TEXT NOT NULL,next_only INTEGER NOT NULL,
                    FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE);
                INSERT INTO local_chat_computer_use VALUES
                  ('explicit','message','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','retained-ref'),
                  ('private','message','fixture','WITHHELD_REFERENCE'),
                  ('orphan','message','fixture','ORPHAN_REFERENCE');
                INSERT INTO local_story_render_resume VALUES ('private','fixture','fixture','WITHHELD_REFERENCE',0);
                """;
        }
        cmd.ExecuteNonQuery();
    }

    private static SqliteConnection Connect(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
