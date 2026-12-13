using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedEnumDelegateDeclarationTests
{
    [Fact]
    public void Shared_nested_enums_use_the_exact_physical_identifier()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { public enum",
            "    @State { Ready } }",
            "#line 800",
            "class Other { public enum State { Idle } }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Example.Worker<>.State", "nested type Example.Worker<>.@State", 3),
            ("nested type Example.Other.State", "nested type Example.Other.State", 5)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "State.Ready" && row.LineNumber == 3);
    }

    [Fact]
    public void Same_owner_distinct_delegate_arities_are_exact_and_keep_simple_names()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker { delegate void",
            "    Done<T>(T value);",
            "    delegate void Done<T, U>(T first, U second); }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Worker.Done<>", "nested type Worker.Done<>", 2),
            ("nested type Worker.Done<,>", "nested type Worker.Done<,>", 3)
        }, Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "Done"));
    }

    [Fact]
    public void Delegate_and_nested_other_type_share_the_same_qualification_rules()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker { delegate void Done(); }",
            "class Other { class Done { } }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Worker.Done", "nested type Worker.Done", 1),
            ("nested type Other.Done", "nested type Other.Done", 2)
        }, Qualified(rows));
    }

    [Fact]
    public void Repeated_enum_or_delegate_identity_cannot_choose_an_arbitrary_location()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker { enum State { First } delegate void Done<T>(); }",
            "partial class Worker { enum @State { Second } delegate void @Done<T>(); }",
            "class Other { enum State { Third } delegate void Done<T>(); }"
        ])!;
        Assert.Equal(new[]
        {
            ("nested type Other.State", "nested type Other.State", 3),
            ("nested type Other.Done<>", "nested type Other.Done<>", 3)
        }, Qualified(rows));
        Assert.Equal(3, rows.Count(row => row.Name == "State"));
        Assert.Equal(3, rows.Count(row => row.Name == "Done"));
    }

    [Fact]
    public void Top_level_delegate_does_not_create_a_nested_symbol()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker { delegate void Done<T>(); }",
            "delegate void Done<T>();"
        ])!;
        Assert.Empty(Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "Done"));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("nested type ", StringComparison.Ordinal));
}
