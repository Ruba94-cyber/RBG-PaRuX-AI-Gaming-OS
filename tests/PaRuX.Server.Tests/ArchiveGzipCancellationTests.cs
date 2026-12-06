using System.Formats.Tar;
using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveGzipCancellationTests
{
    [Fact]
    public void Skipping_an_ordinary_tar_member_honors_indexing_cancellation()
    {
        using var cts = new CancellationTokenSource();
        using var compressed = MakeArchive();
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var observed = new ObservedReader(gzip, cts);
        using var bounded = new PaRuX.Server.Knowledge.BoundedReadStream(observed, 512 * 1024, leaveOpen: true, cancellationToken: cts.Token);
        using var tar = new TarReader(bounded, leaveOpen: true);

        Assert.Equal("unindexed.bin", tar.GetNextEntry(copyData: false)!.Name);
        observed.CancelOnRead = true;
        Assert.Throws<OperationCanceledException>(() => { _ = tar.GetNextEntry(copyData: false); });
        Assert.Equal(1, observed.ReadsAfterArming);
    }

    [Fact]
    public void Gzip_tar_can_still_skip_to_the_next_member_without_cancellation()
    {
        using var compressed = MakeArchive();
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var bounded = new PaRuX.Server.Knowledge.BoundedReadStream(gzip, 512 * 1024);
        using var tar = new TarReader(bounded, leaveOpen: true);

        Assert.Equal("unindexed.bin", tar.GetNextEntry(copyData: false)!.Name);
        var next = tar.GetNextEntry(copyData: false)!;
        Assert.Equal("notes.txt", next.Name);
        using var notes = new StreamReader(next.DataStream!);
        Assert.Equal("ordinary content", notes.ReadToEnd());
        Assert.Null(tar.GetNextEntry(copyData: false));
    }

    [Fact]
    public void Cancellation_is_checked_before_reading_or_probing_a_spent_budget()
    {
        using var cts = new CancellationTokenSource();
        using var bytes = new MemoryStream(new byte[] { 1, 2 });
        using var bounded = new PaRuX.Server.Knowledge.BoundedReadStream(bytes, 1, leaveOpen: true, cancellationToken: cts.Token);
        Assert.Equal(1, bounded.ReadByte());
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => { _ = bounded.ReadByte(); });
        Assert.Equal(1L, bytes.Position);
    }

    [Fact]
    public void Empty_read_at_the_boundary_does_not_consume_or_probe()
    {
        using var bytes = new MemoryStream(new byte[] { 1, 2 });
        using var bounded = new PaRuX.Server.Knowledge.BoundedReadStream(bytes, 1, leaveOpen: true);
        Assert.Equal(1, bounded.ReadByte());
        Assert.Equal(0, bounded.Read(Span<byte>.Empty));
        Assert.Equal(1L, bytes.Position);
        Assert.Throws<InvalidDataException>(() => { _ = bounded.ReadByte(); });
    }

    [Fact]
    public void Exact_budget_can_end_at_real_eof()
    {
        using var bytes = new MemoryStream(new byte[] { 1 });
        using var bounded = new PaRuX.Server.Knowledge.BoundedReadStream(bytes, 1);
        Assert.Equal(1, bounded.ReadByte());
        Assert.Equal(-1, bounded.ReadByte());
    }

    private static MemoryStream MakeArchive()
    {
        var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        using (var skipped = new MemoryStream(new byte[128 * 1024]))
        using (var text = new MemoryStream("ordinary content"u8.ToArray()))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "unindexed.bin") { DataStream = skipped });
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "notes.txt") { DataStream = text });
        }
        compressed.Position = 0;
        return compressed;
    }

    private sealed class ObservedReader(Stream inner, CancellationTokenSource cts) : Stream
    {
        internal bool CancelOnRead { get; set; }
        internal int ReadsAfterArming { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (CancelOnRead)
            {
                ReadsAfterArming++;
                cts.Cancel();
            }
            return inner.Read(buffer);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
