using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedNamespaceTypeDeclarationTests
{
    [Fact]
    public void Same_short_name_keeps_each_namespace_kind_and_physical_identifier()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace @First { namespace Sub { public class",
            "    @Widget { public class Inner {} } } }",
            """#line 91 "mapped.cs" """,
            "namespace Second.Sub { public interface Widget {} }",
            "#line default",
            "namespace Third { public readonly record struct Widget(int Value); }",
            "namespace Fourth { public record Widget; }",
            "namespace Fifth { public struct Widget {} }",
            "namespace Sixth { public enum Widget { A } }",
            "namespace Seventh { public delegate void Widget<T>(); }",
        ])!;
        Assert.Equal(new[]
        {
            ("namespace type First.Sub.Widget", "class @First.Sub.@Widget", 2),
            ("namespace type Second.Sub.Widget", "interface Second.Sub.Widget", 4),
            ("namespace type Third.Widget", "record struct Third.Widget", 6),
            ("namespace type Fourth.Widget", "record Fourth.Widget", 7),
            ("namespace type Fifth.Widget", "struct Fifth.Widget", 8),
            ("namespace type Sixth.Widget", "enum Sixth.Widget", 9),
            ("namespace type Seventh.Widget<>", "delegate Seventh.Widget<>", 10)
        }, Qualified(rows));
        Assert.Equal(new[] { 2, 4, 6, 7, 8, 9, 10 }, rows.Where(row => row.Name == "Widget").Select(row => row.LineNumber));
    }

    [Fact]
    public void Global_and_file_scoped_namespace_and_generic_arities_remain_distinct()
    {
        var global = CSharpDeclarationIndex.TryRead([
            "class Worker<T> {}",
            "namespace N { class Worker<T> {} class Worker<T,U> {} }",
        ])!;
        Assert.Equal(new[]
        {
            ("namespace type global::Worker<>", "class global::Worker<>", 1),
            ("namespace type N.Worker<>", "class N.Worker<>", 2),
            ("namespace type N.Worker<,>", "class N.Worker<,>", 2),
        }, Qualified(global));

        var fileScoped = CSharpDeclarationIndex.TryRead([
            "namespace @N.Sub;",
            "interface Node<T> {}",
            "interface Node<T,U> {}",
        ])!;
        Assert.Equal(new[]
        {
            ("namespace type N.Sub.Node<>", "interface @N.Sub.Node<>", 2),
            ("namespace type N.Sub.Node<,>", "interface @N.Sub.Node<,>", 3),
        }, Qualified(fileScoped));
    }

    [Fact]
    public void Equivalent_namespace_spellings_and_partial_or_kind_conflicts_do_not_choose_a_location()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace N.Sub { partial class Widget<T> {} }",
            "namespace @N { namespace Sub { partial class @Widget<U> {} class Shape {} } }",
            "namespace N.Sub { struct @Shape {} }",
            "namespace Elsewhere { partial class Widget<T> {} struct Shape {} }",
        ])!;
        Assert.Equal(new[]
        {
            ("namespace type Elsewhere.Widget<>", "class Elsewhere.Widget<>", 4),
            ("namespace type Elsewhere.Shape", "struct Elsewhere.Shape", 4),
        }, Qualified(rows));
        Assert.Equal(new[] { 1, 2, 4 }, rows.Where(row => row.Name == "Widget").Select(row => row.LineNumber));
    }

    [Fact]
    public void Unique_namespace_types_and_nested_names_do_not_change_bare_declaration_rows()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example { class Widget {} }",
            "class Outer { class Widget {} }",
        ])!;
        Assert.Empty(Qualified(rows));
        Assert.Equal(new[] { 1, 2 }, rows.Where(row => row.Name == "Widget").Select(row => row.LineNumber));
    }

    [Fact]
    public void An_unrepresentable_namespace_does_not_certify_an_ambiguous_leaf()
    {
        string longName = new('n', 300);
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Ready { class Widget {} }",
            $"namespace {longName} {{ class Widget {{}} }}",
            "namespace Other { class Widget {} }",
        ])!;
        Assert.Empty(Qualified(rows));
        Assert.Equal(3, rows.Count(row => row.Name == "Widget"));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        List<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("namespace type ", StringComparison.Ordinal));
}
