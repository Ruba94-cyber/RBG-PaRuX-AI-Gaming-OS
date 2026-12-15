using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RevisionDiffCitationIdentityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-revision-citation-");
    private string Database => Path.Combine(_root.FullName, "index.db");

    [Theory]
    [InlineData("spec.txt", "spec.txt", false)]
    [InlineData("spec.txt", "SPEC.txt", false)]
    [InlineData("spec.txt", "spec.txt", true)]
    public void Same_basename_and_position_emit_two_bound_sides_even_with_matching_hash_prefixes(
        string olderName, string newerName, bool separateChanges)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        string olderText = separateChanges ? "Archived turbine maintenance instructions" : "The warranty is valid for 24 months.";
        string newerText = separateChanges ? "Approved electrical service procedure" : "The warranty is valid for 36 months.";
        string olderHash = new string('A', 8) + new string('B', 56);
        string newerHash = new string('A', 8) + new string('C', 56);
        Seed("source-a", "older/" + olderName, olderName, olderHash, olderText, DateTime.UnixEpoch.Ticks);
        Seed("source-a", "newer/" + newerName, newerName, newerHash, newerText, DateTime.UnixEpoch.AddDays(1).Ticks);
        Seed("source-b", "neighbor/" + newerName, newerName, new string('D', 64), "Not in scope", DateTime.UnixEpoch.AddDays(2).Ticks);

        var request = Assert.IsType<DocumentSkillInvocation>(DocumentSkills.TryParse("/diff spec.txt"));
        var result = DocumentSkills.RevisionDiff(index, ["source-a"], request.Arguments);
        Assert.Equal(DocumentChatKind.Deterministic, result.Kind);
        string citeA = olderName + " (revision A, aaaaaaaa), offset 0";
        string citeB = newerName + " (revision B, aaaaaaaa), offset 0";
        Assert.Equal(2, result.Citations.Count);
        Assert.Contains(citeA, result.Citations);
        Assert.Contains(citeB, result.Citations);
        Assert.Contains("[" + citeA + "]", result.Text);
        Assert.Contains("[" + citeB + "]", result.Text);
        Assert.Contains(olderText, result.Text);
        Assert.Contains(newerText, result.Text);
        Assert.DoesNotContain("Not in scope", result.Text);
        Assert.DoesNotContain("older/", result.Text);
        Assert.DoesNotContain("newer/", result.Text);
        if (separateChanges)
        {
            Assert.Contains("Added in B", result.Text);
            Assert.Contains("Removed from A", result.Text);
        }
        else
            Assert.Contains("24 months -> 36 months", result.Text);
    }

    [Fact]
    public void Different_basenames_keep_existing_citation_labels()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("source-a", "spec1.txt", "spec1.txt", new string('A', 64), "The warranty is valid for 24 months.", DateTime.UnixEpoch.Ticks);
        Seed("source-a", "spec2.txt", "spec2.txt", new string('B', 64), "The warranty is valid for 36 months.", DateTime.UnixEpoch.AddDays(1).Ticks);
        var result = DocumentSkills.RevisionDiff(index, ["source-a"], ["spec1.txt", "spec2.txt"]);
        Assert.Equal(["spec1.txt, offset 0", "spec2.txt, offset 0"], result.Citations);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Repeated_copies_cannot_hide_distinct_scoped_revisions_before_the_candidate_limit(
        bool oneName, bool mixedDigestCase)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        long day = DateTime.UnixEpoch.Ticks;
        string older = new string('A', 64), newer = new string('B', 64);
        Seed("source-a", "one/spec.txt", "spec.txt", older, "Warranty is 24 months.", day);
        for (int i = 0; i < 32; i++)
            Seed("source-a", $"duplicate-{i}/spec.txt", "spec.txt", mixedDigestCase && i % 2 == 0 ? newer.ToLowerInvariant() : newer,
                "Warranty is 36 months.", day + i + 1);
        Seed("source-a", "comparison/next.txt", "next.txt", new string('C', 64), "Warranty is 48 months.", day + 100);
        Seed("source-a", "partial/spec.txt.bak", "spec.txt.bak", new string('D', 64), "Not the named file", day + 110);
        Seed("outside", "outside/spec.txt", "spec.txt", new string('E', 64), "Not in scope", day + 120);
        var result = DocumentSkills.RevisionDiff(index, ["source-a"],
            oneName ? ["spec.txt"] : ["spec.txt", "next.txt"]);
        if (oneName)
        {
            Assert.Equal(DocumentChatKind.Deterministic, result.Kind);
            Assert.Contains("24 months -> 36 months", result.Text);
            Assert.Equal(2, result.Citations.Count);
        }
        else
        {
            Assert.Equal(DocumentChatKind.NotEnoughInformation, result.Kind);
            Assert.Contains("matches several different documents", result.Text);
            Assert.Empty(result.Citations);
        }
        Assert.DoesNotContain("Not the named file", result.Text);
        Assert.DoesNotContain("Not in scope", result.Text);
        Assert.DoesNotContain("outside/", result.Text);
        // File-picking callers still see the individual same-content copies.
        Assert.Equal(25, index.FindFiles("spec.txt", ["source-a"]).Count);
    }

    private void Seed(string source, string path, string name, string hash, string text, long ticks)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES ($source,$path,$name,100,$ticks,$hash,'Text','2020-01-01T00:00:00Z');
INSERT INTO kn_chunks(file_id,ord,text,char_offset) VALUES(last_insert_rowid(),1,$text,0);";
        sql.Parameters.AddWithValue("$source", source);
        sql.Parameters.AddWithValue("$path", path);
        sql.Parameters.AddWithValue("$name", name);
        sql.Parameters.AddWithValue("$hash", hash);
        sql.Parameters.AddWithValue("$text", text);
        sql.Parameters.AddWithValue("$ticks", ticks);
        sql.ExecuteNonQuery();
    }

    public void Dispose() => _root.Delete(recursive: true);
}
