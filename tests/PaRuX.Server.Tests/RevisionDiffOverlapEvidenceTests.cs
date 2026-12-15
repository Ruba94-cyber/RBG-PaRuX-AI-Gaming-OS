using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RevisionDiffOverlapEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-diff-overlap-");
    private string Database => Path.Combine(_root.FullName, "index.db");

    [Theory]
    [InlineData("overlap", false)]
    [InlineData("overlap", true)]
    [InlineData("late-overlap", false)]
    [InlineData("ordinal-duplicate", true)]
    [InlineData("ordinal-gap", false)]
    [InlineData("negative-offset", true)]
    public void Contradictory_or_unordered_chunks_refuse_both_revisions_without_citations(string conflict, bool onB)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        SeedFile("revision-a.txt", 'A');
        SeedFile("revision-b.txt", 'B');
        string broken = onB ? "revision-b.txt" : "revision-a.txt";
        string sound = onB ? "revision-a.txt" : "revision-b.txt";
        SeedChunk(sound, 1, 0, "The verified warranty lasts 24 months.", page: 1);

        string first = conflict == "late-overlap" ? new string('A', 600) : "The warranty lasts";
        SeedChunk(broken, 1, 0, first, page: 1);
        string second = conflict switch
        {
            "late-overlap" => new string('A', 400) + "B" + new string('A', 50) + " 36 months.",
            "overlap" => "conflicts 36 months.",
            _ => "lasts 36 months."
        };
        int ordinal = conflict == "ordinal-duplicate" ? 1 : conflict == "ordinal-gap" ? 3 : 2;
        long offset = conflict == "negative-offset" ? -1 : conflict == "late-overlap" ? 149 : 13;
        SeedChunk(broken, ordinal, offset, second, page: 1);

        var request = Assert.IsType<DocumentSkillInvocation>(DocumentSkills.TryParse("/diff revision-a.txt | revision-b.txt"));
        var result = DocumentSkills.RevisionDiff(index, ["fixture"], request.Arguments);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, result.Kind);
        Assert.Contains("Nothing was compared; rescan the selected sources", result.Text);
        Assert.DoesNotContain("months", result.Text);
        Assert.Empty(result.Citations);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Agreeing_overlap_merges_once_and_unrelated_pages_remain_distinct()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        SeedFile("revision-a.txt", 'A');
        SeedFile("revision-b.txt", 'B');
        foreach (string name in new[] { "revision-a.txt", "revision-b.txt" })
        {
            SeedChunk(name, 1, 0, "The warranty lasts", page: 1);
            SeedChunk(name, 2, 13, name == "revision-a.txt" ? "lasts 24 months." : "lasts 36 months.", page: 1);
            // Overlapping absolute offsets across distinct pages do not represent the same place.
            SeedChunk(name, 3, 0, "Unchanged conditions.", page: 2);
        }

        var result = DocumentSkills.RevisionDiff(index, ["fixture"], ["revision-a.txt", "revision-b.txt"]);
        Assert.Equal(DocumentChatKind.Deterministic, result.Kind);
        Assert.Contains("The warranty lasts 24 months.", result.Text);
        Assert.Contains("The warranty lasts 36 months.", result.Text);
        Assert.Contains("24 months -> 36 months", result.Text);
        Assert.Equal(["revision-a.txt, p. 1", "revision-b.txt, p. 1"], result.Citations);
    }

    private void SeedFile(string name, char hash)
    {
        Run(@"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES ('fixture',$n,$n,100,$ticks,$hash,'Structured','2020-01-01T00:00:00Z');",
            ("$n", name), ("$ticks", DateTime.UnixEpoch.Ticks), ("$hash", new string(hash, 64)));
    }

    private void SeedChunk(string name, int order, long offset, string text, int page)
    {
        Run(@"INSERT INTO kn_chunks(file_id,ord,text,char_offset,page)
SELECT id,$ord,$text,$offset,$page FROM kn_files WHERE name=$n;",
            ("$n", name), ("$ord", order), ("$offset", offset), ("$text", text), ("$page", page));
    }

    private void Run(string sql, params (string Name, object Value)[] parameters)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    public void Dispose() => _root.Delete(recursive: true);
}
