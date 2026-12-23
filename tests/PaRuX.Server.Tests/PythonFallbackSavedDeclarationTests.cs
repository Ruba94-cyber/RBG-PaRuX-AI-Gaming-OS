using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonFallbackSavedDeclarationTests
{
    [Theory]
    [InlineData(".py")]
    [InlineData(".pyi")]
    public void Textual_declarations_ignore_literal_body_rows_without_swallowing_real_physical_headers(string extension)
    {
        string[] lines =
        [
            "\"\"\"Documentation",
            "class FromDocumentation:",
            "    def FakeMethod(self): ...",
            "\"\"\"",
            "literal = fr\"\"\"example {'('}",
            "async def FromLiteral(): ...",
            "\"\"\"",
            "# unbalanced prose (",
            "def Actual(",
            "    marker=\"(\",  # () in comment",
            "    closer=\")\"",
            "): ...",
            "async def Next(): ...",
            "class Control:",
            "    def Stable(self): ..."
        ];
        var rows = RepoIndexService.ExtractSymbols("code" + extension, lines);
        Assert.Equal(new[]
        {
            ("Actual", 9), ("Next", 13), ("Control", 14), ("Stable", 15)
        }, rows.Select(row => (row.Name, row.LineNumber)));
        Assert.Equal("def Actual( marker=\"(\",  # () in comment closer=\")\" ): ...", rows[0].Signature);
        Assert.Equal("async def Next(): ...", rows[1].Signature);
        Assert.Equal("def Stable(self): ...", rows[3].Signature);
    }

    [Fact]
    public void Ordinary_complete_signatures_and_comment_only_following_lines_remain_independent()
    {
        string[] lines = ["class Ordinary:", "    def Method(", "        self, value: str = 'a'", "    ): pass",
            "# prose parentheses ((((((", "async def Separate(): pass"];
        var rows = RepoIndexService.ExtractSymbols("normal.py", lines);
        Assert.Equal(new[]
        {
            ("Ordinary", "class Ordinary:", 1),
            ("Method", "def Method( self, value: str = 'a' ): pass", 2),
            ("Separate", "async def Separate(): pass", 6)
        }, rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Verified_cold_then_incremental_saved_symbols_use_source_lines_and_keep_untouched_identities(bool stubHasExample)
    {
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("parux-python-fallback-");
        try
        {
            string root = temporary.CreateSubdirectory("repo").FullName;
            string state = temporary.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph)
            {
                GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>()
            };
            const string runtime = "model.py", stub = "model.pyi";
            string source = Path.Combine(root, runtime), declaration = Path.Combine(root, stub);
            File.WriteAllText(source, "def BecomesExample(): pass\nclass StableRuntime:\n    pass\n");
            File.WriteAllText(declaration, stubHasExample
                ? "\"\"\"Stub examples\nclass ImaginaryStub: ...\n\"\"\"\nclass StableStub: ...\n"
                : "# notes\n# a separate line\n# no example\nclass StableStub: ...\n");
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path))));
            void Publish(params string[] changed) => index.ReindexVerifiedFiles(root, changed, [], default, Hash);
            string key = RepoIndexService.RepoScope(root)["repo-index:".Length..^2];
            string db = Path.Combine(state, "context-graph.db");
            SavedRepoSymbolSearchResult Read(string query, string? file = null) =>
                SavedRepoSymbolReader.Read(db, key, query, default, file, filterFile: file is not null);
            SavedRepoSymbol Exact(string query, string file)
            {
                var response = Read(query, file);
                Assert.Equal("indexed", response.Status);
                return Assert.Single(response.Symbols);
            }
            Publish(runtime, stub);
            Assert.Equal(new("BecomesExample", runtime, 1), Exact("BecomesExample", runtime));
            Assert.Equal(new("StableStub", stub, 4), Exact("StableStub", stub));
            Assert.Empty(Read("ImaginaryStub").Symbols);
            string savedStub = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "StableStub").Id;
            string savedStubFile = Assert.Single(graph.ListEntities("file"), item => item.Name == stub).Id;
            string ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Synthetic owner note" }).Id;
            string manualLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = savedStub, ToEntityId = ownerNote, RelationType = "related", Source = "owner-test" }).Id;

            File.WriteAllText(source, "\"\"\"Example\ndef BecomesExample(): pass\n\"\"\"\n# unmatched (\nclass StableRuntime:\n    pass\n");
            Publish(runtime);
            Assert.Empty(Read("BecomesExample").Symbols);
            Assert.Equal(new("StableRuntime", runtime, 5), Exact("StableRuntime", runtime));
            Assert.Equal(new("StableStub", stub, 4), Exact("StableStub", stub));
            Assert.Equal(savedStub, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "StableStub").Id);
            Assert.Equal(savedStubFile, Assert.Single(graph.ListEntities("file"), item => item.Name == stub).Id);
            Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == manualLink);
            Assert.Equal(0, index.GitHistoryProbeCountForTest);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temporary.Delete(recursive: true); }
    }

    [Fact]
    public void Lexical_masking_still_leaves_import_routes_and_cancellation_unchanged()
    {
        string[] lines = ["from .before import Thing", "details = \"\"\"", "from .phantom import Thing", "\"\"\"",
            "from .after import Thing"];
        Assert.Equal(new[] { ".before", ".after" }, RepoIndexService.ExtractImportSpecs("source.py", lines));
        Assert.Empty(RepoIndexService.ExtractImportSpecs("source.pyi", lines));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => RepoIndexService.ExtractSymbols("source.py", lines, canceled.Token));
    }
}
