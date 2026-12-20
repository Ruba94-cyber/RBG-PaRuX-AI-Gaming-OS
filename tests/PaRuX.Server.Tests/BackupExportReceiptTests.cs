using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupExportReceiptTests
{
    [Theory]
    [InlineData("valid", true)]
    [InlineData("zip-comment", true)]
    [InlineData("stream-without-length", true)]
    [InlineData("case-compatible", true)]
    [InlineData("accepted", false)]
    [InlineData("no-content", false)]
    [InlineData("partial", false)]
    [InlineData("range-under-200", false)]
    [InlineData("json-under-200", false)]
    [InlineData("no-type", false)]
    [InlineData("wrong-type", false)]
    [InlineData("truncated", false)]
    [InlineData("truncated-with-matching-length", false)]
    [InlineData("short-declared", false)]
    [InlineData("long-declared", false)]
    [InlineData("extra-after-end", false)]
    [InlineData("over-budget", false)]
    public async Task OnlyACompleteBackupResponseReturnsBytes(string scenario, bool accepted)
    {
        byte[] zip = CreateZip(scenario == "zip-comment");
        var status = scenario switch
        {
            "accepted" => HttpStatusCode.Accepted,
            "no-content" => HttpStatusCode.NoContent,
            "partial" => HttpStatusCode.PartialContent,
            _ => HttpStatusCode.OK
        };
        byte[] data = scenario switch
        {
            "no-content" => [],
            "json-under-200" => "{\"error\":\"not a backup\"}"u8.ToArray(),
            "truncated" or "truncated-with-matching-length" => zip[..^1],
            "extra-after-end" => [.. zip, 1],
            _ => zip
        };
        using var content = new FixtureContent(data, scenario == "stream-without-length");
        if (scenario != "no-type")
            content.Headers.ContentType = new MediaTypeHeaderValue(scenario switch
            {
                "json-under-200" => "application/json",
                "wrong-type" => "application/octet-stream",
                "case-compatible" => "Application/ZIP",
                _ => "application/zip"
            });
        if (scenario == "range-under-200") content.Headers.ContentRange = new(0, data.Length - 1, data.Length * 2);
        if (scenario == "truncated") content.Headers.ContentLength = zip.Length;
        if (scenario == "short-declared") content.Headers.ContentLength = data.Length - 1;
        if (scenario == "long-declared") content.Headers.ContentLength = data.Length + 1;
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = content }));
        if (scenario == "over-budget") client.MaxResponseContentBufferSize = zip.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        if (accepted)
            Assert.Equal(zip, await BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        else
            await Assert.ThrowsAsync<LocalAiException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));

        if (scenario is "accepted" or "no-content" or "partial" or "range-under-200" or
            "json-under-200" or "no-type" or "wrong-type" or "over-budget")
            Assert.Equal(0, content.Reads);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task RejectionDoesNotReadOrEchoItsBody()
    {
        using var content = new FixtureContent("PRIVATE DETAIL"u8.ToArray());
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        var error = await Assert.ThrowsAsync<LocalAiException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("PRIVATE DETAIL", error.Message);
        Assert.Equal(0, content.Reads);
    }

    [Fact]
    public async Task CallerCancellationDuringBodyDoesNotReturnBytes()
    {
        using var cts = new CancellationTokenSource();
        using var content = new FixtureContent(CreateZip(false), onRead: cts.Cancel);
        content.Headers.ContentType = new("application/zip");
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackupClient.SendExportForArchiveAsync(client, request, cts.Token));
        Assert.Equal(1, content.Reads);
    }

    [Fact]
    public async Task UndeclaredOversizeBodyCannotReturnBytes()
    {
        byte[] zip = CreateZip(false);
        using var content = new FixtureContent(zip, withoutLength: true);
        content.Headers.ContentType = new("application/zip");
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        client.MaxResponseContentBufferSize = zip.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        await Assert.ThrowsAsync<HttpRequestException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        Assert.Equal(1, content.Reads);
    }

    [Theory]
    [InlineData("declared", true)]
    [InlineData("chunked", true)]
    [InlineData("maximum-comment", true)]
    [InlineData("truncated", false)]
    [InlineData("extra", false)]
    [InlineData("over-budget", false)]
    [InlineData("wrong-type", false)]
    [InlineData("range-under-200", false)]
    [InlineData("partial", false)]
    public async Task Private_stage_admits_only_a_complete_bounded_fragmented_export(string scenario, bool accepted)
    {
        byte[] zip = CreateZip(false);
        if (scenario == "maximum-comment")
        {
            using var commented = new MemoryStream();
            using (var archive = new ZipArchive(commented, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.Comment = new string('x', ushort.MaxValue);
                using Stream entry = archive.CreateEntry("manifest.json").Open();
                entry.Write("{}"u8);
            }
            zip = commented.ToArray();
        }
        byte[] wire = scenario switch
        {
            "truncated" => zip[..^1],
            "extra" => [.. zip, 42],
            _ => zip
        };
        using var fragment = new FragmentedExport(wire);
        using var content = new StreamContent(fragment);
        content.Headers.ContentType = new(scenario == "wrong-type" ? "application/json" : "application/zip");
        if (scenario is "declared" or "truncated") content.Headers.ContentLength = zip.Length;
        if (scenario == "range-under-200") content.Headers.ContentRange = new(0, wire.Length - 1, wire.Length);
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(
            scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        using var stage = new MemoryStream();
        long limit = scenario == "over-budget" ? zip.Length - 1 : zip.Length + 16L;
        if (accepted)
        {
            long length = await BackupClient.SendExportToStageAsync(client, request, stage, default, limit);
            Assert.Equal(zip.LongLength, length);
            Assert.Equal(zip, stage.ToArray());
        }
        else
        {
            await Assert.ThrowsAsync<LocalAiException>(() => BackupClient.SendExportToStageAsync(client, request, stage, default, limit));
            Assert.True(stage.Length <= limit);
        }
    }

    [Theory]
    [InlineData("missing-directory")]
    [InlineData("directory-signature")]
    [InlineData("directory-offset")]
    [InlineData("directory-size")]
    [InlineData("separate-disks")]
    [InlineData("different-counts")]
    [InlineData("inconsistent-directory-count")]
    public async Task Matching_zip_magic_and_http_length_are_not_enough_to_offer_a_broken_directory(string fault)
    {
        byte[] zip = CreateZip(false);
        int end = zip.Length - 22;
        int directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 16));
        switch (fault)
        {
            case "missing-directory":
                zip = [.. zip.AsSpan(0, directory), .. zip.AsSpan(end)];
                break;
            case "directory-signature": zip[directory + 2] ^= 0xFF; break;
            case "directory-offset": zip[end + 16]++; break;
            case "directory-size": zip[end + 12]--; break;
            case "separate-disks": zip[end + 4] = 1; break;
            case "different-counts": zip[end + 8] = 2; break;
            case "inconsistent-directory-count": zip[end + 8] = zip[end + 10] = 2; break;
        }
        await AssertArchiveResponseAsync(zip, accepted: false);
    }

    [Fact]
    public async Task Real_zip64_archive_with_maximum_comment_requires_its_exact_locator()
    {
        // Use the actual .NET writer at its classic entry-count boundary, without
        // allocating multi-gigabyte staged bytes or invoking a backup import.
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.Comment = new string('x', ushort.MaxValue);
            for (int i = 0; i < ushort.MaxValue; i++)
                zip.CreateEntry(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        byte[] bytes = output.ToArray();
        int locator = bytes.Length - ushort.MaxValue - 22 - 20;
        Assert.Equal(0x07064b50U, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(locator)));
        await AssertArchiveResponseAsync(bytes, accepted: true);

        bytes[locator + 8] ^= 1;
        await AssertArchiveResponseAsync(bytes, accepted: false);
    }

    private static async Task AssertArchiveResponseAsync(byte[] wire, bool accepted)
    {
        using var client = Client((_, _) =>
        {
            var content = new ByteArrayContent(wire);
            content.Headers.ContentType = new("application/zip");
            content.Headers.ContentLength = wire.LongLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var bufferRequest = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        using var stage = new MemoryStream();
        if (accepted)
        {
            Assert.Equal(wire, await BackupClient.SendExportForArchiveAsync(client, bufferRequest, default));
            Assert.Equal(wire.LongLength, await BackupClient.SendExportToStageAsync(client, streamRequest, stage, default));
            Assert.Equal(wire.LongLength, stage.Position);
            Assert.Equal(wire, stage.ToArray());
        }
        else
        {
            Exception? buffered = await Record.ExceptionAsync(() =>
                BackupClient.SendExportForArchiveAsync(client, bufferRequest, default));
            Exception? streamed = await Record.ExceptionAsync(() =>
                BackupClient.SendExportToStageAsync(client, streamRequest, stage, default));
            Assert.True(buffered is LocalAiException && streamed is LocalAiException,
                $"Expected refusal in both export paths; buffered={buffered?.GetType().Name ?? "admitted"}, "
                + $"streamed={streamed?.GetType().Name ?? "admitted"}.");
        }
    }

    private sealed class FragmentedExport(byte[] bytes) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int length = Math.Min(Math.Min(buffer.Length, 1 + _offset % 17), bytes.Length - _offset);
            bytes.AsSpan(_offset, length).CopyTo(buffer);
            _offset += length;
            return length;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private static byte[] CreateZip(bool comment)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (comment) zip.Comment = "Synthetic ZIP comment";
            using var entry = zip.CreateEntry("manifest.json").Open();
            entry.Write("{}"u8);
        }
        return output.ToArray();
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new InertHandler(send));

    private sealed class InertHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class FixtureContent(byte[] bytes, bool withoutLength = false, Action? onRead = null) : HttpContent
    {
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return !withoutLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Reads++;
            onRead?.Invoke();
            await stream.WriteAsync(bytes, cancellationToken);
        }
    }
}
