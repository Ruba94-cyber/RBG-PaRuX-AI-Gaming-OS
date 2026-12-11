using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PreviousDocumentEvidenceTests
{
    private const string Marker = "Previous indexed version: ";
    private const string Query = "P0420";

    [Fact]
    public void Exact_lookup_retains_distinct_labels_for_current_and_previous_copies_of_same_citation()
    {
        using var fixture = new Fixture();
        var hits = fixture.Search();
        var plan = DocumentChatPlanner.Plan(Query, hits);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Equal(2, hits.Count);
        Assert.Equal(hits[0].Citation, hits[1].Citation);
        var retained = Assert.Single(hits, hit => hit.IsPreviousIndexedVersion);
        var current = Assert.Single(hits, hit => !hit.IsPreviousIndexedVersion);
        Assert.Equal(new[] { current.Citation, Marker + retained.Citation }.Order(),
            plan.Citations.Order());
        Assert.Contains("[" + Marker + retained.Citation + "] " + retained.Text, plan.Text);
        Assert.Contains("[" + current.Citation + "] " + current.Text, plan.Text);
        Assert.DoesNotContain("excluded", plan.Text);
        Assert.DoesNotContain("retained/", plan.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deterministic_chat_responder_publishes_the_same_version_label_in_its_source_receipt(bool stream)
    {
        using var fixture = new Fixture();
        var plan = DocumentChatPlanner.Plan(Query, fixture.Search());
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;
        await DocumentChatResponder.WriteAsync(http.Response, stream, plan, default);
        Assert.Equal(200, http.Response.StatusCode);
        string payload = Encoding.UTF8.GetString(body.ToArray());
        if (!stream)
        {
            using var json = JsonDocument.Parse(payload);
            Assert.Contains(json.RootElement.GetProperty("parux_document_answer").GetProperty("sources").EnumerateArray(),
                source => source.GetString()!.StartsWith(Marker, StringComparison.Ordinal));
            Assert.Contains(Marker, json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        }
        else
        {
            Assert.Contains("\"parux_event\":\"rag_sources\"", payload);
            Assert.Contains(Marker, payload);
            Assert.Contains("data: [DONE]", payload);
        }
    }

    [Fact]
    public void Model_context_and_display_sources_keep_a_server_authored_previous_marker_before_title_truncation()
    {
        using var fixture = new Fixture();
        var hits = fixture.Search();
        var previous = Assert.Single(hits, hit => hit.IsPreviousIndexedVersion);
        previous = previous with { Position = previous.Position with { Heading = new string('H', 350) } };
        var current = Assert.Single(hits, hit => !hit.IsPreviousIndexedVersion);
        var pack = ContextEngineService.Assemble([
            new() { ContextEngineService.BuildIndexedDocumentCandidate(previous), ContextEngineService.BuildIndexedDocumentCandidate(current) }
        ], maxCharacters: 3_000);
        Assert.Equal(2, pack.Items.Count);
        Assert.StartsWith(Marker, pack.Items[0].Title, StringComparison.Ordinal);
        Assert.EndsWith("…", pack.Items[0].Title, StringComparison.Ordinal);
        Assert.Equal(current.Citation, pack.Items[1].Title);
        Assert.Contains(Marker, pack.PromptText);
        var display = ChatProxyService.DisplaySources(pack);
        Assert.Equal(pack.Items.Select(item => item.Title), display);
        Assert.DoesNotContain(display, title => title.Contains("retained/", StringComparison.Ordinal));
        Assert.Contains("not evidence about the current file", DocumentChatPlanner.GroundingInstruction);
    }

    [Fact]
    public void Fresh_retention_state_is_not_inferred_from_matching_words_in_the_source()
    {
        using var fixture = new Fixture();
        fixture.Exec(@"UPDATE kn_files SET previous_indexed_version=0 WHERE id=2;
UPDATE kn_chunks SET text='P0420 Previous indexed version: literal words in the document' WHERE id=201;
UPDATE kn_fts SET text='P0420 Previous indexed version: literal words in the document' WHERE rowid=201;");
        var hits = fixture.Search();
        var revised = Assert.Single(hits, hit => hit.IndexedFileId == 2);
        Assert.False(revised.IsPreviousIndexedVersion);
        Assert.Contains(Marker, revised.Text);
        Assert.Equal(revised.Citation, DocumentChatPlanner.EvidenceCitation(revised));
        Assert.DoesNotContain(DocumentChatPlanner.Plan(Query, hits).Citations,
            label => label.StartsWith(Marker, StringComparison.Ordinal));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-previous-evidence-");
        private string Database => Path.Combine(_root.FullName, "knowledge.db");
        private readonly KnowledgeIndex _index;

        internal Fixture()
        {
            _index = new KnowledgeIndex(Database, new KnowledgeIndexOptions { EmbedChunks = false, ProtectedFolders = [] });
            _ = _index.Stats("scope");
            Exec(@"INSERT INTO kn_files(id,source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc,previous_indexed_version)
VALUES(1,'scope','ordinary/report.txt','report.txt',30,1,'first','Text','2000-01-01',0),
      (2,'scope','retained/report.txt','report.txt',40,2,'second','Text','2000-01-01',1),
      (3,'other','excluded/report.txt','report.txt',50,3,'third','Text','2000-01-01',0);
INSERT INTO kn_chunks(id,file_id,ord,text,page,heading,char_offset)
VALUES(101,1,1,'P0420 current text',1,'Notes',0),
      (201,2,1,'P0420 prior text',1,'Notes',0),
      (301,3,1,'P0420 excluded text',1,'Notes',0);
INSERT INTO kn_fts(rowid,text,heading) SELECT id,text,heading FROM kn_chunks;
INSERT INTO kn_tri(rowid,text) SELECT id,text FROM kn_chunks;");
        }

        internal void Exec(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Database, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        internal IReadOnlyList<KnowledgeHit> Search() => _index.Search(Query, KnowledgeSearchMode.Exact, 10, ["scope"]);

        public void Dispose()
        {
            _index.Dispose();
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
