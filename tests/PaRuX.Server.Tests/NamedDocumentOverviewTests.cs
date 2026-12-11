using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NamedDocumentOverviewTests
{
    private const string Query = "What is the duration of report.txt?";

    [Fact]
    public void Overview_cites_the_exact_ranked_version_not_a_newer_file_with_the_same_basename()
    {
        using var fixture = new Fixture();
        var original = fixture.Admitted;
        var hits = DocumentChatPlanner.WithFileOverview(Query, [original], fixture.Index, ["one", "two"]);
        Assert.Equal(2, hits.Count);
        Assert.Equal(original, hits[1]);
        var overview = hits[0];
        Assert.Equal(original.IndexedFileId, overview.IndexedFileId);
        Assert.Equal(original.IndexedFileHash, overview.IndexedFileHash);
        Assert.Equal(original.FilePath, overview.FilePath);
        Assert.Equal(101, overview.ChunkId);
        Assert.Equal("report.txt, p. 1, § Overview", overview.Citation);
        Assert.Equal("Duration 100 ms", overview.Text);
        Assert.DoesNotContain("incorrect sibling", overview.Text);
        Assert.DoesNotContain("following place", overview.Text);
    }

    [Fact]
    public void Two_admitted_same_named_versions_do_not_get_an_arbitrary_added_overview()
    {
        using var fixture = new Fixture();
        var other = fixture.Admitted with { FilePath = "other/report.txt", IndexedFileId = 2, IndexedFileHash = "second" };
        KnowledgeHit[] hits = [fixture.Admitted, other];
        Assert.Same(hits, DocumentChatPlanner.WithFileOverview(Query, hits, fixture.Index, ["one", "two"]));
    }

    [Theory]
    [InlineData("UPDATE kn_files SET hash='replacement' WHERE id=1;")]
    [InlineData("UPDATE kn_files SET previous_indexed_version=1 WHERE id=1;")]
    [InlineData("UPDATE kn_files SET path='moved/report.txt' WHERE id=1;")]
    [InlineData("DELETE FROM kn_files WHERE id=1;")]
    [InlineData("UPDATE kn_chunks SET ord=9 WHERE id=101;")]
    public void Database_change_after_search_cannot_replace_the_admitted_overview(string edit)
    {
        using var fixture = new Fixture();
        var hits = new[] { fixture.Admitted };
        fixture.Exec(edit);
        Assert.Same(hits, DocumentChatPlanner.WithFileOverview(Query, hits, fixture.Index, ["one", "two"]));
    }

    [Fact]
    public void Source_scope_is_rechecked_and_an_already_present_overview_is_not_duplicated()
    {
        using var fixture = new Fixture();
        var hits = new[] { fixture.Admitted };
        Assert.Same(hits, DocumentChatPlanner.WithFileOverview(Query, hits, fixture.Index, ["two"]));
        Assert.Same(hits, DocumentChatPlanner.WithFileOverview(Query, hits, fixture.Index, []));
        var existing = new[] { fixture.Admitted with { ChunkId = 101, Text = "Duration 100 ms", Position = new(Page: 1, Heading: "Overview") } };
        Assert.Same(existing, DocumentChatPlanner.WithFileOverview(Query, existing, fixture.Index, ["one"]));
    }

    [Fact]
    public void Previous_marker_is_preserved_and_archive_member_cannot_inherit_an_overview()
    {
        using var fixture = new Fixture();
        fixture.Exec("UPDATE kn_files SET previous_indexed_version=1 WHERE id=1;");
        var previous = fixture.Admitted with { IsPreviousIndexedVersion = true };
        Assert.True(DocumentChatPlanner.WithFileOverview(Query, [previous], fixture.Index, ["one"])[0].IsPreviousIndexedVersion);
        var archived = previous with { Position = new DocumentPosition(Page: 2) { ArchiveMemberPath = ["report.txt"] } };
        var hits = new[] { archived };
        Assert.Same(hits, DocumentChatPlanner.WithFileOverview(Query, hits, fixture.Index, ["one"]));
    }

    [Fact]
    public void Overview_text_is_capped_and_does_not_split_a_surrogate_pair()
    {
        using var fixture = new Fixture();
        string body = new string('a', 1499) + "📄" + new string('z', 55);
        fixture.Exec("UPDATE kn_chunks SET text=$value WHERE id=101;", body);
        var hits = DocumentChatPlanner.WithFileOverview(Query, [fixture.Admitted], fixture.Index, ["one"]);
        Assert.Equal(new string('a', 1499), hits[0].Text);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-named-overview-");
        private string Database => Path.Combine(_root.FullName, "knowledge.db");
        internal KnowledgeIndex Index { get; }
        internal KnowledgeHit Admitted { get; } = new(103, "selected/report.txt", "report.txt", "trailing matched excerpt",
            new DocumentPosition(Page: 2), 1.0, "lexical") { IndexedFileId = 1, IndexedFileHash = "first" };

        internal Fixture()
        {
            Index = new KnowledgeIndex(Database, new KnowledgeIndexOptions { EmbedChunks = false, ProtectedFolders = [] });
            _ = Index.Stats("one");
            Exec(@"INSERT INTO kn_files(id,source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES(1,'one','selected/report.txt','report.txt',30,1,'first','Text','2000-01-01'),
      (2,'two','other/report.txt','report.txt',40,2,'second','Text','2000-01-01');
INSERT INTO kn_chunks(id,file_id,ord,text,page,heading,char_offset)
VALUES(100,1,0,'File: report.txt',NULL,'file name',0),
      (101,1,1,'Duration 100',1,'Overview',0),
      (102,1,2,'100 ms',1,'Overview',9),
      (103,1,3,'following place',2,'Details',0),
      (201,2,1,'incorrect sibling duration 999 ms',1,'Overview',0);");
        }

        internal void Exec(string text, string? value = null)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Database, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = text;
            if (value is not null) command.Parameters.AddWithValue("$value", value);
            command.ExecuteNonQuery();
        }

        public void Dispose()
        {
            Index.Dispose();
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
