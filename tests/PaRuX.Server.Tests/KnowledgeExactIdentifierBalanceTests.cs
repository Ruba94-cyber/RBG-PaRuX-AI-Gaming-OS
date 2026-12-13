using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeExactIdentifierBalanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-exact-balance-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Balanced_exact_lookup_prioritizes_whole_codes_in_selected_document_text()
    {
        string selected = Path.Combine(_root, "selected");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(selected);
        Directory.CreateDirectory(outside);
        using var index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        string[] scope = ["selected"];

        // FTS can match these as tokens or substrings, but none attest the whole code.
        await Write(selected, "prefix.txt", "ZAB-204 CAB-204A ZAB-204 CAB-204A");
        await Write(selected, "separator.txt", "side_AB-204 AB-204.extra AB-204-next AB-204_tail");
        await Write(selected, "AB-204.txt", "Index page; actual evidence is in the calibration report.");
        await Write(selected, "calibration.txt",
            "ZAB-204 and AB-204-extra are drafts. The released calibration references (ab-204).");
        await Write(selected, "certificate.txt", "The released transport certificate references CD-710");
        await Write(outside, "unrelated.txt", "AB-204 AB-204 AB-204 CD-710 CD-710");

        Assert.Equal(5, (await index.IndexFolderAsync("selected", selected)).Indexed);
        Assert.Equal(1, (await index.IndexFolderAsync("outside", outside)).Indexed);
        Assert.True(index.HasFts5);
        // Confirm this database really surfaces the lexical decoys for each term search.
        var raw = index.Search("\"AB-204\"", KnowledgeSearchMode.Exact, 10, scope);
        Assert.Contains(raw, hit => hit.FileName == "separator.txt");
        Assert.Contains(raw, hit => hit.FileName == "AB-204.txt");

        // For a two-code comparison, balance scarce slots by passages that prove each whole code.
        var balanced = index.Search("\"AB-204\" \"CD-710\"", KnowledgeSearchMode.Exact, 2, scope);
        Assert.Collection(balanced,
            hit => Assert.Equal("calibration.txt", hit.FileName),
            hit => Assert.Equal("certificate.txt", hit.FileName));
        Assert.All(balanced, hit => Assert.Equal("exact", hit.Match));

        // End-of-text (certificate) and a later correctly delimited occurrence (calibration)
        // are both eligible; request order controls their presentation in the balanced lane.
        var reversed = index.Search("\"CD-710\" \"AB-204\"", KnowledgeSearchMode.Exact, 2, scope);
        Assert.Equal(new[] { "certificate.txt", "calibration.txt" }, reversed.Select(hit => hit.FileName));
    }

    [Theory]
    [InlineData(KnowledgeSearchMode.Exact)]
    [InlineData(KnowledgeSearchMode.Auto)]
    public async Task Single_code_keeps_the_actual_body_match_before_browse_only_candidates(KnowledgeSearchMode mode)
    {
        string selected = Path.Combine(_root, "selected");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(selected);
        Directory.CreateDirectory(outside);
        using var index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        string[] scope = ["selected"];

        await Write(selected, "AB-204.txt", "A filename match is not a paragraph about a code.");
        await Write(selected, "decoys.txt", "ZAB-204 AB-204.extra AB-204-extra AB-204_tail");
        await Write(selected, "calibration.txt", "The released transport certificate references ab-204.");
        await Write(outside, "unrelated.txt", "AB-204 AB-204 AB-204");

        Assert.Equal(3, (await index.IndexFolderAsync("selected", selected)).Indexed);
        Assert.Equal(1, (await index.IndexFolderAsync("outside", outside)).Indexed);
        Assert.True(index.HasFts5);
        var best = Assert.Single(index.Search("\"AB-204\"", mode, 1, scope));
        Assert.Equal("calibration.txt", best.FileName);
        Assert.Equal("exact", best.Match);

        var browse = index.Search("\"AB-204\"", KnowledgeSearchMode.Exact, 10, scope);
        Assert.Equal("calibration.txt", browse[0].FileName);
        Assert.Contains(browse, hit => hit.FileName == "decoys.txt");
        Assert.Contains(browse, hit => hit.FileName == "AB-204.txt");
        Assert.DoesNotContain(browse, hit => hit.FileName == "unrelated.txt");
    }

    private static Task Write(string folder, string file, string text) =>
        File.WriteAllTextAsync(Path.Combine(folder, file), text);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
