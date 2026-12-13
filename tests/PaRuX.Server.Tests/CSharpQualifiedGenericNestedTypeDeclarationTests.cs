using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedGenericNestedTypeDeclarationTests
{
    [Fact]
    public void Shared_generic_leaf_uses_owner_and_arity_at_the_physical_identifier()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { class @event {",
            "    public class",
            "        @Node<U> { }",
            "    public record Node<U, V>;",
            "}}",
            "#line 800",
            "struct Other { public interface Node<U> { } }",
            "class Node<U> { }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Example.Worker<>.event.Node<>", "nested type Example.Worker<>.@event.@Node<>", 4),
            ("nested type Example.Worker<>.event.Node<,>", "nested type Example.Worker<>.@event.Node<,>", 5),
            ("nested type Example.Other.Node<>", "nested type Example.Other.Node<>", 8)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "Node" && row.LineNumber == 9);
    }

    [Fact]
    public void Distinct_arity_in_the_same_owner_disambiguates_without_replacing_simple_names()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker { class Node<T> { }",
            "class Node<T, U> { } }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Worker.Node<>", "nested type Worker.Node<>", 1),
            ("nested type Worker.Node<,>", "nested type Worker.Node<,>", 2)
        }, Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "Node"));
    }

    [Fact]
    public void Same_owner_and_arity_partial_locations_do_not_gain_an_arbitrary_alias()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker { partial class Node<T> { } }",
            "partial class Worker { partial class @Node<T> { } }",
            "class Other { class Node<T> { } }",
            "class NonGeneric { class Node { } }"
        ])!;
        Assert.Equal(("nested type Other.Node<>", "nested type Other.Node<>", 3), Assert.Single(Qualified(rows)));
    }

    [Fact]
    public void Lone_generic_nested_type_preserves_existing_projection()
    {
        var rows = CSharpDeclarationIndex.TryRead(["class Outer { class Node<T> { } }", "class Node<T> { }"])!;
        Assert.Empty(Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "Node"));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("nested type ", StringComparison.Ordinal));
}
