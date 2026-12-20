using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryExportBodyTests
{
    [Theory]
    [InlineData("whole", true)]
    [InlineData("partial", false)]
    [InlineData("redirect", false)]
    [InlineData("range", false)]
    [InlineData("encoding", false)]
    [InlineData("chunked", false)]
    [InlineData("double-length", false)]
    [InlineData("combined-length", false)]
    [InlineData("double-digest", false)]
    [InlineData("missing-length", false)]
    [InlineData("too-large", false)]
    public void Montage_requires_one_whole_bounded_unencoded_response(string variant, bool expected)
    {
        byte[] bytes = Envelope(false);
        using var response = new HttpResponseMessage(variant == "partial" ? HttpStatusCode.PartialContent
            : variant == "redirect" ? HttpStatusCode.TemporaryRedirect : HttpStatusCode.OK)
        { Content = new StreamContent(new MemoryStream(bytes)) };
        response.Content.Headers.TryAddWithoutValidation("Content-Type", "video/mp4");
        if (variant != "missing-length")
            response.Content.Headers.TryAddWithoutValidation("Content-Length", variant == "double-length"
                ? ["52", "52"] : [variant == "combined-length" ? "52, 52"
                    : variant == "too-large" ? "134217729" : bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        response.Headers.TryAddWithoutValidation("X-PaRuX-Story-SHA256",
            variant == "double-digest" ? [digest, digest] : [digest]);
        if (variant == "range") response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-51/52");
        if (variant == "encoding") response.Content.Headers.TryAddWithoutValidation("Content-Encoding", "identity");
        if (variant == "chunked") response.Headers.TransferEncodingChunked = true;
        var receipt = StoryExportBody.ReadReceipt(response);
        Assert.Equal(expected, receipt is not null);
        if (receipt is not null) Assert.Equal((bytes.LongLength, digest), (receipt.Length, receipt.Digest));
    }

    [Theory]
    [InlineData("exact", 1)]
    [InlineData("changed", 0)]
    [InlineData("retired-during-read", 0)]
    [InlineData("retired-before-open", 0)]
    public async Task Ordinary_history_share_requires_exact_reopened_bytes_and_current_visit(string variant, int expected)
    {
        byte[] bytes = Envelope(false);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        using var root = new TemporaryFolder();
        string path = Path.Combine(root.FullName, "montage.mp4");
        // Close attempt staging before allowing the separate read-only share lease.
        using (var stage = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            stage.Write(bytes);
        if (variant == "changed")
        {
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
        }
        int opened = 0, shared = 0;
        await StoryExportBody.ShareCommittedAsync(() =>
        {
            opened++;
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }, bytes.Length, digest, () => variant != "retired-before-open"
              && (variant != "retired-during-read" || opened == 0),
            () => { shared++; return Task.CompletedTask; });
        Assert.Equal(expected, shared);
        Assert.Equal(variant == "retired-before-open" ? 0 : 1, opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copies_only_the_exact_bounded_plausible_envelope(bool extended)
    {
        byte[] bytes = Envelope(extended);
        using var staging = new MemoryStream();
        Assert.True(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, bytes.Length, SHA256.HashData(bytes), default));
        Assert.Equal(bytes, staging.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(19)]
    [InlineData(48)]
    [InlineData(52)]
    public async Task A_correct_digest_does_not_admit_an_invalid_first_box(int declared)
    {
        byte[] bytes = Envelope(false);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)declared);
        using var staging = new MemoryStream();
        Assert.False(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, bytes.Length, SHA256.HashData(bytes), default));
        Assert.Empty(staging.ToArray());
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task Rejects_a_short_long_or_wrong_digest_body(int bodyDelta, bool wrongDigest)
    {
        byte[] bytes = Envelope(true);
        int announcedLength = bytes.Length;
        Array.Resize(ref bytes, announcedLength + bodyDelta);
        byte[] digest = SHA256.HashData(bytes);
        if (wrongDigest) digest[0] ^= 1;
        using var staging = new MemoryStream();
        Assert.False(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, announcedLength, digest, default));
    }

    [Fact]
    public async Task Cancellation_or_oversized_declaration_never_admits_any_bytes()
    {
        byte[] bytes = Envelope(true), digest = SHA256.HashData(bytes);
        using var staging = new MemoryStream();
        Assert.False(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, StoryExportBody.MaximumBytes + 1, digest, default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, bytes.Length, digest, new CancellationToken(true)));
        Assert.Empty(staging.ToArray());
    }

    [Theory]
    [InlineData("no-movie")]
    [InlineData("no-media")]
    [InlineData("duplicate-file-type")]
    [InlineData("unbounded-media")]
    [InlineData("truncated-media")]
    [InlineData("trailing-byte")]
    public async Task Valid_digest_does_not_authorize_an_incomplete_container(string fault)
    {
        byte[] bytes = Envelope(false);
        switch (fault)
        {
            case "no-movie": "free"u8.CopyTo(bytes.AsSpan(28)); break;
            case "no-media": "free"u8.CopyTo(bytes.AsSpan(44)); break;
            case "duplicate-file-type": "ftyp"u8.CopyTo(bytes.AsSpan(28)); break;
            case "unbounded-media": BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(40), 0); break;
            case "truncated-media": BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(40), 13); break;
            case "trailing-byte": Array.Resize(ref bytes, bytes.Length + 1); break;
        }

        using var staging = new MemoryStream();
        Assert.False(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes),
            staging, bytes.Length, SHA256.HashData(bytes), default));
    }

    [Fact]
    public async Task Verifies_a_complete_container_on_the_same_exclusive_file_handle()
    {
        byte[] bytes = Envelope(false);
        using var folder = new TemporaryFolder();
        string path = Path.Combine(folder.FullName, "story.partial");
        await using var staging = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
        Assert.True(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging,
            bytes.Length, SHA256.HashData(bytes), default));
        staging.Position = 0;
        var actual = new byte[bytes.Length];
        await staging.ReadExactlyAsync(actual);
        Assert.Equal(bytes, actual);
    }

    [Theory]
    [InlineData("declared-tracks", true)]
    [InlineData("extended-audio", true)]
    [InlineData("missing-audio", false)]
    [InlineData("missing-video", false)]
    [InlineData("wrong-level-handler", false)]
    [InlineData("malformed-sibling-boundary", false)]
    [InlineData("short-handler", false)]
    [InlineData("duplicate-handler", false)]
    [InlineData("duplicate-audio-track", false)]
    [InlineData("too-many-movie-children", false)]
    public async Task Narrated_export_attests_declared_tracks_in_the_exact_staged_bytes(string variant, bool expected)
    {
        byte[] audio = Handler("soun"u8, extended: variant == "extended-audio");
        byte[] video = Track(Handler("vide"u8));
        byte[] sound = Track(audio);
        byte[] children = variant switch
        {
            "missing-audio" => video,
            "missing-video" => sound,
            "wrong-level-handler" => [.. video, .. audio],
            "malformed-sibling-boundary" => [.. video, .. Overrun(sound)],
            "short-handler" => [.. video, .. Track(Box("hdlr"u8, audio[8..20]))],
            "duplicate-handler" => [.. video, .. Track([.. audio, .. audio])],
            "duplicate-audio-track" => [.. video, .. sound, .. sound],
            _ => [.. video, .. sound]
        };
        if (variant == "too-many-movie-children")
        {
            using var parts = new MemoryStream();
            parts.Write(children);
            byte[] emptyBox = Box("free"u8, []);
            for (int i = 0; i < 4096; i++) parts.Write(emptyBox);
            children = parts.ToArray();
        }
        byte[] bytes = [.. Envelope(false)[..24], .. Box("moov"u8, children), .. Envelope(false)[40..]];
        byte[] digest = SHA256.HashData(bytes);
        using var output = new MemoryStream();
        Assert.Equal(expected, await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), output, bytes.Length,
            digest, default, requireNarration: true));
        using var silent = new MemoryStream();
        Assert.True(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), silent, bytes.Length, digest, default));
        Assert.Equal(bytes, silent.ToArray());

        static byte[] Overrun(byte[] track)
        {
            // The hdlr box must not cross its mdia end, even if the file has bytes after moov.
            BinaryPrimitives.WriteUInt32BigEndian(track.AsSpan(16), 33u);
            return track;
        }
    }

    private static byte[] Track(byte[] mediaChildren) => Box("trak"u8, Box("mdia"u8, mediaChildren));

    private static byte[] Handler(ReadOnlySpan<byte> type, bool extended = false)
    {
        byte[] payload = new byte[24];
        type.CopyTo(payload.AsSpan(8));
        return Box("hdlr"u8, payload, extended);
    }

    private static byte[] Box(ReadOnlySpan<byte> type, byte[] payload, bool extended = false)
    {
        int headerSize = extended ? 16 : 8;
        byte[] bytes = new byte[headerSize + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, extended ? 1u : (uint)bytes.Length);
        type.CopyTo(bytes.AsSpan(4, 4));
        if (extended) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8), (ulong)bytes.Length);
        payload.CopyTo(bytes, headerSize);
        return bytes;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("parux-story-envelope-");
        public string FullName => _folder.FullName;
        public void Dispose() => _folder.Delete(recursive: true);
    }

    private static byte[] Envelope(bool extended)
    {
        byte[] bytes = new byte[52];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, extended ? 1u : 24u);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        if (extended) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8), 24);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), 16);
        "moov"u8.CopyTo(bytes.AsSpan(28));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(40), 12);
        "mdat"u8.CopyTo(bytes.AsSpan(44));
        return bytes;
    }
}
