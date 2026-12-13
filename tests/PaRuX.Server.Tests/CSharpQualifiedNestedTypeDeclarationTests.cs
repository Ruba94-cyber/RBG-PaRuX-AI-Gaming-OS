using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedNestedTypeDeclarationTests
{
    [Fact]
    public void Shared_nested_types_point_to_the_physical_token_in_the_exact_containing_type()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { class @event {",
            "    public class",
            "        @Node { }",
            "}}",
            "#line 800",
            "struct Other { public record Node; }",
            "class Node { }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Example.Worker<>.event.Node", "nested type Example.Worker<>.@event.@Node", 4),
            ("nested type Example.Other.Node", "nested type Example.Other.Node", 7)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "Node" && row.LineNumber == 8);
    }

    [Fact]
    public void Duplicate_partial_locations_do_not_gain_an_arbitrary_alias()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker { partial class Node { } }",
            "partial class Worker { partial class @Node { } }",
            "class Other { class Node { } }",
            "class Generic { class Node<T> { } }"
        ])!;
        Assert.Equal(("nested type Other.Node", "nested type Other.Node", 3), Assert.Single(Qualified(rows)));
    }

    [Fact]
    public void Single_owner_keeps_legacy_symbols_without_creating_a_qualified_alias()
    {
        var rows = CSharpDeclarationIndex.TryRead(["class Outer { class Node { } }", "class Node { }"])!;
        Assert.Empty(Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "Node"));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("nested type ", StringComparison.Ordinal));
}
