using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupPortableStageCancellationTests
{
    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public async Task Cancellation_while_reading_a_large_staged_database_stops_the_current_private_copy(CompressionLevel level)
    {
        var folder = Directory.CreateTempSubdirectory("parux-backup-stage-cancel-");
        try
        {
            byte[] database = MakeDb(folder.FullName);
            byte[] zip = Zip(database, level);
            using var stop = new CancellationTokenSource();
            using var held = new ObservedArchive(zip);
            using var archive = new ZipArchive(held, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Equal(2, archive.Entries.Count);
            held.AfterRead = total => { if (total >= 72 * 1024) stop.Cancel(); };
            string staged = Path.Combine(folder.FullName, "private-stage.db");
            string next = Path.Combine(folder.FullName, "next-stage.db");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await BackupService.ExtractEntryOrThrowAsync(archive, "memory.db", staged, stop.Token);
                await BackupService.ExtractEntryOrThrowAsync(archive, "context-graph.db", next, stop.Token);
            });
            Assert.True(stop.IsCancellationRequested);
            Assert.Equal(held.ReadsWhenCancelled, held.ReadsSinceArming);
            Assert.InRange(new FileInfo(staged).Length, 1, database.LongLength - 1);
            Assert.False(File.Exists(next));

            // A new staging attempt starts from the original held archive,
            // not the cancelled output. No live database is opened or changed.
            using var restart = new MemoryStream(zip, writable: false);
            using var reread = new ZipArchive(restart, ZipArchiveMode.Read);
            string clean = Path.Combine(folder.FullName, "complete-stage.db");
            await BackupService.ExtractEntryOrThrowAsync(reread, "memory.db", clean, default, database.LongLength);
            Assert.Equal(database, File.ReadAllBytes(clean));
            using var db = new SqliteConnection("Data Source=" + clean + ";Mode=ReadOnly;Pooling=False");
            db.Open();
            using var check = db.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            Assert.Equal("ok", check.ExecuteScalar());
            check.CommandText = "SELECT length(data) FROM demonstration;";
            Assert.Equal(524288L, check.ExecuteScalar());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("missing")]
    [InlineData("over-limit")]
    public async Task Unavailable_preparations_have_no_stage_side_effect(string mode)
    {
        var folder = Directory.CreateTempSubdirectory("parux-backup-stage-refuse-");
        try
        {
            byte[] database = MakeDb(folder.FullName);
            using var held = new MemoryStream(Zip(database, CompressionLevel.Optimal));
            using var archive = new ZipArchive(held, ZipArchiveMode.Read);
            string staged = Path.Combine(folder.FullName, "unwritten.db");
            if (mode == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    BackupService.ExtractEntryOrThrowAsync(archive, "memory.db", staged, new CancellationToken(true)));
            else if (mode == "missing")
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    BackupService.ExtractEntryOrThrowAsync(archive, "unlisted.db", staged, default));
            else
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    BackupService.ExtractEntryOrThrowAsync(archive, "memory.db", staged, default, database.LongLength - 1));
            Assert.False(File.Exists(staged));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static byte[] MakeDb(string directory)
    {
        string source = Path.Combine(directory, "synthetic-source.db");
        using (var db = new SqliteConnection("Data Source=" + source + ";Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE demonstration (data BLOB NOT NULL); INSERT INTO demonstration VALUES ($data);";
            byte[] payload = new byte[524288];
            new Random(932).NextBytes(payload);
            command.Parameters.AddWithValue("$data", payload);
            command.ExecuteNonQuery();
        }
        return File.ReadAllBytes(source);
    }

    private static byte[] Zip(byte[] database, CompressionLevel level)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = zip.CreateEntry("memory.db", level).Open()) writer.Write(database);
            using (var writer = zip.CreateEntry("context-graph.db", level).Open()) writer.Write(database);
        }
        return buffer.ToArray();
    }

    private sealed class ObservedArchive : MemoryStream
    {
        private readonly byte[] _zip;
        internal ObservedArchive(byte[] zip) : base(zip, writable: false) => _zip = zip;
        internal Action<long>? AfterRead { get; set; }
        internal int ReadsSinceArming { get; private set; }
        internal int ReadsWhenCancelled { get; private set; }
        private long _observed;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int read = (int)Math.Min(buffer.Length, Math.Max(0, Length - Position));
            if (read == 0) return 0;
            _zip.AsSpan((int)Position, read).CopyTo(buffer);
            Position += read;
            return Observe(read);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        private int Observe(int read)
        {
            if (AfterRead is null || read <= 0) return read;
            ReadsSinceArming++;
            _observed += read;
            if (ReadsWhenCancelled == 0 && _observed >= 72 * 1024)
                ReadsWhenCancelled = ReadsSinceArming;
            AfterRead(_observed);
            return read;
        }
    }
}
