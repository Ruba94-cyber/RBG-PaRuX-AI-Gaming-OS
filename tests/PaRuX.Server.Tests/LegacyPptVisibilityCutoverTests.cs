using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptVisibilityCutoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-ppt-visible-direct-").FullName;
    private string Database => Path.Combine(_root, "knowledge.db");

    [Fact]
    public async Task Concurrent_direct_reads_never_borrow_slides_from_another_file()
    {
        var names = new[] { "winterterm", "summerterm" };
        var paths = names.Select(name =>
            Save(name + ".ppt", LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: name))).ToArray();
        using var admission = new Barrier(2);
        var workers = Enumerable.Range(0, 2).Select(worker => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                Assert.True(admission.SignalAndWait(TimeSpan.FromSeconds(10)));
                var document = StructuredDocumentExtractor.Extract(paths[worker]);
                AssertDirectSlides(document, names[worker], "last");
                Assert.DoesNotContain(names[1 - worker], document.FullText);
                Assert.DoesNotContain("withhold", document.FullText);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths[worker]))), document.ProvenSnapshotSha256);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        await Task.WhenAll(workers);
    }

    [Fact]
    public void A_regular_FAT_direct_deck_emits_visible_text_with_true_ordinals_and_no_fallback()
    {
        string path = Save("workshop.ppt", LegacyPptCfbStreamProofTests.RegularAuthoredContainer());
        var exact = StructuredDocumentExtractor.Extract(path);
        AssertDirectSlides(exact, "first visible", "last visible");
        Assert.DoesNotContain("not shown", exact.FullText);
        var limited = StructuredDocumentExtractor.Extract(path, new ExtractionLimits(MaxCharacters: 24));
        AssertMetadataOnly(limited);
        Assert.True(limited.Truncated);
        Assert.DoesNotContain("first visible", limited.FullText);
        Assert.DoesNotContain("last visible", limited.FullText);
    }

    [Fact]
    public void Unsupported_current_slides_keep_only_file_metadata()
    {
        string path = Save("workshop.ppt", LegacyPptCfbStreamProofTests.MixedAuthoredContainer(unsupportedLast: true));
        var document = StructuredDocumentExtractor.Extract(path);
        AssertMetadataOnly(document);
        Assert.Contains("workshop.ppt", document.FullText);
        Assert.DoesNotContain("first", document.FullText);
        Assert.DoesNotContain("withhold", document.FullText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mail_with_a_legacy_deck_indexes_only_proven_attachment_text(bool nestedInArchive)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.RegularAuthoredContainer();
        string mail = PresentationAttachmentVisibilityTests.OrdinaryMessage(deck, "training.ppt");
        string path = Path.Combine(_root, nestedInArchive ? "bundle.zip" : "message.eml");
        if (nestedInArchive)
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("lesson.eml").Open());
            writer.Write(mail);
        }
        else File.WriteAllText(path, mail);

        var result = StructuredDocumentExtractor.Extract(path);
        Assert.Equal(nestedInArchive ? ArchiveExtractor.CurrentName : EmailExtractor.CurrentName, result.Extractor);
        Assert.Contains("Ordinary mail introduction", result.FullText);
        Assert.Contains("first visible", result.FullText);
        Assert.Contains("last visible", result.FullText);
        Assert.DoesNotContain("not shown", result.FullText);
    }

    [Fact]
    public void Outlook_attachment_projection_uses_the_same_legacy_visibility_proof()
    {
        var limits = ExtractionLimits.Default;
        var sink = new AutomotiveSink(limits);
        MsgExtractor.IndexAttachment("training.ppt", LegacyPptCfbStreamProofTests.RegularAuthoredContainer(),
            "message", sink, limits, CancellationToken.None, []);
        var result = sink.Build("message.msg", MsgExtractor.CurrentName, null);
        Assert.Contains("first visible", result.FullText);
        Assert.Contains("last visible", result.FullText);
        Assert.DoesNotContain("not shown", result.FullText);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Withheld_direct_rows_rebuild_on_explicit_scan_and_remain_findable_by_metadata(bool moved, bool proven)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "folder")).FullName;
        string path = Path.Combine(source, "lesson.ppt");
        File.WriteAllBytes(path, LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "oldbody"));
        long id;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("local", source)).Indexed);
            id = Assert.Single(seed.FindFiles("lesson.ppt", ["local"])).Id;
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE kn_files SET extractor=$prior WHERE id=$id;";
            cmd.Parameters.AddWithValue("$prior", LegacyPptExtractor.PriorName);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        if (moved)
        {
            string destination = Path.Combine(source, "relocated.ppt");
            File.Move(path, destination);
            path = destination;
        }
        if (!proven) File.WriteAllText(path, "ordinary file without a PowerPoint container");

        using var current = new KnowledgeIndex(Database);
        Assert.True(current.HasWithheldPresentationRows("local"));
        Assert.Empty(current.GetPassages(id));
        Assert.Empty(current.Search("oldbody", KnowledgeSearchMode.Lexical, sourceIds: ["local"]));
        var progress = await current.IndexFolderAsync("local", source);
        Assert.False(current.HasWithheldPresentationRows("local"));
        Assert.Equal(0, progress.Renamed);
        var currentFile = Assert.Single(current.FindFiles(Path.GetFileName(path), ["local"]));
        if (proven)
        {
            Assert.Equal(1, progress.Indexed);
            var hit = Assert.Single(current.Search("oldbody", KnowledgeSearchMode.Lexical, sourceIds: ["local"]));
            Assert.Equal(path, hit.FilePath);
            Assert.Equal(1, hit.Position.Slide);
            Assert.Empty(hit.Position.ArchiveMemberPath);
        }
        else
        {
            Assert.Equal(1, progress.MetadataOnly);
            Assert.Empty(current.Search("oldbody", KnowledgeSearchMode.Lexical, sourceIds: ["local"]));
            Assert.All(current.GetPassages(currentFile.Id), passage => Assert.Null(passage.Position.Slide));
        }
    }

    [Fact]
    public async Task Same_size_direct_edit_between_hash_and_read_never_publishes_a_mismatched_snapshot()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "folder")).FullName;
        string path = Path.Combine(source, "lesson.ppt");
        byte[] original = LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "beforebody");
        byte[] changed = LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "latestbody");
        Assert.Equal(original.Length, changed.Length);
        File.WriteAllBytes(path, original);
        using var current = new KnowledgeIndex(Database);
        int reads = 0;
        current.InitialHashReadForTests = _ =>
        {
            if (++reads == 1) File.WriteAllBytes(path, changed);
        };
        var interrupted = await current.IndexFolderAsync("local", source, control: new IndexControl());
        current.InitialHashReadForTests = null;
        Assert.Equal(1, reads);
        Assert.Equal(1, interrupted.Failed);
        Assert.Empty(current.FindFiles("lesson.ppt", ["local"]));
        Assert.Contains(current.Problems("local"), problem => problem.Kind == "changed");

        Assert.Equal(1, (await current.IndexFolderAsync("local", source)).Indexed);
        Assert.Empty(current.Search("beforebody", KnowledgeSearchMode.Lexical, sourceIds: ["local"]));
        Assert.Equal(1, Assert.Single(current.Search("latestbody", KnowledgeSearchMode.Lexical, sourceIds: ["local"])).Position.Slide);
    }

    private static void AssertDirectSlides(ExtractedDocument document, string first, string last)
    {
        Assert.Equal(LegacyPptExtractor.CurrentName, document.Extractor);
        Assert.Equal(DocumentTier.Structured, document.Tier);
        Assert.Collection(document.Segments,
            opening => AssertSlide(opening, 1, first, 0),
            closing => AssertSlide(closing, 3, last, first.Length + 1));
    }

    private static void AssertSlide(DocumentSegment segment, int ordinal, string text, long offset)
    {
        Assert.Equal(text, segment.Text);
        Assert.Equal(ordinal, segment.Position.Slide);
        Assert.Equal(offset, segment.Position.CharOffset);
        Assert.Empty(segment.Position.ArchiveMemberPath);
    }

    private static void AssertMetadataOnly(ExtractedDocument document)
    {
        Assert.Equal(LegacyPptExtractor.CurrentName, document.Extractor);
        Assert.Equal(DocumentTier.MetadataOnly, document.Tier);
        Assert.Null(document.ProvenSnapshotSha256);
        Assert.All(document.Segments, s => Assert.Null(s.Position.Slide));
    }

    private string Save(string name, byte[] data)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
