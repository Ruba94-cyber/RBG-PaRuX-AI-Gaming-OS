using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexJavaScriptSharedParseTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    public void Full_projection_preserves_each_mode_import_order_and_parses_once(string extension)
    {
        string path = "src/fixture" + extension;
        string[] lines =
        [
            "import './first.js';",
            "import { value } from './named.js';",
            "import './named.js';",
            "import './first.js';",
            "import './last.js';",
            "export function run() { return value; }"
        ];
        int parseAttempts = 0;
        var shared = new JavaScriptDeclarationIndex.FileSyntax(extension, lines, default, () => parseAttempts++);
        var symbols = RepoIndexService.ExtractSymbols(path, lines, jsSyntax: shared);
        Assert.Equal(1, parseAttempts);
        var imports = RepoIndexService.ExtractImportSpecs(path, lines, jsSyntax: shared);

        Assert.Equal(1, parseAttempts);
        Assert.Equal(new[] { ("run", "function run", 6) }, symbols);
        Assert.Equal(extension == ".mjs" ? new[] { "./first.js", "./named.js", "./last.js" }
            : new[] { "./named.js", "./first.js", "./last.js" }, imports);
        Assert.Equal(RepoIndexService.ExtractSymbols(path, lines), symbols);
        Assert.Equal(RepoIndexService.ExtractImportSpecs(path, lines), imports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Malformed_or_over_budget_source_refusal_is_not_retried(bool oversized)
    {
        const string extension = ".mjs";
        const string path = "src/fixture.mjs";
        string[] lines =
        [
            "import './bare.js';",
            "import value from './legacy.js';",
            "function incomplete() {",
            oversized ? new string(' ', 256 * 1024) : ""
        ];
        int parseAttempts = 0;
        var shared = new JavaScriptDeclarationIndex.FileSyntax(extension, lines, default, () => parseAttempts++);

        Assert.Contains(RepoIndexService.ExtractSymbols(path, lines, jsSyntax: shared), row => row.Name == "incomplete");
        Assert.Empty(RepoIndexService.ExtractImportSpecs(path, lines, jsSyntax: shared));
        Assert.Equal(1, parseAttempts);
    }

    [Fact]
    public void CommonJs_symbols_and_exact_literal_imports_share_one_bounded_parse()
    {
        string[] lines = ["const helper = require(", "  './helper.js');", "function run() {}"];
        int attempts = 0;
        var shared = new JavaScriptDeclarationIndex.FileSyntax(".cjs", lines, default, () => attempts++);

        Assert.Equal(new[] { ("run", "function run", 3) },
            RepoIndexService.ExtractSymbols("src/fixture.cjs", lines, jsSyntax: shared));
        Assert.Equal(new[] { "./helper.js" },
            RepoIndexService.ExtractImportSpecs("src/fixture.cjs", lines, jsSyntax: shared));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Owned_import_cap_is_applied_after_syntax_and_refusal_is_not_replaced()
    {
        string[] lines = Enumerable.Range(0, 2048).Select(i => $"import thing{i} from './legacy{i}.js';")
            .Append("import './bare.js';").ToArray();
        int parseAttempts = 0;
        var module = new JavaScriptDeclarationIndex.FileSyntax(".mjs", lines, default, () => parseAttempts++);
        var specs = RepoIndexService.ExtractImportSpecs("src/fixture.mjs", lines, jsSyntax: module);
        Assert.Equal(2048, specs.Count);
        Assert.Contains("./bare.js", specs);
        Assert.Equal(1, parseAttempts);
        var script = new JavaScriptDeclarationIndex.FileSyntax(".cjs", lines, default, () => parseAttempts++);
        Assert.Empty(RepoIndexService.ExtractImportSpecs("src/fixture.cjs", lines, jsSyntax: script));
        Assert.Equal(1, parseAttempts); // No CommonJS loader token needs an AST here.
    }

    [Fact]
    public void Standalone_or_different_source_never_reuses_previous_file_and_cancel_still_stops_cached_projection()
    {
        string[] first = ["import './old.js';", "export function first() {}"];
        string[] next = ["import './new.js';", "export function next() {}"];
        using var cts = new CancellationTokenSource();
        int parseAttempts = 0;
        var shared = new JavaScriptDeclarationIndex.FileSyntax(".js", first, cts.Token, () => parseAttempts++);
        Assert.Single(RepoIndexService.ExtractSymbols("src/fixture.js", first, cts.Token, shared));
        Assert.Equal(new[] { "./new.js" }, RepoIndexService.ExtractImportSpecs("src/fixture.js", next, cts.Token, shared));
        Assert.Equal(1, parseAttempts);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            RepoIndexService.ExtractImportSpecs("src/fixture.js", first, cts.Token, shared));
        Assert.Equal(1, parseAttempts);
    }
}
