using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CppQualifiedFunctionSavedSymbolsTests
{
    [Fact]
    public void Adds_only_exact_unambiguous_physical_qualified_definitions_after_existing_symbols()
    {
        string[] lines =
        [
            "int ns::Decoder::Read() const { return 1; }",
            "inline bool ns::Encoder::Read(int value) noexcept { return value > 0; }",
            "int Forward::Read();",
            "Start::Read() { }",
            "return NotCode::Read() {",
            "int Numbers::Read(7) {",
            "int Overloaded::Read(int a) { return a; }",
            "int Overloaded::Read(long a) { return 0; }",
            "int OnlyCase::Read() { return 1; }",
            "int onlycase::Read() { return 2; }",
            "/*",
            "int Comment::Read() { return 0; }",
            "*/",
            "auto raw = R\"fixture(",
            "int Literal::Read() { return 0; }",
            ")fixture\";",
            "// ordinary comment \\",
            "int Splice::Read() { return 0; }",
            "#define LOCAL int Macro::Read() { return 0; }",
            "int Multi::Read()",
            "{ return 0; }",
            "Widget::Widget() { }"
        ];

        var rows = RepoIndexService.ExtractSymbols("code.cpp", lines);
        Assert.Equal(new[]
        {
            ("Widget::Widget", 22), ("ns::Decoder::Read", 1), ("ns::Encoder::Read", 2)
        }, rows.Where(row => row.Name.Contains("::", StringComparison.Ordinal))
            .Select(row => (row.Name, row.LineNumber)));
        Assert.Contains(rows, row => row.Name == "Read" && row.LineNumber == 1);
        Assert.Contains(rows, row => row.Name == "Read" && row.LineNumber == 2);
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("code.c", lines),
            row => row.Name.Contains("::", StringComparison.Ordinal));
    }

    [Fact]
    public void Saved_duplicate_leaf_names_have_distinct_qualified_locations_on_cold_and_changed_sync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-cpp-qualified-methods-");
        try
        {
            string root = temp.CreateSubdirectory("repo").FullName;
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph)
            {
                GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>()
            };
            const string main = "main.cpp", control = "stable.hpp";
            string At(string path) => Path.Combine(root, path);
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(At(path))));
            void Publish(params string[] changed) => index.ReindexVerifiedFiles(root, changed, [], default, Hash);
            string key = RepoIndexService.RepoScope(root)["repo-index:".Length..^2];
            string db = Path.Combine(state, "context-graph.db");
            SavedRepoSymbolSearchResult Read(string query, string file) =>
                SavedRepoSymbolReader.Read(db, key, query, default, file, filterFile: true);
            string SymbolId(string name) => Assert.Single(graph.ListEntities("symbol"), item => item.Name == name).Id;
            string FileId(string name) => Assert.Single(graph.ListEntities("file"), item => item.Name == name).Id;
            void AssertExact(string query, string file, int physicalLine)
            {
                var response = Read(query, file);
                Assert.Equal("indexed", response.Status);
                Assert.Equal(new(query, file, physicalLine), Assert.Single(response.Symbols));
            }

            File.WriteAllText(At(main), "int Decoder::Read() { return 1; }\nint Encoder::Read() { return 2; }\n");
            File.WriteAllText(At(control), "bool Stable::Ready() const { return true; }\n");
            Publish(main, control);
            AssertExact("Decoder::Read", main, 1);
            AssertExact("Encoder::Read", main, 2);
            AssertExact("Stable::Ready", control, 1);
            string stableId = SymbolId("Stable::Ready"), stableFileId = FileId(control);
            string note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Synthetic owner note" }).Id;
            string link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = stableId, ToEntityId = note, RelationType = "related", Source = "owner-test" }).Id;

            File.WriteAllText(At(main), "// edit\nint Decoder::Read() { return 1; }\n"
                + "int Encoder::Read(int arg) { return arg; }\nint Encoder::Read(long arg) { return 2; }\n");
            Publish(main);
            AssertExact("Decoder::Read", main, 2);
            Assert.Empty(Read("Encoder::Read", main).Symbols);
            AssertExact("Stable::Ready", control, 1);
            Assert.Equal(stableId, SymbolId("Stable::Ready"));
            Assert.Equal(stableFileId, FileId(control));
            Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == link);
            Assert.Equal(0, index.GitHistoryProbeCountForTest);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
    }
}
