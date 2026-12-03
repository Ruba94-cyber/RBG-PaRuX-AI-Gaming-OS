using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveLegacyPowerPointSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-ppt-archive-search-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "knowledge.db");
    private const string Member = "training.ppt";
    private const string Archive = "lesson.zip";

    [Fact]
    public void Proven_root_archive_emits_visible_bodies_with_typed_member_and_live_slide_ordinals()
    {
        string path = CreateArchive(OrdinaryZip());
        var document = StructuredDocumentExtractor.Extract(path);
        Assert.Equal(ArchiveExtractor.CurrentName, document.Extractor);
        Assert.False(document.Truncated);
        Assert.Collection(document.Segments,
            first => AssertSlide(first, 1, "first"),
            last => AssertSlide(last, 3, "last"),
            listing =>
            {
                Assert.Equal(Member, listing.Text);
                Assert.Null(listing.Position.Slide);
                Assert.Empty(listing.Position.ArchiveMemberPath);
            });
    }

    [Fact]
    public void Low_character_budget_never_publishes_only_the_first_visible_slide()
    {
        string path = CreateArchive(OrdinaryZip());
        var result = StructuredDocumentExtractor.Extract(path, new ExtractionLimits(MaxCharacters: 17));
        Assert.True(result.Truncated);
        AssertListingOnly(result);
        var complete = StructuredDocumentExtractor.Extract(path,
            new ExtractionLimits(MaxCharacters: "first".Length + "last".Length + Member.Length + 3));
        Assert.False(complete.Truncated);
        Assert.Equal(2, complete.Segments.Count(s => s.Position.Slide.HasValue));
    }

    [Fact]
    public void Cancellation_during_the_snapshot_read_does_not_publish_a_slide_or_listing()
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnRead(OrdinaryZip(), cancellation);
        var sink = new ExtractionSink(ExtractionLimits.Default, cancellation.Token);
        Assert.Throws<OperationCanceledException>(() => new ArchiveExtractor().Read(input, Archive, sink));
        Assert.Equal(0, sink.SegmentCount);
        Assert.Null(sink.Prefix);
        Assert.Empty(sink.ArchiveMemberPath);
    }

    [Theory]
    [InlineData("unsupported-visible-drawing")]
    [InlineData("compressed")]
    [InlineData("nested")]
    public void Unsupported_archive_subsets_leave_the_legacy_member_listing_only(string kind)
    {
        byte[] zip = kind switch
        {
            "unsupported-visible-drawing" => LegacyPptStoredZipMemberProofTests.WriteZip(Member,
                LegacyPptCfbStreamProofTests.MixedAuthoredContainer(unsupportedLast: true)),
            "compressed" => Package(Member, LegacyPptCfbStreamProofTests.MixedAuthoredContainer()),
            "nested" => Package("child.zip", OrdinaryZip()),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        AssertListingOnly(StructuredDocumentExtractor.Extract(CreateArchive(zip)));
    }

    [Theory]
    [InlineData(false, ArchiveExtractor.PriorAttachmentName)]
    [InlineData(true, ArchiveExtractor.PriorAttachmentName)]
    [InlineData(false, ArchiveExtractor.PriorMiniLegacySlidesName)]
    [InlineData(true, ArchiveExtractor.PriorMiniLegacySlidesName)]
    [InlineData(false, ArchiveExtractor.PriorRegularLegacySlidesName)]
    [InlineData(true, ArchiveExtractor.PriorRegularLegacySlidesName)]
    public async Task Existing_archive_row_is_withheld_until_an_explicit_scan_rebuilds_typed_bodies(
        bool moved, string priorVersion)
    {
        byte[] bytes = priorVersion is ArchiveExtractor.PriorMiniLegacySlidesName or ArchiveExtractor.PriorRegularLegacySlidesName
            ? LegacyPptStoredZipMemberProofTests.WriteZip(Member, LegacyPptCfbStreamProofTests.RegularAuthoredContainer())
            : OrdinaryZip();
        string path = CreateArchive(bytes);
        string folder = Path.GetDirectoryName(path)!;
        long id;
        var limitedOptions = new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) };
        using (var seed = new KnowledgeIndex(Database, limitedOptions))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            id = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(id, priorVersion);

        using (var reopened = new KnowledgeIndex(Database))
        {
            Assert.True(reopened.HasWithheldArchiveRows("chosen"));
            Assert.Empty(reopened.GetPassages(id));
            Assert.Empty(reopened.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(id, Assert.Single(reopened.FindFiles(Archive, ["chosen"])).Id);
            Assert.Equal(priorVersion, ReadVersion(id));
        }
        if (moved)
        {
            string newPath = Path.Combine(folder, "moved.zip");
            File.Move(path, newPath);
            path = newPath;
        }

        using var refreshed = new KnowledgeIndex(Database);
        var result = await refreshed.IndexFolderAsync("chosen", folder);
        Assert.Equal(1, result.Indexed);
        Assert.Equal(0, result.Renamed);
        var first = Assert.Single(refreshed.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(1, first.Position.Slide);
        Assert.Equal(new[] { Member }, first.Position.ArchiveMemberPath);
        Assert.Equal(path, first.FilePath);
        var last = Assert.Single(refreshed.Search("last", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(3, last.Position.Slide);
        Assert.Empty(refreshed.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["other"]));
        Assert.Empty(refreshed.Search("withhold", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Empty(refreshed.Search("shown", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(refreshed.FindFiles(Path.GetFileName(path), ["chosen"])).Id));
        Assert.Equal(1, (await refreshed.IndexFolderAsync("chosen", folder)).Unchanged);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_size_edit_after_initial_hash_never_publishes_text_under_a_different_digest(bool priorV6Exists)
    {
        byte[] initial = OrdinaryZip();
        byte[] edited = LegacyPptStoredZipMemberProofTests.WriteZip(Member,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "fresh"));
        Assert.Equal(initial.Length, edited.Length);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(initial)), Convert.ToHexString(SHA256.HashData(edited)));
        string path = CreateArchive(initial);
        string folder = Path.GetDirectoryName(path)!;
        long? priorId = null;
        if (priorV6Exists)
        {
            using var seed = new KnowledgeIndex(Database,
                new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) });
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            priorId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
            SetExtractor(priorId.Value, ArchiveExtractor.PriorAttachmentName);
        }

        using var index = new KnowledgeIndex(Database);
        int reads = 0;
        index.InitialHashReadForTests = _ =>
        {
            if (++reads == 1) File.WriteAllBytes(path, edited);
        };
        var raced = await index.IndexFolderAsync("chosen", folder, control: new IndexControl());
        index.InitialHashReadForTests = null;
        Assert.Equal(1, reads);
        Assert.Equal(edited, File.ReadAllBytes(path));
        Assert.Equal(1, raced.Failed);
        Assert.Equal(0, raced.Indexed);
        Assert.Contains(index.Problems("chosen"), problem => problem.Kind == "changed");
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Empty(index.Search("fresh", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        if (priorId is { } retained)
        {
            Assert.Equal(ArchiveExtractor.PriorAttachmentName, ReadVersion(retained));
            Assert.True(index.HasWithheldArchiveRows("chosen"));
            Assert.Empty(index.GetPassages(retained));
        }
        else Assert.Empty(index.FindFiles(Archive, ["chosen"]));

        Assert.Equal(1, (await index.IndexFolderAsync("chosen", folder)).Indexed);
        var fresh = Assert.Single(index.Search("fresh", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(1, fresh.Position.Slide);
        Assert.Equal(new[] { Member }, fresh.Position.ArchiveMemberPath);
    }

    private static void AssertSlide(DocumentSegment segment, int ordinal, string text)
    {
        Assert.Equal(text, segment.Text);
        Assert.Equal(ordinal, segment.Position.Slide);
        Assert.Equal(Archive + "!" + Member, segment.Position.Heading);
        Assert.Equal(new[] { Member }, segment.Position.ArchiveMemberPath);
    }

    private static void AssertListingOnly(ExtractedDocument result)
    {
        Assert.Contains(Member, result.FullText);
        Assert.Contains("listed by name only", result.Note);
        Assert.DoesNotContain("first", result.FullText);
        Assert.DoesNotContain("last", result.FullText);
        Assert.DoesNotContain("withhold", result.FullText);
        Assert.All(result.Segments, segment => Assert.Null(segment.Position.Slide));
    }

    private sealed class CancelOnRead(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, Math.Min(count, 64));
            cancellation.Cancel();
            return read;
        }
    }

    private static byte[] OrdinaryZip() => LegacyPptStoredZipMemberProofTests.WriteZip(Member,
        LegacyPptCfbStreamProofTests.MixedAuthoredContainer());

    private static byte[] Package(string name, byte[] payload)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
            entry.Write(payload);
        return stream.ToArray();
    }

    private string CreateArchive(byte[] bytes)
    {
        string directory = Path.Combine(_root, "source");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Archive);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void SetExtractor(long id, string version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE kn_files SET extractor=$name WHERE id=$id;";
        command.Parameters.AddWithValue("$name", version);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private string ReadVersion(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT extractor FROM kn_files WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
