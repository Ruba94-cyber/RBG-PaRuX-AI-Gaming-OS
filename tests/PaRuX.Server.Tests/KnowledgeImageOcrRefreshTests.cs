using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeImageOcrRefreshTests : IDisposable
{
    private const string Query = "ventilation";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-image-ocr-refresh-" + Guid.NewGuid().ToString("N"));
    private string Docs => Path.Combine(_root, "docs");
    private string Database => Path.Combine(_root, "knowledge.db");

    private string Image(string name)
    {
        Directory.CreateDirectory(Docs);
        string path = Path.Combine(Docs, name);
        // Synthetic image bytes; the recording engine does not exercise a native decoder.
        File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        return path;
    }

    private static KnowledgeIndexOptions Options(IOcrEngine? ocr) => new()
    {
        ThrottleMilliseconds = 0,
        Limits = ExtractionLimits.Default with { Ocr = ocr }
    };

    [Theory]
    [InlineData(".jpeg")]
    [InlineData(".bmp")]
    [InlineData(".gif")]
    [InlineData(".tif")]
    [InlineData(".jpg")]
    [InlineData(".tiff")]
    public async Task Settings_changes_refresh_unchanged_supported_images(string extension)
    {
        string path = Image("panel" + extension);
        var engine = new RecordingOcr();
        using var index = new KnowledgeIndex(Database, Options(null));
        await index.IndexFolderAsync("one", Docs);
        Assert.Empty(index.Search(Query, KnowledgeSearchMode.Keyword));
        index.UpdateOptions(Options(engine));
        await index.IndexFolderAsync("one", Docs);
        Assert.Equal(path, Assert.Single(engine.Paths));
        KnowledgeHit hit = Assert.Single(index.Search(Query, KnowledgeSearchMode.Keyword));
        Assert.Equal(path, hit.FilePath);
        Assert.Equal("image text (OCR)", hit.Position.Heading);
        await index.IndexFolderAsync("one", Docs);
        Assert.Single(engine.Paths); // No repeated OCR with unchanged settings.
        index.UpdateOptions(Options(null));
        await index.IndexFolderAsync("one", Docs);
        Assert.Empty(index.Search(Query, KnowledgeSearchMode.Keyword));
        Assert.Single(engine.Paths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_source_move_with_changed_ocr_setting_does_not_reuse_the_old_projection(bool enable)
    {
        string before = Image("before.jpeg");
        var engine = new RecordingOcr();
        using var index = new KnowledgeIndex(Database, Options(enable ? null : engine));
        await index.IndexFolderAsync("one", Docs);
        string after = Path.Combine(Docs, "after.jpeg");
        File.Move(before, after);
        index.UpdateOptions(Options(enable ? engine : null));
        await index.IndexFolderAsync("one", Docs);
        if (enable)
        {
            Assert.Equal(after, Assert.Single(index.Search(Query, KnowledgeSearchMode.Keyword)).FilePath);
            Assert.Equal(after, Assert.Single(engine.Paths));
        }
        else
        {
            Assert.Empty(index.Search(Query, KnowledgeSearchMode.Keyword));
            Assert.Equal(before, Assert.Single(engine.Paths));
        }
    }

    [Fact]
    public async Task Legacy_text_bearing_image_mislabeled_as_ocr_off_is_removed_from_search_on_update()
    {
        Image("panel.jpeg");
        var engine = new RecordingOcr();
        using var index = new KnowledgeIndex(Database, Options(engine));
        await index.IndexFolderAsync("one", Docs);
        using (var sqlite = new SqliteConnection("Data Source=" + Database))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE kn_files SET ocr_mode=0";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Single(index.Search(Query, KnowledgeSearchMode.Keyword));
        index.UpdateOptions(Options(null));
        await index.IndexFolderAsync("one", Docs);
        Assert.Empty(index.Search(Query, KnowledgeSearchMode.Keyword));
        Assert.Single(engine.Paths);
    }

    [Fact]
    public async Task Legacy_image_projection_does_not_follow_same_bytes_into_unsupported_type()
    {
        string before = Image("panel.jpeg");
        var engine = new RecordingOcr();
        using var index = new KnowledgeIndex(Database, Options(engine));
        await index.IndexFolderAsync("one", Docs);
        using (var sqlite = new SqliteConnection("Data Source=" + Database))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE kn_files SET ocr_mode=0";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Single(index.Search(Query, KnowledgeSearchMode.Keyword));
        string after = Path.Combine(Docs, "panel.bin");
        File.Move(before, after);
        await index.IndexFolderAsync("one", Docs);
        Assert.Equal(after, Assert.Single(index.FindFiles("panel.bin", ["one"])).Path);
        Assert.Empty(index.Search(Query, KnowledgeSearchMode.Keyword));
        Assert.Single(engine.Paths);
    }

    private sealed class RecordingOcr : IOcrEngine
    {
        public List<string> Paths { get; } = new();
        public string Name => "recording";
        public OcrAvailability CheckAvailability() => new(true, null, new[] { "en-US" });
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(path);
            return new(1, "ventilation control inspection", true);
        }
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct) =>
            throw new InvalidOperationException("The image fixture is not a PDF.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
