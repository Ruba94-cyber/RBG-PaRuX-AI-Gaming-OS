using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexJavaScriptAstTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Reads_lexical_declarations_at_exact_identifier_lines_without_executing_code(string extension)
    {
        string[] lines =
        [
            "#!/usr/bin/env node",
            "throw new Error('would fail if executed');",
            "const text = `",
            "function NotADeclaration() {}",
            "`;",
            "const plain = 3,",
            "    compute = (n) => n + 1;",
            "class",
            "  Meter {",
            "    #field = 0;",
            "    value() { return this.#field; }",
            "    [getDynamicName()]() {}",
            "}",
            "function",
            "  render(node) { return node; }"
        ];
        var rows = RepoIndexService.ExtractSymbols("src/mod" + extension, lines);
        Assert.Equal(new[]
        {
            ("compute", "function compute", 7),
            ("Meter", "class Meter", 9),
            ("value", "method value", 11),
            ("render", "function render", 15)
        }, rows);
    }

    [Fact]
    public void Reads_named_module_exports_without_indexing_imported_or_anonymous_names()
    {
        var rows = RepoIndexService.ExtractSymbols("src/export.mjs",
        [
            "import input from './not-loaded.js';",
            "export function open() {}",
            "export const initialize = function () {};",
            "export { open as alias };",
            "export default class { visible() {} }"
        ]);
        Assert.Equal(new[] { "open", "initialize", "visible" }, rows.Select(row => row.Name));
    }

    [Fact]
    public void Keeps_incomplete_and_TypeScript_sources_on_the_existing_textual_path()
    {
        Assert.Contains(RepoIndexService.ExtractSymbols("src/incomplete.js", ["function local(value) {"]),
            row => row.Name == "local");
        Assert.Contains(RepoIndexService.ExtractSymbols("src/typed.ts", ["export type Result = { ok: boolean };"]),
            row => row.Name == "Result");
    }

    [Fact]
    public void Applies_bounded_ast_admission_and_preserves_caller_cancellation()
    {
        Assert.Null(JavaScriptDeclarationIndex.TryRead(".js", [new string(' ', 256 * 1024)], CancellationToken.None));
        Assert.Null(JavaScriptDeclarationIndex.TryRead(".js", [new string(';', 25 * 1024)], CancellationToken.None));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            RepoIndexService.ExtractSymbols("src/cancel.js", ["function sample() {}"], cancel.Token));
    }
}
