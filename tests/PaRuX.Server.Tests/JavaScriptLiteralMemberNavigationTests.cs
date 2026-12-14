using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptLiteralMemberNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Literal_method_and_callable_field_keep_exact_key_lines_and_legacy_order(string extension)
    {
        string[] lines =
        [
            "class Panel {",
            "  ['refresh-view']() {}",
            "  'draw-card' = () => true;",
            "  oldMethod() {}",
            "  oldField = function () {};",
            "}",
            "const Preview = class InternalName {",
            "  oldPreview() {}",
            "  [",
            "    'paint-frame'",
            "  ]() {}",
            """  ["\u0072ead-preview"] = function() {};""",
            "};"
        ];
        var rows = Assert.IsType<List<(string Name, string Signature, int LineNumber)>>(
            JavaScriptDeclarationIndex.TryRead(extension, lines, CancellationToken.None));
        Assert.Equal(new[]
        {
            ("Panel", "class Panel", 1),
            ("oldMethod", "method oldMethod", 4),
            ("oldField", "callable field oldField", 5),
            ("Preview", "class Preview", 7),
            ("oldPreview", "method oldPreview", 8),
            ("refresh-view", "method refresh-view", 2),
            ("draw-card", "callable field draw-card", 3),
            ("paint-frame", "method paint-frame", 10),
            ("read-preview", "callable field read-preview", 12),
            ("Panel.prototype.refresh-view", "instance method Panel.prototype.refresh-view", 2),
            ("Panel.prototype.oldMethod", "instance method Panel.prototype.oldMethod", 4),
            ("Preview.prototype.oldPreview", "instance method Preview.prototype.oldPreview", 8),
            ("Preview.prototype.paint-frame", "instance method Preview.prototype.paint-frame", 10)
        }, rows);
    }

    [Fact]
    public void Dynamic_keys_unbound_classes_and_noncallable_or_unrepresentable_members_are_not_invented()
    {
        string[] lines =
        [
            "class Visible {",
            "  constructor() {}",
            "  [prefix + '-view']() {}",
            "  [prefix] = () => true;",
            "  'plain-value' = 12;",
            "  #privateWork() {}",
            """  "\u0000escaped-control"() {}""",
            """  "\uD800bad-unicode"() {}""",
            "  ''() {}",
            "  'usable action'() {}",
            "}",
            "wrap(class { 'unbound action'() {} });"
        ];
        var rows = Assert.IsType<List<(string Name, string Signature, int LineNumber)>>(
            JavaScriptDeclarationIndex.TryRead(".js", lines, CancellationToken.None));
        Assert.Equal(new[]
        {
            ("Visible", "class Visible", 1),
            ("usable action", "method usable action", 10)
        }, rows);
    }

    [Fact]
    public void Earlier_identifier_rows_keep_priority_at_the_declaration_budget()
    {
        string[] lines = new[] { "class Panel { 'low-priority'() {}" }
            .Concat(Enumerable.Range(0, 1024).Select(i => "old" + i + "() {}"))
            .Append("}").ToArray();
        var rows = Assert.IsType<List<(string Name, string Signature, int LineNumber)>>(
            JavaScriptDeclarationIndex.TryRead(".js", lines, CancellationToken.None));
        Assert.Equal(1024, rows.Count);
        Assert.Equal(("old1022", "method old1022", 1024), rows[^1]);
        Assert.DoesNotContain(rows, row => row.Name == "low-priority");
    }

    [Fact]
    public void Cancelled_syntax_never_returns_a_partial_projection()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => JavaScriptDeclarationIndex.TryRead(".mjs",
            ["export class Panel { ['refresh-view']() {} }"], new CancellationToken(canceled: true)));
    }
}
