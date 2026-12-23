using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CppPhysicalDeclarationSavedSymbolsTests
{
    [Theory]
    [InlineData(".cpp")]
    [InlineData(".hpp")]
    [InlineData(".c")]
    public void Ordinary_declarations_start_on_physically_observed_code_lines(string extension)
    {
        string[] lines =
        [
            "/*",
            "struct CommentOnly {};",
            "int CommentFunction() { return 0; }",
            "*/",
            "const char* illustration = R\"fixture()",
            "struct LiteralOnly {};",
            "int LiteralFunction() { return 0; }",
            ")fixture\";",
            "// ordinary comment \\",
            "int ContinuedComment() { return 0; }",
            "struct RealRecord {};",
            "int RealFunction(",
            "    int x,",
            "    int y)",
            "{ return x + y; }",
            "int RealSpliced( \\",
            "    int value) { return value; }"
        ];

        if (extension == ".c") Array.Fill(lines, string.Empty, 4, 4); // C has no C++ raw-string syntax.

        var rows = RepoIndexService.ExtractSymbols("code" + extension, lines);
        Assert.Equal(new[]
        {
            ("RealRecord", "struct RealRecord {};", 11),
            ("RealFunction", "int RealFunction( int x, int y)", 12),
            ("RealSpliced", "int RealSpliced( \\ int value) { return value; }", 16)
        }, rows);
    }

    [Fact]
    public void Incremental_saved_index_retires_declarations_moved_into_comment_and_keeps_unrelated_ids_and_links()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-cpp-visible-symbols-");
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
            string Id(string kind, string name) => Assert.Single(graph.ListEntities(kind), row => row.Name == name).Id;

            File.WriteAllText(At(main), "struct RetiredRecord {};\nint RetiredFunction() { return 1; }\n");
            File.WriteAllText(At(control), "struct StableRecord {};\n");
            Publish(main, control);
            Assert.Equal(new("RetiredRecord", main, 1), Assert.Single(Read("RetiredRecord", main).Symbols));
            Assert.Equal(new("RetiredFunction", main, 2), Assert.Single(Read("RetiredFunction", main).Symbols));
            string stableId = Id("symbol", "StableRecord"), stableFileId = Id("file", control);
            string note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Synthetic owner note" }).Id;
            string link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = stableId, ToEntityId = note, RelationType = "related", Source = "owner-test" }).Id;

            File.WriteAllText(At(main), "/*\nstruct RetiredRecord {};\nint RetiredFunction() { return 1; }\n*/\n"
                + "int CurrentFunction(\n    int value)\n{ return value; }\n");
            Publish(main);
            Assert.Empty(Read("RetiredRecord", main).Symbols);
            Assert.Empty(Read("RetiredFunction", main).Symbols);
            Assert.Equal(new("CurrentFunction", main, 5), Assert.Single(Read("CurrentFunction", main).Symbols));
            Assert.Equal(stableId, Id("symbol", "StableRecord"));
            Assert.Equal(stableFileId, Id("file", control));
            Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == link);
            Assert.Equal(0, index.GitHistoryProbeCountForTest);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
    }
}
