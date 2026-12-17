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

    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Reads_public_callable_fields_without_conflating_other_members(string extension)
    {
        var rows = RepoIndexService.ExtractSymbols("src/widget" + extension,
        [
            "class Widget {",
            "    run =",
            "      (value) => value;",
            "    static restore = function () {};",
            "    #hidden = () => true;",
            "    [getName()] = () => false;",
            "    ordinary = () => 1;",
            "    ordinary() {}",
            "    count = 2;",
            "    callback = factory();",
            "}"
        ]);
        Assert.Equal(new[]
        {
            ("Widget", "class Widget", 1),
            ("ordinary", "method ordinary", 8),
            ("run", "callable field run", 2),
            ("restore", "callable field restore", 4),
            ("ordinary", "callable field ordinary", 7),
            ("Widget.restore", "static callable field Widget.restore", 4)
        }, rows);
    }

    [Fact]
    public void Keeps_existing_declarations_at_the_budget_even_with_early_callable_fields()
    {
        string[] lines = ["class Widget { first = () => true; }",
            .. Enumerable.Range(1, 1023).Select(n => $"function existing{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("src/widget.mjs", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal("existing1023", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "first");
    }

    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Reads_direct_class_expressions_at_the_local_binding(string extension)
    {
        var rows = RepoIndexService.ExtractSymbols("src/bindings" + extension,
        [
            "const notAClass = 0,",
            "    Local =",
            "      class Internal {",
            "        constructor() {}",
            "        nestedMethod() { return class Expression { notDirect() {} }; }",
            "        static restore() {}",
            "        get state() { return 1; }",
            "        #hidden() {}",
            "        ['computed']() {}",
            "        'literal'() {}",
            "        run = () => true;",
            "        static restoreFrom = function () {};",
            "        #hiddenField = () => true;",
            "        [dynamic()] = () => false; [dynamicMethod()]() {}",
            "        'literalField' = () => true;",
            "        count = 2;",
            "        callback = factory();",
            "      },",
            "    Anonymous = class { visible() {} };",
            "const Factory = build(class Input { wrapped() {} });",
            "consume(class Argument { argumentMethod() {} });",
            "class Old { callable = () => true; }"
        ]);
        Assert.Equal(new[]
        {
            ("Old", "class Old", 22),
            ("callable", "callable field callable", 22),
            ("Local", "class Local", 2),
            ("Anonymous", "class Anonymous", 19),
            ("nestedMethod", "method nestedMethod", 5),
            ("restore", "method restore", 6),
            ("state", "method state", 7),
            ("visible", "method visible", 19),
            ("run", "callable field run", 11),
            ("restoreFrom", "callable field restoreFrom", 12),
            // A computed syntax form with a direct string literal is still
            // an exact key. Append these at the physical key token lines.
            ("computed", "method computed", 9),
            ("literal", "method literal", 10),
            ("literalField", "callable field literalField", 15),
            // Unknown instance keys do not compete with a static declaration.
            ("Local.restore", "static method Local.restore", 6),
            ("Anonymous.prototype.visible", "instance method Anonymous.prototype.visible", 19),
            ("Local.restoreFrom", "static callable field Local.restoreFrom", 12)
        }, rows);
        Assert.DoesNotContain(rows, row => row.Name is "dynamic" or "dynamicMethod" or "constructor"
            or "hidden" or "hiddenField" or "count" or "callback" or "notAClass" or "Internal"
            or "Expression" or "notDirect" or "Factory" or "Input" or "wrapped" or "Argument" or "argumentMethod");
    }

    [Fact]
    public void Class_expression_methods_do_not_displace_existing_class_bindings_at_the_budget()
    {
        string[] lines = ["const Local = class { unprojected() {} }, Later = class { alsoUnprojected() {} };",
            .. Enumerable.Range(1, 1022).Select(n => $"function existing{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("src/widget.mjs", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal(new[] { "Local", "Later" }, rows.TakeLast(2).Select(row => row.Name));
        Assert.DoesNotContain(rows, row => row.Name is "unprojected" or "alsoUnprojected");
    }

    [Fact]
    public void Class_expression_fields_do_not_displace_methods_in_later_class_bindings_at_the_budget()
    {
        string[] lines = ["const Local = class { field = () => true; first() {} }, Later = class { last() {} };",
            .. Enumerable.Range(1, 1020).Select(n => $"function existing{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("src/widget.mjs", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal(new[] { "Local", "Later", "first", "last" }, rows.TakeLast(4).Select(row => row.Name));
        Assert.DoesNotContain(rows, row => row.Name == "field");
    }

    [Fact]
    public void Class_bindings_do_not_displace_existing_callable_fields_at_the_budget()
    {
        string[] lines = ["const Local = class {};",
            "class Widget { retained = () => true; }",
            .. Enumerable.Range(1, 1022).Select(n => $"function existing{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("src/widget.mjs", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal("retained", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "Local");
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
