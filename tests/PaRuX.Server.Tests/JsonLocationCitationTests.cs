using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JsonLocationCitationTests
{
    [Fact]
    public void Literal_dotted_bracketed_and_empty_keys_remain_distinct_from_structural_positions()
    {
        const string input = """
            {"a.b":"literal dot","a":{"b":"nested dot"},
             "items[0]":"literal brackets","items":["array value"],"": "empty key",
             "quote\"line\n":"escaped key"}
            """;
        var doc = Read("fixture.json", input);
        Assert.Contains("[\"a.b\"]: literal dot", doc.FullText);
        Assert.Contains("a.b: nested dot", doc.FullText);
        Assert.Contains("[\"items[0]\"]: literal brackets", doc.FullText);
        Assert.Contains("items[0]: array value", doc.FullText);
        Assert.Contains("[\"\"]: empty key", doc.FullText);
        Assert.Contains("[" + JsonSerializer.Serialize("quote\"line\n") + "]: escaped key", doc.FullText);
        Assert.Contains(doc.Segments, row => row.Position.Heading == "[\"a.b\"]" && row.Text.Contains("literal dot"));
        Assert.Contains(doc.Segments, row => row.Position.Heading == "a.b" && row.Text.Contains("nested dot"));
    }

    [Theory]
    [InlineData(".jsonl")]
    [InlineData(".ndjson")]
    public void Physical_line_coordinates_keep_blank_and_whitespace_records_without_numbering_the_values(string extension)
    {
        var doc = Read("fixture" + extension,
            "\n{\"a.b\":\"FIRST\"}\r\n\t \r\n\n{\"a\":{\"b\":\"SECOND\"}}\n[\"THIRD\"]");
        Assert.Contains("line 2 · [\"a.b\"]: FIRST", doc.FullText);
        Assert.Contains("line 5 · a.b: SECOND", doc.FullText);
        Assert.Contains("line 6 · [0]: THIRD", doc.FullText);
    }

    [Fact]
    public void An_unrepresentable_key_or_path_keeps_the_value_but_never_manufactures_a_truncated_location()
    {
        string longKey = new('x', 513);
        string deep = new('k', 512);
        string input = "{\"" + longKey + "\":\"OVERLONG-KEY\",\"safe\":\"SIBLING\","
            + string.Concat(Enumerable.Repeat("\"" + deep + "\":{", 5))
            + "\"inner\":\"OVERLONG-PATH\"" + new string('}', 6);
        var doc = Read("fixture.json", input);
        Assert.Contains("(JSON location unavailable): OVERLONG-KEY", doc.FullText);
        Assert.Contains("(JSON location unavailable): OVERLONG-PATH", doc.FullText);
        Assert.Contains("safe: SIBLING", doc.FullText);
        Assert.DoesNotContain(new string('x', 100), doc.FullText);
    }

    [Fact]
    public async Task Rescan_rebuilds_an_old_standalone_json_projection_even_when_input_bytes_have_not_changed()
    {
        string root = Directory.CreateTempSubdirectory("parux-json-location-").FullName;
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
            string file = Path.Combine(folder, "synthetic.json");
            File.WriteAllText(file, "{\"literal.entry\":\"citationcanary\"}");
            byte[] original = File.ReadAllBytes(file);
            string database = Path.Combine(root, "knowledge.db");
            using (var index = new KnowledgeIndex(database))
                await index.IndexFolderAsync("fixture", folder);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = database, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE kn_files SET extractor='json'; UPDATE kn_chunks SET text='older coordinate' WHERE ord>0;";
                command.ExecuteNonQuery();
            }
            using var refreshed = new KnowledgeIndex(database);
            Assert.Equal(1, (await refreshed.IndexFolderAsync("fixture", folder)).Indexed);
            var found = Assert.Single(refreshed.FindFiles("synthetic.json", ["fixture"]));
            Assert.Contains(refreshed.GetPassages(found.Id), hit => hit.Position.Heading == "[\"literal.entry\"]"
                && hit.Text.Contains("[\"literal.entry\"]: citationcanary", StringComparison.Ordinal));
            Assert.Equal(original, File.ReadAllBytes(file));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(".json", false)]
    [InlineData(".jsonl", true)]
    [InlineData(".ndjson", true)]
    public void Cancellation_observed_after_a_read_refuses_even_an_empty_projection(string extension, bool cancelAtEof)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancellingJsonStream(Encoding.UTF8.GetBytes("""{"field":[]}"""),
            cancellation, cancelAtEof);
        var sink = new ExtractionSink(ExtractionLimits.Default, cancellation.Token);
        var extractor = new JsonExtractor();
        Assert.Throws<OperationCanceledException>(() => extractor.Read(stream, "fixture" + extension, sink));
        Assert.Empty(sink.Build("fixture" + extension, extractor.Name).Segments);
    }

    private sealed class CancellingJsonStream(byte[] bytes, CancellationTokenSource cancellation, bool cancelAtEof)
        : MemoryStream(bytes)
    {
        private int _reads;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            // The first read observes encoding only. A JSON Lines EOF can release a final record.
            if (++_reads > 1 && (cancelAtEof ? read == 0 : read > 0)) cancellation.Cancel();
            return read;
        }
    }

    private static ExtractedDocument Read(string name, string body)
    {
        var extractor = new JsonExtractor();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        extractor.Read(stream, name, sink);
        return sink.Build(name, extractor.Name);
    }
}
