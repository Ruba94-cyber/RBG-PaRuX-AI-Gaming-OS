using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryExportBodyTests
{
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
