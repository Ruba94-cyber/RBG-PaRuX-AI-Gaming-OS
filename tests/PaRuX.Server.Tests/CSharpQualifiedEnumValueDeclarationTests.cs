using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedEnumValueDeclarationTests
{
    [Fact]
    public void Shared_enum_values_have_exact_physical_lines_and_owner_arity()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace @Fixture;",
            "class Worker<T> { enum @State {",
            "    @Ready = privateInitializer } }",
            "#line 800",
            "class Worker<T, U> { enum State {",
            "    Ready } }",
            "enum State {",
            "    Ready }"
        ])!;
        Assert.Equal(new[]
        {
            ("enum value Fixture.Worker<>.State.Ready", "enum value @Fixture.Worker<>.@State.@Ready", 3),
            ("enum value Fixture.Worker<,>.State.Ready", "enum value @Fixture.Worker<,>.State.Ready", 6),
            ("enum value Fixture.State.Ready", "enum value @Fixture.State.Ready", 8)
        }, Qualified(rows));
        Assert.Equal(3, rows.Count(row => row.Name == "State.Ready"));
    }

    [Fact]
    public void Repeated_qualified_values_never_pick_an_arbitrary_declaration()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example { enum State { Ready } }",
            "namespace @Example { enum @State { @Ready } }",
            "namespace Other { enum State { Ready } }",
            "enum Unrelated { One }"
        ])!;
        Assert.Equal(("enum value Other.State.Ready", "enum value Other.State.Ready", 3), Assert.Single(Qualified(rows)));
    }

    [Fact]
    public void A_global_and_namespace_enum_keep_distinct_locations()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "enum State { Ready }",
            "namespace Example { enum State { Ready } }"
        ])!;
        Assert.Equal(new[]
        {
            ("enum value State.Ready", "enum value State.Ready", 1),
            ("enum value Example.State.Ready", "enum value Example.State.Ready", 2)
        }, Qualified(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("enum value ", StringComparison.Ordinal));
}
