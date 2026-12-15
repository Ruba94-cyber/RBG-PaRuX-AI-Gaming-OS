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
    [InlineData(36)]
    [InlineData(40)]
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
        Array.Resize(ref bytes, bytes.Length + bodyDelta);
        byte[] digest = SHA256.HashData(bytes);
        if (wrongDigest) digest[0] ^= 1;
        using var staging = new MemoryStream();
        Assert.False(await StoryExportBody.TryCopyAsync(new MemoryStream(bytes), staging, 40, digest, default));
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

    private static byte[] Envelope(bool extended)
    {
        byte[] bytes = new byte[40];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, extended ? 1u : 24u);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        if (extended) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8), 24);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), 16);
        "free"u8.CopyTo(bytes.AsSpan(28));
        return bytes;
    }
}
