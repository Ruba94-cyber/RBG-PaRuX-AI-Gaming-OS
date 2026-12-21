using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MarkdownSetextCitationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-markdown-setext-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "knowledge.db");

    [Theory]
    [InlineData("\n", ".md")]
    [InlineData("\r\n", ".markdown")]
    [InlineData("\r", ".mkd")]
    public void Adjacent_simple_setext_headings_keep_the_same_section_hierarchy_as_atx(string newline, string ext)
    {
        var document = Read(ext, string.Join(newline,
            "Release Guide", "=======", "Readiness", "----",
            "readinessmarker", "", "Delivery Schedule", "   -----\t", "deliverymarker",
            "## Follow Up", "followupmarker", "", "Last ordinary paragraph"));
        Assert.Equal("Release Guide > Readiness", Header(document, "readinessmarker"));
        Assert.Equal("Release Guide > Delivery Schedule", Header(document, "deliverymarker"));
        Assert.Equal("Release Guide > Follow Up", Header(document, "followupmarker"));
        Assert.Equal("Release Guide > Follow Up", Header(document, "Last ordinary paragraph"));
    }

    [Fact]
    public void Unproved_rule_list_quote_fence_fragment_and_multiline_paragraphs_do_not_change_citations()
    {
        string longLine = new string('X', 256) + "Continuation";
        var document = Read(".md", string.Join('\n',
            "# Handbook", "", "- listmarker", "---", "", "> quotemarker", "===", "",
            "First paragraph line", "Second paragraph line", "---", "",
            "* * *", "rulemarker", "", "```markdown",
            "Example heading", "==========", "examplemarker", "```", "",
            longLine, "--------", "fragmentmarker", "",
            "Real heading", "-------", "realmarker"));
        foreach (string marker in new[] { "listmarker", "quotemarker", "rulemarker", "Second paragraph line", "fragmentmarker" })
            Assert.Equal("Handbook", Header(document, marker));
        Assert.Equal("Handbook > code (markdown)", Header(document, "examplemarker"));
        Assert.Equal("Handbook > Real heading", Header(document, "realmarker"));
    }

    [Theory]
    [InlineData("<script>")]
    [InlineData("<!-- opaque block")]
    [InlineData("   <section>")]
    public void An_opaque_HTML_block_does_not_supply_setext_heading_evidence(string opener)
    {
        var document = Read(".md", "# Handbook\n" + opener + "\n\nFake section\n===\nopaquemarker\n");
        Assert.Equal("Handbook", Header(document, "opaquemarker"));
        Assert.Equal("Handbook", Header(document, "Fake section"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Named_excerpt_in_actual_SQLite_keeps_the_new_heading_after_reopening_and_legacy_refresh(bool changed)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "documents")).FullName;
        string file = Path.Combine(folder, "handbook.md");
        File.WriteAllText(file, "# Baseline\n\nRelease Notes\n===\nReadiness\n---\nreadinessfixturetoken\n");
        KnowledgeIndexOptions options = new() { EmbedChunks = false, ThrottleMilliseconds = 0 };
        long identifier;
        using (var cold = new KnowledgeIndex(Database, options))
        {
            Assert.Equal(1, (await cold.IndexFolderAsync("fixture", folder)).Indexed);
            identifier = Assert.Single(cold.FindFiles("handbook.md", ["fixture"])).Id;
            var hit = Assert.Single(cold.Search("readinessfixturetoken", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
            Assert.Equal("Release Notes > Readiness", hit.Position.Heading);
        }

        string prior = "Old heading";
        using (var connection = Open())
        {
            using var seed = connection.CreateCommand();
            seed.CommandText = "UPDATE kn_files SET extractor='markdown'; UPDATE kn_chunks SET heading=$heading;";
            seed.Parameters.AddWithValue("$heading", prior);
            Assert.True(seed.ExecuteNonQuery() >= 2);
        }

        string query = changed ? "readinesschangedtoken" : "readinessfixturetoken";
        if (changed) File.WriteAllText(file, File.ReadAllText(file).Replace("readinessfixturetoken", query));

        using (var bounded = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = ExtractionLimits.Default with { MaxCharacters = 12 },
            EmbedChunks = false,
            ThrottleMilliseconds = 0
        }))
        {
            var hit = Assert.Single(bounded.Search("readinessfixturetoken", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
            Assert.Equal(prior, hit.Position.Heading);
            Assert.Equal(1, (await bounded.IndexFolderAsync("fixture", folder)).Failed);
            var retained = Assert.Single(bounded.Search("readinessfixturetoken", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
            Assert.Equal(hit.ChunkId, retained.ChunkId);
            Assert.Equal(hit.Citation, retained.Citation);
            Assert.Equal(changed, retained.IsPreviousIndexedVersion);
            if (changed) Assert.Empty(bounded.Search(query, KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
            Assert.Equal(identifier, Assert.Single(bounded.FindFiles("handbook.md", ["fixture"])).Id);
            Assert.Equal("markdown", CurrentExtractor());
        }

        using var refreshed = new KnowledgeIndex(Database, options);
        Assert.Equal(1, (await refreshed.IndexFolderAsync("fixture", folder)).Indexed);
        var reloaded = Assert.Single(refreshed.Search(query, KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Equal("Release Notes > Readiness", reloaded.Position.Heading);
        Assert.False(reloaded.IsPreviousIndexedVersion);
        if (changed) Assert.Empty(refreshed.Search("readinessfixturetoken", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Equal(identifier, Assert.Single(refreshed.FindFiles("handbook.md", ["fixture"])).Id);
        Assert.Equal("markdown-setext-v2", CurrentExtractor());
        Assert.Equal(1, (await refreshed.IndexFolderAsync("fixture", folder)).Unchanged);
        Assert.Empty(refreshed.Problems("fixture"));
    }

    private static ExtractedDocument Read(string ext, string text)
    {
        var sink = new ExtractionSink(ExtractionLimits.Default with { SegmentCharacters = 256 }, default);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var extractor = new MarkdownExtractor();
        extractor.Read(stream, "fixture" + ext, sink);
        return sink.Build("fixture" + ext, extractor.Name);
    }

    private static string? Header(ExtractedDocument document, string token) =>
        Assert.Single(document.Segments, row => row.Text.Contains(token, StringComparison.Ordinal)).Position.Heading;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private string CurrentExtractor()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT extractor FROM kn_files;";
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
