using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerRecordProjectionTests
{
    [Fact]
    public async Task Ordinary_non_solid_7z_keeps_exact_typed_member_order_through_the_fake_lease()
    {
        using MemoryStream nested = new();
        using (var zip = new ZipArchive(nested, ZipArchiveMode.Create, leaveOpen: true))
        using (var text = new StreamWriter(zip.CreateEntry("docs/minutes.txt").Open()))
            text.Write("Nested meeting notes.");

        using MemoryStream file = new();
        using (var writer = new SevenZipWriter(file, new SevenZipWriterOptions()))
        {
            WriteMember(writer, "bundle.zip!docs/minutes.txt", Encoding.UTF8.GetBytes("Literal meeting notes."));
            WriteMember(writer, "bundle.zip", nested.ToArray());
        }
        byte[] archive = file.ToArray();
        using (var metadata = ArchiveFactory.OpenArchive(new MemoryStream(archive, writable: false)))
        {
            Assert.IsType<SevenZipArchive>(metadata);
            Assert.False(metadata.IsSolid);
        }
        using var read = new MemoryStream(archive, writable: false);
        var sink = new ExtractionSink(new ExtractionLimits(MaxCharacters: 4096), default);
        new ArchiveExtractor().Read(read, "fixture.7z", sink);
        ExtractedDocument document = sink.Build("fixture.7z", ArchiveExtractor.CurrentName);
        Assert.Contains(document.Segments, part => part.Position.ArchiveMemberPath.IsDefaultOrEmpty);

        byte[] bytes = await Wire(document);
        using var lease = new InertLease(bytes, failCleanup: false);
        var published = await new ArchiveWorkerAdmission().AdmitAsync(lease.Identity, lease, default);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Published, published.Status);
        Assert.Equal(ArchiveWorkerStatus.Complete, published.WorkerStatus);
        Assert.Equal(1, lease.CleanupCalls);
        Assert.Collection(published.Records,
            literal =>
            {
                Assert.Equal(new ArchiveWorkerMemberPath("bundle.zip!docs/minutes.txt"), literal.MemberPath);
                Assert.Equal("Literal meeting notes.", literal.Text);
            },
            nestedRecord =>
            {
                Assert.Equal(new ArchiveWorkerMemberPath("bundle.zip", "docs/minutes.txt"), nestedRecord.MemberPath);
                Assert.Equal("Nested meeting notes.", nestedRecord.Text);
            });

        using var unconfirmed = new InertLease(bytes, failCleanup: true);
        var discarded = await new ArchiveWorkerAdmission().AdmitAsync(unconfirmed.Identity, unconfirmed, default);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, discarded.Status);
        Assert.Empty(discarded.Records);
    }

    [Fact]
    public async Task A_frame_or_total_budget_limit_reports_truncation_and_keeps_only_ordered_prefix_records()
    {
        var document = MakeDocument([Part("start.txt", "In scope."),
            Part("lengthy.txt", new string('文', ArchiveWorkerProtocol.MaxFrameBytes / 3 + 1)), Part("later.txt", "Not emitted.")]);
        var frameLimit = await Read(document);
        Assert.Equal(ArchiveWorkerStatus.Truncated, frameLimit.Status);
        Assert.Equal("start.txt", Assert.Single(frameLimit.Records).MemberPath.Member);

        const int longRecordChars = 120 * 1024;
        string body = new('a', longRecordChars);
        var segments = Enumerable.Range(0, 40).Select(i => Part($"notes-{i}.txt", body)).ToArray();
        var totalLimit = await Read(MakeDocument(segments));
        Assert.Equal(ArchiveWorkerStatus.Truncated, totalLimit.Status);
        Assert.InRange(totalLimit.Records.Count, 1, segments.Length - 1);
        Assert.Equal(Enumerable.Range(0, totalLimit.Records.Count).Select(i => $"notes-{i}.txt"),
            totalLimit.Records.Select(record => record.MemberPath.Member));
    }

    [Fact]
    public async Task Over_record_budget_is_reported_without_silently_completing()
    {
        var segments = Enumerable.Range(0, ArchiveWorkerProtocol.MaxRecords + 1)
            .Select(i => Part($"notes-{i}.txt", "Note.")).ToArray();
        var output = await Read(MakeDocument(segments));
        Assert.Equal(ArchiveWorkerStatus.Truncated, output.Status);
        Assert.Equal(ArchiveWorkerProtocol.MaxRecords, output.Records.Count);
        Assert.Equal($"notes-{ArchiveWorkerProtocol.MaxRecords - 1}.txt", output.Records[^1].MemberPath.Member);
    }

    [Fact]
    public async Task Too_many_unpositioned_segments_stop_before_a_later_member()
    {
        var listing = new DocumentSegment("Unpositioned attachment listing.", new DocumentPosition());
        var segments = Enumerable.Repeat(listing, 2 * ArchiveWorkerProtocol.MaxRecords)
            .Append(Part("late.txt", "A later ordinary member.")).ToArray();

        var output = await Read(MakeDocument(segments));
        Assert.Equal(ArchiveWorkerStatus.Truncated, output.Status);
        Assert.Empty(output.Records);
    }

    [Fact]
    public async Task Source_note_or_partial_status_cannot_turn_into_complete_and_failed_tier_cannot_export_text()
    {
        var document = MakeDocument([Part("notes.txt", "Notes.")]);
        Assert.Equal(ArchiveWorkerStatus.Truncated, (await Read(document with { Note = "Member could not be read." })).Status);
        Assert.Equal(ArchiveWorkerStatus.Truncated, (await Read(document with { Truncated = true })).Status);
        var failed = await Read(document with { Tier = DocumentTier.Failed });
        Assert.Equal(ArchiveWorkerStatus.Failed, failed.Status);
        Assert.Empty(failed.Records);
    }

    [Fact]
    public async Task A_canceled_projection_never_emits_a_frame()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveWorkerRecordProjection.WriteAsync(output, MakeDocument([Part("notes.txt", "Notes.")]), stop.Token));
        Assert.Equal(0L, output.Length);
    }

    private static void WriteMember(SevenZipWriter writer, string name, byte[] contents)
    {
        using var member = new MemoryStream(contents, writable: false);
        writer.Write(name, member, modificationTime: null);
    }

    private static ExtractedDocument MakeDocument(IReadOnlyList<DocumentSegment> segments) =>
        new("private-source.7z", DocumentTier.Structured, segments, false, null, ArchiveExtractor.CurrentName);

    private static DocumentSegment Part(string file, string body) =>
        new(body, new DocumentPosition(Heading: "Only for display") { ArchiveMemberPath = [file] });

    private static async Task<byte[]> Wire(ExtractedDocument document)
    {
        using var output = new MemoryStream();
        await ArchiveWorkerRecordProjection.WriteAsync(output, document, default);
        Assert.InRange(output.Length, 1L, ArchiveWorkerProtocol.MaxTotalBytes);
        return output.ToArray();
    }

    private static async Task<ArchiveWorkerOutput> Read(ExtractedDocument document)
    {
        using var input = new MemoryStream(await Wire(document), writable: false);
        return await ArchiveWorkerProtocol.ReadAsync(input, default);
    }

    private sealed class InertLease(byte[] bytes, bool failCleanup) : IArchiveWorkerLease, IDisposable
    {
        public Guid Identity { get; } = Guid.NewGuid();
        public Stream Output { get; } = new MemoryStream(bytes, writable: false);
        public int CleanupCalls { get; private set; }
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        public Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken)
        {
            CleanupCalls++;
            Assert.False(stop);
            return failCleanup ? Task.FromException(new IOException("Fixture cleanup unconfirmed.")) : Task.CompletedTask;
        }

        public void Dispose() => Output.Dispose();
    }
}
