using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedConstructorDeclarationTests
{
    [Fact]
    public void Constructors_find_the_actual_name_token_in_a_nested_generic_owner()
    {
        var symbols = CSharpDeclarationIndex.TryRead(
        [
            "namespace Lighthouse;",
            "class Bay<T> {",
            "    public class @Lamp {",
            "        static Lamp() {}",
            "        public",
            "            Lamp() {}",
            "        public Lamp(int height, int width = 24) {}",
            "    }",
            "}"
        ])!;
        Assert.Contains(symbols, row => row.Name == "Lamp" && row.LineNumber == 3);
        Assert.Contains(symbols, row => row.Name == "Lamp" && row.LineNumber == 4);
        var zero = Assert.Single(symbols, row => row.Name == "constructor Lighthouse.Bay<>.Lamp/0");
        Assert.Equal(6, zero.LineNumber);
        Assert.Equal("constructor Lighthouse.Bay<>.@Lamp/0", zero.Signature);
        var two = Assert.Single(symbols, row => row.Name == "constructor Lighthouse.Bay<>.Lamp/2");
        Assert.Equal(7, two.LineNumber);
        Assert.DoesNotContain("width", two.Signature);
    }

    [Fact]
    public void Same_arity_primary_and_partial_competitors_do_not_get_an_exact_location()
    {
        var symbols = CSharpDeclarationIndex.TryRead(
        [
            "namespace Lighthouse {",
            "partial class Panel(int hours) {",
            "    public Panel(string title) : this(title.Length) {}",
            "}",
            "partial class Panel {",
            "    public Panel() : this(0) {}",
            "    public Panel(int x, int y) : this(x+y) {}",
            "    public Panel(string title, int height) : this(title.Length+height) {}",
            "}",
            "}"
        ])!;
        Assert.DoesNotContain(symbols, row => row.Name == "constructor Lighthouse.Panel/1"
            || row.Name == "constructor Lighthouse.Panel/2");
        Assert.Equal(6, Assert.Single(symbols, row => row.Name == "constructor Lighthouse.Panel/0").LineNumber);
        Assert.Contains(symbols, row => row.Name == "Panel" && row.LineNumber == 7);
        Assert.Contains(symbols, row => row.Name == "Panel" && row.LineNumber == 8);
    }

    [Fact]
    public void Record_and_struct_constructors_remain_distinct_from_primary_and_static_declarations()
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "namespace Fixtures;",
            "record struct Pair(int X, int Y) {",
            "    static Pair() {}",
            "    public Pair(int x) : this(x, x) {}",
            "}",
            "class Lamp { static Lamp() {} }"
        ])!;
        Assert.Equal(4, Assert.Single(rows, row => row.Name == "constructor Fixtures.Pair/1").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name == "constructor Fixtures.Pair/0"
            || row.Name == "constructor Fixtures.Pair/2" || row.Name == "constructor Fixtures.Lamp/0");
    }

    [Fact]
    public void Separately_qualified_owners_do_not_borrow_the_other_line()
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "namespace East { class Lamp { public Lamp(int brightness) {} } }",
            "namespace West { class Lamp { public Lamp(int brightness) {} } }"
        ])!;
        Assert.Equal(1, Assert.Single(rows, row => row.Name == "constructor East.Lamp/1").LineNumber);
        Assert.Equal(2, Assert.Single(rows, row => row.Name == "constructor West.Lamp/1").LineNumber);
    }
}
