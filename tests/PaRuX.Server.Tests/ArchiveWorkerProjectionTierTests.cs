using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerProjectionTierTests
{
    [Theory]
    [InlineData(DocumentTier.MetadataOnly, false)]
    [InlineData(DocumentTier.MetadataOnly, true)]
    [InlineData(DocumentTier.Failed, true)]
    [InlineData((DocumentTier)99, true)]
    public async Task Unreadable_source_cannot_export_records_or_attest_complete(DocumentTier tier, bool hasSegment)
    {
        DocumentSegment[] segments = hasSegment
            ? [new("Listing entry.", new DocumentPosition { ArchiveMemberPath = ["notes.txt"] })]
            : [];
        var output = await RoundTrip(tier, segments);
        Assert.Equal(ArchiveWorkerStatus.Failed, output.Status);
        Assert.Empty(output.Records);
    }

    [Theory]
    [InlineData(DocumentTier.Text)]
    [InlineData(DocumentTier.Structured)]
    public async Task Readable_source_retains_typed_records(DocumentTier tier)
    {
        var output = await RoundTrip(tier, [new("Meeting notes.", new DocumentPosition { ArchiveMemberPath = ["notes.txt"] })]);
        Assert.Equal(ArchiveWorkerStatus.Complete, output.Status);
        Assert.Equal("Meeting notes.", Assert.Single(output.Records).Text);
    }

    [Fact]
    public async Task Empty_but_readable_source_can_complete_without_records()
    {
        var output = await RoundTrip(DocumentTier.Structured, []);
        Assert.Equal(ArchiveWorkerStatus.Complete, output.Status);
        Assert.Empty(output.Records);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Single_frame_limit_uses_exact_typed_wire_length(bool nested, int excess)
    {
        DocumentPosition position = new() { ArchiveMemberPath = nested ? ["z", "a"] : ["a"] };
        int overhead = nested ? 16 : 11; // kind + count + length fields + actual ASCII member bytes
        string body = new('x', ArchiveWorkerProtocol.MaxFrameBytes - overhead + excess);
        var output = await RoundTrip(DocumentTier.Structured, [new(body, position)]);
        Assert.Equal(excess == 0 ? ArchiveWorkerStatus.Complete : ArchiveWorkerStatus.Truncated, output.Status);
        if (excess == 0) Assert.Equal(body, Assert.Single(output.Records).Text);
        else Assert.Empty(output.Records);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Total_limit_accounts_for_exact_preamble_frames_and_terminal(int excess)
    {
        DocumentPosition position = new() { ArchiveMemberPath = ["a"] };
        int fullText = ArchiveWorkerProtocol.MaxFrameBytes - 11;
        string maximal = new('x', fullText);
        var segments = Enumerable.Repeat(new DocumentSegment(maximal, position), 15).ToList();
        // Five-byte preamble, six-byte terminal, and four-byte prefix per text frame.
        int lastText = ArchiveWorkerProtocol.MaxTotalBytes - 11 -
            15 * (4 + ArchiveWorkerProtocol.MaxFrameBytes) - 4 - 11;
        segments.Add(new(new string('y', lastText + excess), position));
        var output = await RoundTrip(DocumentTier.Structured, segments);
        Assert.Equal(excess == 0 ? ArchiveWorkerStatus.Complete : ArchiveWorkerStatus.Truncated, output.Status);
        Assert.Equal(excess == 0 ? 16 : 15, output.Records.Count);
        if (excess == 0) Assert.Equal(lastText, output.Records[^1].Text.Length);
    }

    private static async Task<ArchiveWorkerOutput> RoundTrip(DocumentTier tier, IReadOnlyList<DocumentSegment> segments)
    {
        using var wire = new MemoryStream();
        await ArchiveWorkerRecordProjection.WriteAsync(wire, new("fixture.7z", tier, segments, false, null, null), default);
        wire.Position = 0;
        return await ArchiveWorkerProtocol.ReadAsync(wire, default);
    }
}
