using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupRestoreStreamingTests
{
    [Fact]
    public async Task Desktop_can_make_an_explicit_second_transfer_from_the_same_file_lease()
    {
        string dir = Directory.CreateTempSubdirectory("parux-restore-stream-").FullName;
        try
        {
            string path = Path.Combine(dir, "fixture.zip");
            byte[] expected = Enumerable.Range(0, 144_000).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(path, expected);
            using var archive = BackupRestoreUpload.Open(path);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
                Assert.Throws<IOException>(() => File.Move(path, Path.Combine(dir, "substitute.zip")));
            }

            using (var first = archive.CreateContent())
            {
                Assert.Equal(expected.LongLength, first.Headers.ContentLength);
                Assert.Equal("application/zip", first.Headers.ContentType!.MediaType);
                using var body = new MemoryStream();
                await first.CopyToAsync(body);
                Assert.Equal(expected, body.ToArray());
                await Assert.ThrowsAsync<HttpRequestException>(() => first.CopyToAsync(Stream.Null));
            }

            using var retry = archive.CreateContent();
            using var retried = new MemoryStream();
            await retry.CopyToAsync(retried);
            Assert.Equal(expected, retried.ToArray());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private sealed class LinuxSparseFactAttribute : FactAttribute
    {
        public LinuxSparseFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "The multi-gigabyte fixture requires the sparse Linux test lane.";
        }
    }

    [LinuxSparseFact]
    public async Task Desktop_can_stream_a_length_above_the_byte_array_ceiling_and_stop_between_chunks()
    {
        // Exercise the real FileStream and 64-bit HTTP length without allocating
        // or transferring gigabytes. The file is sparse on this test lane.
        string dir = Directory.CreateTempSubdirectory("parux-sparse-restore-").FullName;
        try
        {
            string path = Path.Combine(dir, "fixture.zip");
            long length = (long)int.MaxValue + 4096;
            using (var sparse = File.Create(path))
            {
                sparse.WriteByte(0x5a);
                sparse.SetLength(length);
            }
            using var archive = BackupRestoreUpload.Open(path);
            using var content = archive.CreateContent();
            Assert.Equal(length, content.Headers.ContentLength);
            using var stop = new CancellationTokenSource();
            using var preview = new CancelAfterFirstChunk(stop);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => content.CopyToAsync(preview, stop.Token));
            Assert.InRange(preview.Bytes, 1, 64 * 1024);
            Assert.Equal(0x5a, preview.Marker);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Desktop_refuses_an_early_eof_or_over_budget_source()
    {
        using var incomplete = new PrematureEndStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            BackupRestoreUpload.CopyExactAsync(incomplete, 10, Stream.Null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BackupRestoreUpload.CopyExactAsync(incomplete, BackupTransferLimits.MaximumCompressedImportBytes + 1,
                Stream.Null, default));
    }

    [Fact]
    public async Task Guard_admits_only_the_exact_spool_to_v2_and_retires_it_after_the_request()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = "/api/v2/backup/import";
        ctx.Items["PaRuXOwner"] = "desktop";
        using var source = new MemoryStream(BuildZip(1024), writable: false);
        ctx.Request.Body = source;
        ctx.Request.ContentLength = source.Length;
        Assert.Null(BackupImportGuardMiddleware.GetAdmittedBody(ctx));
        bool seen = false;
        var guard = new BackupImportGuardMiddleware(context =>
        {
            seen = true;
            Stream spool = Assert.IsAssignableFrom<Stream>(BackupImportGuardMiddleware.GetAdmittedBody(context));
            Assert.NotSame(source, spool);
            Assert.Same(context.Request.Body, spool);
            Assert.Equal(context.Request.ContentLength, spool.Length);
            Assert.Null(ExecutionProfileBackupService.InspectAdmittedArchive(spool, default));
            Assert.Equal(0, spool.Position);
            context.Request.Body = source;
            Assert.Null(BackupImportGuardMiddleware.GetAdmittedBody(context));
            context.Request.Body = spool;
            Assert.Same(spool, BackupImportGuardMiddleware.GetAdmittedBody(context));
            return Task.CompletedTask;
        });
        await guard.InvokeAsync(ctx);
        Assert.True(seen);
        Assert.Same(source, ctx.Request.Body);
        Assert.Null(BackupImportGuardMiddleware.GetAdmittedBody(ctx));
    }

    [Fact]
    public void V2_checks_the_sidecar_without_buffering_unrelated_entries_and_rewinds_on_refusal()
    {
        using var input = new BoundedReadArchive(BuildZip(2 * 1024 * 1024));
        Assert.Null(ExecutionProfileBackupService.InspectAdmittedArchive(input, default));
        Assert.Equal(0, input.Position);
        Assert.True(input.CanRead);
        Assert.InRange(input.ObservedBytes, 1, 128 * 1024);

        using var invalid = new BoundedReadArchive(BuildZip(1024, claimsMissingSidecar: true));
        Assert.Throws<InvalidDataException>(() => ExecutionProfileBackupService.InspectAdmittedArchive(invalid, default));
        Assert.Equal(0, invalid.Position);
    }

    private static byte[] BuildZip(int markerBytes, bool claimsMissingSidecar = false)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (Stream manifest = zip.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(manifest, new BackupManifest
                {
                    FormatVersion = 1,
                    Contents = new BackupContents { ExecutionProfilesIncluded = claimsMissingSidecar }
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using Stream unused = zip.CreateEntry("memory.db", CompressionLevel.NoCompression).Open();
            byte[] data = new byte[8192];
            while (markerBytes > 0)
            {
                int count = Math.Min(markerBytes, data.Length);
                unused.Write(data, 0, count);
                markerBytes -= count;
            }
        }
        return file.ToArray();
    }

    private sealed class CancelAfterFirstChunk(CancellationTokenSource stop) : MemoryStream
    {
        public int Marker { get; private set; }
        public int Bytes { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Marker = buffer.Span[0];
            Bytes = buffer.Length;
            stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PrematureEndStream : MemoryStream
    {
        public override long Length => 10;
    }

    private sealed class BoundedReadArchive(byte[] bytes) : Stream
    {
        private readonly MemoryStream _source = new(bytes, writable: false);
        public int ObservedBytes { get; private set; }
        public override bool CanRead => _source.CanRead;
        public override bool CanSeek => _source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _source.Length;
        public override long Position { get => _source.Position; set => _source.Position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => _source.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        private int Account(int count)
        {
            ObservedBytes += count;
            if (ObservedBytes > 128 * 1024) throw new InvalidOperationException("The whole archive was read.");
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => Account(_source.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Account(_source.Read(buffer));
        protected override void Dispose(bool disposing)
        {
            if (disposing) _source.Dispose();
            base.Dispose(disposing);
        }
    }
}
