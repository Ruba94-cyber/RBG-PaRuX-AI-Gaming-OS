using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class IndexedDocumentPassageProvenanceTests
{
    [Theory]
    [InlineData(KnowledgeSearchMode.Exact)]
    [InlineData(KnowledgeSearchMode.Keyword)]
    public void Parsed_passages_keep_real_file_type_size_labels_but_not_filename_or_generated_metadata(
        KnowledgeSearchMode mode)
    {
        using var fixture = new Fixture();
        var hits = fixture.Index.Search("INV_2026_884", mode, 10, ["scope"]);
        Assert.Equal(new long[] { 10, 11, 12, 13 }, hits.Select(h => h.ChunkId).OrderBy(id => id));
        Assert.True(DocumentExactEvidence.IsPassage(hits.Single(h => h.ChunkId == 11)));
        var archive = hits.Single(h => h.ChunkId == 13);
        Assert.Equal(new[] { "inside.txt" }, archive.Position.ArchiveMemberPath.ToArray());
        Assert.True(DocumentExactEvidence.IsPassage(archive));
        Assert.False(DocumentExactEvidence.IsPassage(hits.Single(h => h.ChunkId == 10)));
        Assert.False(DocumentExactEvidence.IsPassage(hits.Single(h => h.ChunkId == 12)));

        var plan = DocumentChatPlanner.Plan("INV_2026_884", hits);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("24 lamps", plan.Text);
        Assert.Contains("18 lamps", plan.Text);
        Assert.DoesNotContain("88 purported lamps", plan.Text);
        Assert.DoesNotContain("INV_2026_884.dat", string.Join(" ", plan.Citations));
        Assert.Equal(2, plan.Citations.Count);
    }

    [Fact]
    public void Lookup_may_find_a_filename_but_must_not_use_it_as_answer_evidence()
    {
        using var fixture = new Fixture();
        var hit = Assert.Single(fixture.Index.Search("INV_2026_885", KnowledgeSearchMode.Keyword, 10, ["scope"]));
        Assert.Equal(14, hit.ChunkId);
        Assert.False(DocumentExactEvidence.IsPassage(hit));
        Assert.Equal(DocumentChatKind.NotEnoughInformation, DocumentChatPlanner.Plan("INV_2026_885", [hit]).Kind);
    }

    [Fact]
    public void Scan_preserves_the_same_provenance_without_changing_legacy_fallback()
    {
        using var fixture = new Fixture();
        var hits = fixture.Index.ScanChunks(["scope"], 10);
        var proof = hits.Single(h => h.ChunkId == 11);
        Assert.True(DocumentExactEvidence.IsPassage(proof));
        Assert.False(DocumentExactEvidence.IsPassage(proof with { IndexedChunkOrdinal = null }));
        Assert.False(DocumentExactEvidence.IsPassage(proof with { IndexedDocumentTier = "text" }));
        Assert.False(DocumentExactEvidence.IsPassage(hits.Single(h => h.ChunkId == 12)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-passage-provenance-");
        internal KnowledgeIndex Index { get; }

        internal Fixture()
        {
            string path = Path.Combine(_root.FullName, "knowledge.db");
            Index = new KnowledgeIndex(path, new KnowledgeIndexOptions { EmbedChunks = false, ProtectedFolders = [] });
            _ = Index.Stats("scope");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO kn_files(id,source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
                VALUES(1,'scope','details.txt','details.txt',1,1,'a','Text','2000-01-01'),
                      (2,'scope','INV_2026_884.dat','INV_2026_884.dat',1,1,'b','MetadataOnly','2000-01-01'),
                      (3,'scope','fixture.zip','fixture.zip',1,1,'c','Structured','2000-01-01'),
                      (4,'scope','INV_2026_885.txt','INV_2026_885.txt',1,1,'d','Text','2000-01-01');
                INSERT INTO kn_chunks(id,file_id,ord,text,heading,page,archive_member_path)
                VALUES(10,2,0,'File: INV_2026_884.dat','file name',NULL,NULL),
                      (11,1,1,$text,'file name',NULL,NULL),
                      (12,2,1,$metadata,NULL,NULL,NULL),
                      (13,3,1,$archive,'inside.txt',2,'["inside.txt"]'),
                      (14,4,0,'File: INV_2026_885.txt','file name',NULL,NULL);
                INSERT INTO kn_fts(rowid,text,heading) SELECT id,text,heading FROM kn_chunks;
                INSERT INTO kn_tri(rowid,text) SELECT id,text FROM kn_chunks;
                """;
            cmd.Parameters.AddWithValue("$text", "File: inventory\nType: delivery\nSize: INV_2026_884 : 24 lamps.");
            cmd.Parameters.AddWithValue("$metadata", "File: INV_2026_884.dat\nType: dat\nSize: 88 purported lamps");
            cmd.Parameters.AddWithValue("$archive", "File: revision\nType: storage\nSize: INV_2026_884 : 18 lamps.");
            cmd.ExecuteNonQuery();
        }

        public void Dispose()
        {
            Index.Dispose();
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
