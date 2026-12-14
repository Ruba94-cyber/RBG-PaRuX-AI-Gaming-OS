using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpNestedLocalFunctionDeclarationTests
{
    [Fact]
    public void Nested_declarations_append_an_exact_physical_line_and_keep_the_existing_prefix()
    {
        string[] source =
        [
            "#line 800",
            "namespace Demo.Tools;",
            "class Parser {",
            "    void Read() {",
            "        void Split() {",
            "            [Marker] static void",
            "            @checked() {",
            "                void Normalize() {}",
            "            }",
            "            Action lambda = () => { void Hidden() {} };",
            "        }",
            "    }",
            "}"
        ];
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal("Demo.Tools.Parser.Read.Split", rows[2].Name);
        Assert.Equal("namespace Demo.Tools", rows[3].Name);
        Assert.Equal(("Demo.Tools.Parser.Read.Split.checked", "Demo.Tools.Parser.Read.Split.@checked", 7), rows[4]);
        Assert.Equal(("Demo.Tools.Parser.Read.Split.checked.Normalize", "Demo.Tools.Parser.Read.Split.@checked.Normalize", 8), rows[5]);
        Assert.Equal(6, rows.Count);
    }

    [Fact]
    public void Overloads_and_ambiguous_local_ancestors_never_choose_one_location()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Demo;",
            "abstract class Parser {",
            "    abstract void Read(int parameter);",
            "    void Read() { void Split() { void Other() {} } }",
            "    void Process() {",
            "        void Root() {",
            "            if (false) { void Decode() { void First() {} } }",
            "            if (true) { void Decode() { void Second() {} } }",
            "            void Kept() {}",
            "        }",
            "    }",
            "}"
        ])!;
        Assert.DoesNotContain(rows, row => row.Name.Contains(".Read.Split.Other", StringComparison.Ordinal)
            || row.Name.Contains(".Decode", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Name == "Demo.Parser.Process.Root.Kept" && row.LineNumber == 9);
    }

    [Fact]
    public void Bound_keeps_only_the_supported_lexical_depth_and_no_bodies()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Parser { void Read() {",
            "    void A() {",
            "        void B() {",
            "            void C() {",
            "                void D() {",
            "                    void E() {}",
            "                }",
            "            }",
            "        }",
            "    }",
            "} }"
        ])!;
        Assert.Contains(rows, row => row.Name == "Parser.Read.A.B.C.D" && row.LineNumber == 5);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".E", StringComparison.Ordinal));
        Assert.Throws<OperationCanceledException>(() => CSharpDeclarationIndex.TryRead(["class Parser {}"], new(canceled: true)));
    }

    [Fact]
    public void Supplemental_scan_overflow_keeps_the_prior_local_and_all_legacy_rows_only()
    {
        var lines = new[] { "class Parser { void Read() { void Outer() {" }
            .Concat(Enumerable.Range(0, 1025).Select(i => $"void Nested{i}() {{}}"))
            .Append("} } }").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(new[] { "Parser", "Read", "Parser.Read.Outer" }, rows.Select(row => row.Name));
    }
}
