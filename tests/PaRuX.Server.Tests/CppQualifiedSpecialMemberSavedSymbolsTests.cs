using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CppQualifiedSpecialMemberSavedSymbolsTests
{
    [Theory]
    [InlineData(".cpp")]
    [InlineData(".hpp")]
    [InlineData(".ipp")]
    public void Additive_qualified_definitions_require_exact_owner_and_physical_code(string extension)
    {
        string[] lines =
        [
            "int Stable() { return 1; }",
            "namespace example {",
            "Widget::Widget(int value) { }",
            "inline example::Widget::~Widget() noexcept { }",
            "Widget::Other() { }",
            "Widget::~Widget(int value) { }",
            "Widget::Widget(int value);",
            "Widget::Widget(/* ) {",
            "WithComment::WithComment() { }",
            "*/",
            "auto text = R\"fixture(",
            "FromLiteral::FromLiteral() { }",
            ")fixture\";",
            "// ordinary comment \\",
            "FromSplice::FromSplice() { }",
            "Unfinished::Unfinished(",
            "int Following() { return 2; }",
            "Widget::Widget = delete;"
        ];
        var rows = RepoIndexService.ExtractSymbols("code" + extension, lines);
        Assert.Equal(new[]
        {
            ("Widget::Widget", 3), ("example::Widget::~Widget", 4)
        }, rows.Where(row => row.Name.Contains("::", StringComparison.Ordinal))
            .Select(row => (row.Name, row.LineNumber)));
        Assert.Contains(rows, row => row.Name == "Stable" && row.LineNumber == 1);
        Assert.Equal("Widget::Widget(int value) {", rows.Single(row => row.LineNumber == 3).Signature);
    }

    [Fact]
    public void C_family_ordinary_routes_remain_unchanged_and_cancel_before_admission()
    {
        Assert.Empty(RepoIndexService.ExtractSymbols("code.c", ["Widget::Widget() { }"]));
        Assert.Equal(new[] { "local.hpp" }, RepoIndexService.ExtractImportSpecs("code.cpp",
            ["Widget::Widget() { }", "#include \"local.hpp\""]));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            RepoIndexService.ExtractSymbols("code.cpp", ["Widget::Widget() { }"], canceled.Token));
    }

    [Fact]
    public void Exact_saved_lines_follow_changed_and_renamed_files_without_replacing_untouched_records()
    {
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("parux-cpp-definitions-");
        try
        {
            string root = temporary.CreateSubdirectory("repo").FullName;
            string state = temporary.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph)
            {
                GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>()
            };
            const string original = "widget.cpp", next = "renamed.cpp", control = "stable.hpp";
            string At(string path) => Path.Combine(root, path);
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(At(path))));
            void Publish(string[] changed, string[]? removed = null) =>
                index.ReindexVerifiedFiles(root, changed, removed ?? [], default, Hash);
            string key = RepoIndexService.RepoScope(root)["repo-index:".Length..^2];
            string db = Path.Combine(state, "context-graph.db");
            SavedRepoSymbolSearchResult Read(string query, string? file = null) =>
                SavedRepoSymbolReader.Read(db, key, query, default, file, filterFile: file is not null);
            string SymbolId(string name) => Assert.Single(graph.ListEntities("symbol"), item => item.Name == name).Id;
            string FileId(string name) => Assert.Single(graph.ListEntities("file"), item => item.Name == name).Id;
            void AssertExact(string query, string file, int physicalLine)
            {
                var response = Read(query, file);
                Assert.Equal("indexed", response.Status);
                Assert.Equal(new(query, file, physicalLine), Assert.Single(response.Symbols));
            }

            File.WriteAllText(At(original), "Widget::Widget(int c) { }\nWidget::~Widget() { }\n");
            File.WriteAllText(At(control), "Stable::Stable() { }\n");
            Publish([original, control]);
            AssertExact("Widget::Widget", original, 1);
            AssertExact("Widget::~Widget", original, 2);
            AssertExact("Stable::Stable", control, 1);
            string stableId = SymbolId("Stable::Stable"), stableFileId = FileId(control);
            string note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Synthetic owner note" }).Id;
            string link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = stableId, ToEntityId = note, RelationType = "related", Source = "owner-test" }).Id;

            File.WriteAllText(At(original), "// revised header\nWidget::Widget() { }\n/*\nWidget::~Widget() { }\n*/\n");
            Publish([original]);
            AssertExact("Widget::Widget", original, 2);
            Assert.Empty(Read("Widget::~Widget").Symbols);

            File.Move(At(original), At(next));
            Publish([next], [original]);
            AssertExact("Widget::Widget", next, 2);
            Assert.Equal("not_indexed", Read("Widget::Widget", original).Status);
            Assert.Equal(new("Widget::Widget", next, 2), Assert.Single(Read("Widget::Widget").Symbols));
            AssertExact("Stable::Stable", control, 1);
            Assert.Equal(stableId, SymbolId("Stable::Stable"));
            Assert.Equal(stableFileId, FileId(control));
            Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == link);
            Assert.Equal(0, index.GitHistoryProbeCountForTest);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temporary.Delete(recursive: true); }
    }
}
