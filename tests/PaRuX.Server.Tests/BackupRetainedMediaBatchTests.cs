using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupRetainedMediaBatchTests
{
    [Fact]
    public void Fresh_retained_projection_batches_media_links_without_rebinding_private_missing_or_other_case_parents()
    {
        var temp = Directory.CreateTempSubdirectory("parux-retained-media-batch-");
        try
        {
            string original = Path.Combine(temp.FullName, "original.db");
            string stage = Path.Combine(temp.FullName, "stage.db");
            Seed(original, 259);
            byte[] originalBytes = File.ReadAllBytes(original);
            File.WriteAllBytes(stage, originalBytes);
            var executed = new List<int>();
            Assert.Equal(1, ConversationBackupPrivacy.FilterStagedExport(stage, default, executed.Add));
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.DoesNotContain("private-marker", Encoding.UTF8.GetString(File.ReadAllBytes(stage)));
            using var db = Open(stage);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT sequence,conversation_id,device_id,job_id FROM conversation_media_refs ORDER BY sequence;";
            using var reader = command.ExecuteReader();
            int[] expected = Enumerable.Range(1, 259).Where(sequence => sequence % 4 == 0).ToArray();
            foreach (int sequence in expected)
            {
                Assert.True(reader.Read());
                Assert.Equal(sequence, reader.GetInt64(0));
                Assert.Equal("retained", reader.GetString(1));
                Assert.Equal("DEVICE", reader.GetString(2));
                Assert.Equal("JOB-" + sequence, reader.GetString(3));
            }
            Assert.False(reader.Read());
            Assert.Equal([128, 128, 3], executed.ToArray());
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void Legacy_long_media_value_is_preserved_in_its_own_bounded_statement()
    {
        var temp = Directory.CreateTempSubdirectory("parux-retained-media-long-");
        try
        {
            string stage = Path.Combine(temp.FullName, "stage.db");
            const int longLength = 70 * 1024;
            Seed(stage, 8, longLength);
            var executed = new List<int>();
            Assert.Equal(1, ConversationBackupPrivacy.FilterStagedExport(stage, default, executed.Add));
            using var db = Open(stage);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT length(job_id) FROM conversation_media_refs WHERE sequence=4;";
            Assert.Equal((long)longLength, command.ExecuteScalar());
            Assert.Equal([3, 1, 4], executed.ToArray());
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("duplicate")]
    [InlineData("nontext")]
    public void Earlier_batch_never_replaces_the_stage_after_later_cancellation_ambiguity_or_an_invalid_type(string state)
    {
        var temp = Directory.CreateTempSubdirectory("parux-retained-media-refused-");
        try
        {
            string stage = Path.Combine(temp.FullName, "stage.db");
            Seed(stage, 259, bad: state);
            byte[] original = File.ReadAllBytes(stage);
            var executed = new List<int>();
            using var stop = new CancellationTokenSource();
            void Copy() => ConversationBackupPrivacy.FilterStagedExport(stage, stop.Token, rows =>
            {
                executed.Add(rows);
                if (state == "cancelled" && executed.Sum() >= 128) stop.Cancel();
            });
            if (state == "cancelled") Assert.ThrowsAny<OperationCanceledException>(Copy);
            else if (state == "duplicate") Assert.Throws<SqliteException>(Copy);
            else Assert.Throws<InvalidDataException>(Copy);
            Assert.Equal(original, File.ReadAllBytes(stage));
            Assert.Equal(stage, Assert.Single(Directory.EnumerateFiles(temp.FullName)));
            Assert.NotEmpty(executed);
        }
        finally { temp.Delete(true); }
    }

    private static void Seed(string path, int count, int? longValue = null, string? bad = null)
    {
        using var db = Open(path);
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE conversations(id TEXT PRIMARY KEY COLLATE NOCASE,title TEXT,created_utc TEXT,updated_utc TEXT,document_json TEXT);
            INSERT INTO conversations VALUES('retained','fixture','now','now','{"IsIncognito":false}');
            INSERT INTO conversations VALUES('private','private-marker','now','now','{"IsIncognito":true}');
            CREATE TABLE conversation_media_refs(sequence INTEGER PRIMARY KEY,conversation_id TEXT,device_id TEXT,job_id TEXT);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO conversation_media_refs VALUES($sequence,$conversation,'DEVICE',$job);";
        var s = command.Parameters.Add("$sequence", SqliteType.Integer);
        var c = command.Parameters.Add("$conversation", SqliteType.Text);
        var j = command.Parameters.AddWithValue("$job", "");
        for (int i = 1; i <= count; i++)
        {
            s.Value = i;
            c.Value = (i % 4) switch
            {
                0 => "retained", 1 => "private", 2 => "RETAINED", _ => "orphan"
            };
            j.Value = i switch
            {
                4 when longValue is int characters => new string('X', characters),
                256 when bad == "duplicate" => "JOB-4",
                257 when bad == "nontext" => new byte[] { 1, 2, 3 },
                _ => "JOB-" + i
            };
            // Leave SQLite to infer a BLOB in the legacy TEXT-affinity column;
            // the projection must still reject this type for a private parent.
            if (j.Value is byte[])
            {
                using var blob = db.CreateCommand();
                blob.Transaction = tx;
                blob.CommandText = "INSERT INTO conversation_media_refs VALUES(257,'private','DEVICE',x'010203');";
                blob.ExecuteNonQuery();
            }
            else command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        db.Open();
        return db;
    }
}
