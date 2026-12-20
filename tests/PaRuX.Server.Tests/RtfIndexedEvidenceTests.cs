using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RtfIndexedEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-rtf-evidence-");

    [Theory]
    [InlineData(@"{\rtf1\ansi\uc1 start {\uc0 \u233} next \u8364? done}", "start é next € done")]
    [InlineData(@"{\rtf1\ansi\uc2 A\u233\{XB \u8364\~\_C \u233\\\}D \u233\'65\emdash E}", "AéB €C éD éE")]
    [InlineData(@"{\rtf1\ansi\uc1 {\uc4 \u233?}stay \u8364? exact}", "éstay € exact")]
    [InlineData(@"{\rtf1\ansi\uc1 \u233{visible} \u8364? exact}", "évisible € exact")]
    [InlineData(@"{\rtf1\ansi\uc1 \u233\bin3 abcE; \u-10179?\u-8704? done}", "éE; 😀 done")]
    [InlineData(@"{\rtf1\ansi\uc1 Visible{\*\generator \uc0 Hidden} \u8364? end}", "Visible € end")]
    public void Rtf_retains_visible_text_and_omits_only_applicable_unicode_fallback(string source, string visible)
    {
        string path = Write(_fixture.FullName, "manual.rtf", source);
        var extracted = StructuredDocumentExtractor.Extract(path);
        Assert.Equal("rtf", extracted.Extractor);
        Assert.Equal(visible, extracted.FullText.Trim());
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\uc-1 \u233? visible}")]
    [InlineData(@"{\rtf1\ansi\uc2147483648 \u233? visible}")]
    [InlineData(@"{\rtf1\ansi\u32768? visible}")]
    [InlineData(@"{\rtf1\ansi\u? visible}")]
    [InlineData(@"{\rtf1\ansi\u233\'x0 visible}")]
    [InlineData(@"{\rtf1\ansi\u233\bin20 abc}")]
    public void Incomplete_or_malformed_unicode_fallback_does_not_create_text_evidence(string source)
    {
        var extracted = StructuredDocumentExtractor.Extract(Write(_fixture.FullName, "malformed.rtf", source));
        Assert.Equal(DocumentTier.Failed, extracted.Tier);
        Assert.Empty(extracted.Segments);
    }

    [Fact]
    public async Task SQLite_retrieval_cites_the_exact_visible_Rtf_and_never_its_displaced_fallback()
    {
        string root = _fixture.CreateSubdirectory("synthetic-documents").FullName;
        string original = Write(root, "manual.rtf",
            @"{\rtf1\ansi\uc1 {\uc0 \u233} \u8364? ECU-1234 is visible.\par\uc10 \u233\{\~ECU-9999 ends here.}");
        string neighbor = Write(root, "decoy.txt", "ECU-9999 is evidence in the neighborhood document.");
        var index = new KnowledgeIndex(Path.Combine(_fixture.FullName, "knowledge.db"),
            new KnowledgeIndexOptions { ThrottleMilliseconds = 0 });

        Assert.Equal(2, (await index.IndexFolderAsync("fixture", root)).Indexed);
        var hit = Assert.Single(index.Search("ECU-1234", KnowledgeSearchMode.Exact, 10, ["fixture"]));
        Assert.Equal(original, hit.FilePath);
        Assert.Contains("manual.rtf", hit.Citation);
        Assert.Contains("é € ECU-1234", hit.Text);
        Assert.DoesNotContain("ECU-9999", hit.Text);
        Assert.Equal(neighbor, Assert.Single(index.Search("ECU-9999", KnowledgeSearchMode.Exact, 10, ["fixture"])).FilePath);
    }

    private static string Write(string folder, string file, string content)
    {
        string path = Path.Combine(folder, file);
        File.WriteAllText(path, content, System.Text.Encoding.ASCII);
        return path;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(_fixture.FullName);
        _fixture.Delete(recursive: true);
    }
}
