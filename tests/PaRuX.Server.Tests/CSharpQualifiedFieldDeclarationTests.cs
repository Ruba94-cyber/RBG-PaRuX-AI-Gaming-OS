using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedFieldDeclarationTests
{
    [Fact]
    public void Shared_fields_use_exact_owner_and_physical_identifier_line()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { class @event {",
            "    int Extra = HiddenFirst(),",
            "        @change = HiddenSecond();",
            "}}",
            "#line 800",
            "class Other { const int change = 1; }",
            "class MerelyEvent { event System.Action change; }"
        ])!;
        Assert.Equal(new[]
        {
            ("field Example.Worker<>.event.change", "field Example.Worker<>.@event.@change", 4),
            ("field Example.Other.change", "field Example.Other.change", 7)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "Extra" && row.LineNumber == 3);
    }

    [Fact]
    public void Partial_duplicates_are_ambiguous_but_fields_in_other_owners_remain_available()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker {",
            "    int Change;",
            "    int Alone;",
            "}",
            "partial class Worker { int @Change; }",
            "struct Other { int Change; }"
        ])!;
        Assert.Equal(("field Other.Change", "field Other.Change", 6), Assert.Single(Qualified(rows)));
    }

    [Fact]
    public void New_aliases_append_after_existing_event_and_property_aliases()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class First { int Count; event System.Action Changed; int Rank { get; set; } }",
            "class Second { int Count; event System.Action Changed; int Rank { get; set; } }"
        ])!;
        Assert.Equal(new[]
        {
            "property First.Rank", "property Second.Rank", "event First.Changed", "event Second.Changed",
            "field First.Count", "field Second.Count"
        }, rows.TakeLast(6).Select(row => row.Name));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("field ", StringComparison.Ordinal));
}
