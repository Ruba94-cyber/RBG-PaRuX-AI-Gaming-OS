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

    private static async Task<ArchiveWorkerOutput> RoundTrip(DocumentTier tier, IReadOnlyList<DocumentSegment> segments)
    {
        using var wire = new MemoryStream();
        await ArchiveWorkerRecordProjection.WriteAsync(wire, new("fixture.7z", tier, segments, false, null, null), default);
        wire.Position = 0;
        return await ArchiveWorkerProtocol.ReadAsync(wire, default);
    }
}
