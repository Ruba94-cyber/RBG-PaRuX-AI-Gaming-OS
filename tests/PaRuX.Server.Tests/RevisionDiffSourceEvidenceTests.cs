using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RevisionDiffSourceEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-diff-source-fixture-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadata_only_index_entries_remain_findable_but_are_not_document_passages(bool compareTwoBinaries)
    {
        string folder = Path.Combine(_root, "docs");
        Directory.CreateDirectory(folder);
        string binary = Path.Combine(folder, "archive-v1.fixture");
        string otherName = compareTwoBinaries ? "archive-v2.fixture" : "notes.txt";
        await File.WriteAllBytesAsync(binary, Enumerable.Repeat((byte)0, 32).ToArray());
        if (compareTwoBinaries)
            await File.WriteAllBytesAsync(Path.Combine(folder, otherName), Enumerable.Repeat((byte)0, 48).ToArray());
        else
            await File.WriteAllTextAsync(Path.Combine(folder, otherName), "Temperature should not exceed 30 C.");

        using var index = new KnowledgeIndex(Path.Combine(_root, "index.db"));
        await index.IndexFolderAsync("selected", folder);
        var indexed = Assert.Single(index.FindFiles("archive-v1.fixture", ["selected"]));
        Assert.Contains(index.Search("archive-v1.fixture", KnowledgeSearchMode.Exact, sourceIds: ["selected"]),
            hit => hit.FileName == indexed.Name);
        Assert.Empty(index.FindFiles("archive-v1.fixture", ["elsewhere"]));

        var plan = DocumentSkills.RevisionDiff(index, ["selected"], [indexed.Name, otherName]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Contains("no readable text in the index", plan.Text);
        Assert.Empty(plan.Citations);
    }

    [Fact]
    public async Task Metadata_remains_available_to_an_exact_workspace_pin()
    {
        string folder = Path.Combine(_root, "docs");
        Directory.CreateDirectory(folder);
        const string name = "pin.fixture";
        await File.WriteAllBytesAsync(Path.Combine(folder, name), new byte[32]);
        using var index = new KnowledgeIndex(Path.Combine(_root, "index.db"));
        await index.IndexFolderAsync("pinned", folder);

        var passages = index.ReadPinnedPassages("pinned", name, out bool ambiguous);
        Assert.False(ambiguous);
        var passage = Assert.Single(passages!);
        Assert.Contains("File: " + name, passage.Text);
        Assert.Contains("Size: 32 bytes", passage.Text);
        Assert.Null(index.ReadPinnedPassages("unselected", name, out ambiguous));
        Assert.False(ambiguous);
    }

    [Fact]
    public async Task Matching_prefixes_do_not_claim_that_a_document_change_is_formatting_only()
    {
        string folder = Path.Combine(_root, "docs");
        Directory.CreateDirectory(folder);
        const string common = "Synthetic document prefix held in the index. ";
        await File.WriteAllTextAsync(Path.Combine(folder, "before.txt"), common + "Original requirement after the limit.");
        await File.WriteAllTextAsync(Path.Combine(folder, "after.txt"), common + "Changed requirement after the limit.");
        using var index = new KnowledgeIndex(Path.Combine(_root, "index.db"),
            new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: common.Length) });
        await index.IndexFolderAsync("selected", folder);

        Assert.Contains(index.Problems("selected"), row => row.Kind == "truncated");
        var plan = DocumentSkills.RevisionDiff(index, ["selected"], ["before.txt", "after.txt"]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("normalized indexed text", plan.Text);
        Assert.Contains("unindexed portions were not compared", plan.Text);
        Assert.DoesNotContain("formatting or metadata changes only", plan.Text);
    }

    [Fact]
    public async Task Ordinary_indexed_text_keeps_exact_citations_and_ignores_the_unselected_source()
    {
        string folder = Path.Combine(_root, "docs");
        string elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(folder, "policy-v1.txt"), "The approved warranty period is 24 months.");
        await File.WriteAllTextAsync(Path.Combine(folder, "policy-v2.txt"), "The approved warranty period is 36 months.");
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "policy-v2.txt"), "Unselected warranty period is 90 months.");
        using var index = new KnowledgeIndex(Path.Combine(_root, "index.db"));
        await index.IndexFolderAsync("selected", folder);
        await index.IndexFolderAsync("elsewhere", elsewhere);

        var plan = DocumentSkills.RevisionDiff(index, ["selected"], ["policy-v1.txt", "policy-v2.txt"]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("24 months", plan.Text);
        Assert.Contains("36 months", plan.Text);
        Assert.DoesNotContain("90 months", plan.Text);
        Assert.Contains(plan.Citations, cite => cite.StartsWith("policy-v1.txt, offset 0"));
        Assert.Contains(plan.Citations, cite => cite.StartsWith("policy-v2.txt, offset 0"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
