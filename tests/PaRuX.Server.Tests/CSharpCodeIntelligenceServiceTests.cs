using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpCodeIntelligenceServiceTests
{
    [Fact]
    public void Semantic_graph_resolves_real_method_call_instead_of_text_match()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources(new[]
        {
            ("Service.cs", "namespace Demo; public class Service { public int Add(int a,int b)=>a+b; }") ,
            ("Caller.cs", "namespace Demo; public class Caller { public int Run(){ var s=new Service(); return s.Add(1,2); } }")
        });

        CodeIntelligenceNode run = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Method && node.Name == "Run");
        CodeIntelligenceNode add = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Method && node.Name == "Add");

        Assert.Contains(graph.Edges, edge => edge.Kind == CodeIntelligenceEdgeKind.Calls
            && edge.FromId == run.Id && edge.ToId == add.Id);
    }

    [Fact]
    public void Unknown_external_call_does_not_create_fabricated_internal_edge()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources(new[]
        {
            ("Only.cs", "namespace Demo; public class Only { public void Run(){ System.Console.WriteLine(\"x\"); } public void WriteLine(){} }")
        });
        CodeIntelligenceNode run = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Method && node.Name == "Run");
        CodeIntelligenceNode localWriteLine = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Method && node.Name == "WriteLine");

        Assert.DoesNotContain(graph.Edges, edge => edge.Kind == CodeIntelligenceEdgeKind.Calls
            && edge.FromId == run.Id && edge.ToId == localWriteLine.Id);
    }

    [Fact]
    public void Use_locations_separate_overload_calls_from_property_references_and_ignore_mapped_lines()
    {
        const string firstCall = "        var value = service.Resolve(42);";
        const string secondCall = "        value += service.Resolve<string>(nameof(Caller));";
        const string property = "        return value + service.Count;";
        var graph = CSharpCodeIntelligenceService.AnalyzeSources([
            ("Service.cs", "class Service { public int Resolve(int n) => n; public int Resolve<T>(T value) => 0; public int Count => 1; }"),
            ("Caller.cs", "class Caller\n{\n    int Run(Service service)\n    {\n#line 700 \"not-the-source.cs\"\n"
                + firstCall + "\n" + secondCall + "\n" + property + "\n    }\n}")
        ]);
        CodeIntelligenceNode caller = Assert.Single(graph.Nodes, node => node.Name == "Run");
        CodeIntelligenceNode integer = Assert.Single(graph.Nodes,
            node => node.Name == "Resolve" && node.FullyQualifiedName.EndsWith("(int)", StringComparison.Ordinal));
        CodeIntelligenceNode generic = Assert.Single(graph.Nodes,
            node => node.Name == "Resolve" && node.Id != integer.Id);
        CodeIntelligenceNode count = Assert.Single(graph.Nodes, node => node.Name == "Count");

        Assert.Equal(new[]
        {
            new CodeIntelligenceUseSite(caller.Id, integer.Id, CodeIntelligenceEdgeKind.Calls, "Caller.cs", 6,
                firstCall.IndexOf("Resolve", StringComparison.Ordinal) + 1),
            new CodeIntelligenceUseSite(caller.Id, generic.Id, CodeIntelligenceEdgeKind.Calls, "Caller.cs", 7,
                secondCall.IndexOf("Resolve", StringComparison.Ordinal) + 1),
            new CodeIntelligenceUseSite(caller.Id, count.Id, CodeIntelligenceEdgeKind.References, "Caller.cs", 8,
                property.IndexOf("Count", StringComparison.Ordinal) + 1)
        }, graph.UseSites.Where(site => site.ToId == integer.Id || site.ToId == generic.Id || site.ToId == count.Id));
    }

    [Fact]
    public void Unresolved_dynamic_and_external_lookalikes_are_not_internal_use_locations()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources([
            ("Fixture.cs", """
            class Fixture
            {
                public void Resolve(int n) { }
                public void WriteLine() { }
                public void Use(dynamic value)
                {
                    value.Resolve(1);
                    Resolve("not bound");
                    System.Console.WriteLine("external");
                    // Resolve(42);
                    string text = "Resolve(42)";
                }
            }
            """)
        ]);

        Assert.DoesNotContain(graph.UseSites, site =>
            graph.Nodes.Any(node => node.Id == site.ToId && node.Name is "Resolve" or "WriteLine"));
    }

    [Fact]
    public void Repeated_bound_occurrences_are_bounded_without_removing_call_edges()
    {
        const int admitted = 4096; // Observable per-analysis bound; do not copy it from the implementation.
        string body = string.Concat(Enumerable.Repeat("Read();\n", admitted + 1));
        var graph = CSharpCodeIntelligenceService.AnalyzeSources([
            ("Fixture.cs", "class Fixture { void Read() {} void Use() {\n" + body + "}}")
        ]);

        Assert.True(graph.UseSitesTruncated);
        Assert.Equal(admitted, graph.UseSites.Count);
        Assert.All(graph.UseSites, site => Assert.Equal(CodeIntelligenceEdgeKind.Calls, site.Kind));
        Assert.Single(graph.Edges, edge => edge.Kind == CodeIntelligenceEdgeKind.Calls);
    }

    [Fact]
    public void Context_renders_only_selected_use_sites_and_marks_bounded_inventory_incomplete()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources([
            ("Target.cs", "class Target { public int Read() => 3; }"),
            ("Caller.cs", "class Caller { int Use(Target arg) => arg.Read(); }")
        ]);
        graph.UseSitesTruncated = true;
        CodeIntelligenceNode from = Assert.Single(graph.Nodes, node => node.Name == "Use");
        CodeIntelligenceNode to = Assert.Single(graph.Nodes, node => node.Name == "Read");
        var selected = new Dictionary<string, CodeIntelligenceNode> { [from.Id] = from };
        var result = new System.Text.StringBuilder();
        PaRuX.Services.CodingContextCompiler.AppendRoslynUseSites(result, graph, selected, default);
        Assert.Empty(result.ToString());
        selected[to.Id] = to;
        PaRuX.Services.CodingContextCompiler.AppendRoslynUseSites(result, graph, selected, default);
        Assert.Contains("Caller.cs:1:", result.ToString());
        Assert.Contains("[call] Target.Read()", result.ToString());
        Assert.Contains("inventory is incomplete", result.ToString());
        Assert.DoesNotContain("Target.cs:1:", result.ToString());
    }

    [Fact]
    public void Conventional_test_type_links_to_production_type()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources(new[]
        {
            ("RuntimeManager.cs", "public class RuntimeManager { public void Start(){} }"),
            ("RuntimeManagerTests.cs", "public class RuntimeManagerTests { public void Works(){} }")
        });
        CodeIntelligenceNode test = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Type && node.Name == "RuntimeManagerTests");
        CodeIntelligenceNode product = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Type && node.Name == "RuntimeManager");

        Assert.Contains(graph.Edges, edge => edge.Kind == CodeIntelligenceEdgeKind.Tests
            && edge.FromId == test.Id && edge.ToId == product.Id);
    }

    [Fact]
    public void Cancelled_semantic_request_does_not_return_an_empty_graph()
    {
        var token = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() =>
            CSharpCodeIntelligenceService.AnalyzeSources([], token));
        Assert.Throws<OperationCanceledException>(() =>
            CSharpCodeIntelligenceService.AnalyzeSources([("Demo.cs", "public class Demo {}")], token));
    }

    [Fact]
    public void An_incomplete_using_keeps_the_available_symbols_and_diagnostics()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources(
            [("OpenEditor.cs", "using ;\npublic class Draft { public void Record() { } }")]);
        Assert.Contains(graph.Nodes, node => node.Name == "Record");
        Assert.True(graph.ErrorDiagnosticCount > 0);
        Assert.DoesNotContain(graph.Edges, edge => edge.Kind == CodeIntelligenceEdgeKind.Imports);
    }

    [Fact]
    public void Node_locations_are_grounded_in_source_lines()
    {
        var graph = CSharpCodeIntelligenceService.AnalyzeSources(new[]
        {
            ("Foo.cs", "public class Foo\n{\n    public void Bar()\n    {\n    }\n}")
        });
        CodeIntelligenceNode method = graph.Nodes.Single(node => node.Kind == CodeIntelligenceNodeKind.Method && node.Name == "Bar");

        Assert.Equal("Foo.cs", method.RelativePath);
        Assert.Equal(3, method.StartLine);
        Assert.True(method.EndLine >= method.StartLine);
    }
}
