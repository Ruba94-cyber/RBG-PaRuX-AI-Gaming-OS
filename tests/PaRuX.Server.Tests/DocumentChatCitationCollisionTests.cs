using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentChatCitationCollisionTests
{
    private static KnowledgeHit Hit(long chunk, long file, string text, bool previous = false) =>
        new(chunk, $"/synthetic/folder-{file}/Guide.pdf", "Guide.pdf", "P0420 " + text,
            new DocumentPosition(Page: 4), 1, "exact")
        { IndexedFileId = file, IndexedFileHash = $"fixture-hash-{file}", IsPreviousIndexedVersion = previous };

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Quoted_conflicts_and_wire_sources_keep_distinct_same_named_copy_labels(bool stream, bool previous)
    {
        KnowledgeHit first = Hit(1, 21, "blue", previous);
        KnowledgeHit second = Hit(2, 22, "green", previous);
        KnowledgeHit repeated = Hit(3, 21, "navy", previous);
        string common = (previous ? "Previous indexed version: " : "") + first.Citation;
        string firstLabel = common + " (indexed copy 1)";
        string secondLabel = common + " (indexed copy 2)";
        var plan = DocumentChatPlanner.Plan("P0420", [first, second, repeated]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Equal(new[] { firstLabel, secondLabel }, plan.Citations);
        Assert.Contains($"[{firstLabel}] {first.Text}", plan.Text);
        Assert.Contains($"[{secondLabel}] {second.Text}", plan.Text);
        Assert.Contains($"[{firstLabel}] {repeated.Text}", plan.Text);

        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;
        await DocumentChatResponder.WriteAsync(http.Response, stream, plan, default);
        string wire = Encoding.UTF8.GetString(body.ToArray());
        Assert.DoesNotContain("folder-", wire);
        Assert.DoesNotContain("fixture-hash-", wire);
        string jsonText = stream
            ? Assert.Single(wire.Split('\n'), line => line.Contains("\"parux_event\":\"rag_sources\"", StringComparison.Ordinal))[6..]
            : wire;
        using var json = JsonDocument.Parse(jsonText);
        var sources = stream ? json.RootElement.GetProperty("files")
            : json.RootElement.GetProperty("parux_document_answer").GetProperty("sources");
        Assert.Equal(plan.Citations, sources.EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public void Literal_heading_cannot_collide_with_a_generated_copy_label()
    {
        var first = Hit(1, 21, "blue") with { Position = new DocumentPosition(Heading: "Introduction") };
        var second = Hit(2, 22, "green") with { Position = first.Position };
        var literal = Hit(3, 23, "navy") with
        { Position = new DocumentPosition(Heading: "Introduction (indexed copy 1)") };
        var plan = DocumentChatPlanner.Plan("P0420", [first, second, literal]);
        Assert.Equal(new[]
        {
            first.Citation + " (indexed copy 2)", first.Citation + " (indexed copy 3)", literal.Citation
        }, plan.Citations);
        Assert.Contains($"[{literal.Citation}] {literal.Text}", plan.Text);
    }

    [Fact]
    public void Repeated_excerpts_of_the_same_copy_do_not_get_an_answer_local_number()
    {
        var first = Hit(1, 21, "blue");
        var repeated = Hit(2, 21, "navy");
        var plan = DocumentChatPlanner.Plan("P0420", [first, repeated]);
        Assert.Equal(new[] { first.Citation }, plan.Citations);
        Assert.Contains($"[{first.Citation}] {repeated.Text}", plan.Text);
    }

    [Fact]
    public void Retained_marker_already_distinguishes_a_retained_copy_from_other_indexed_evidence()
    {
        var first = Hit(1, 21, "blue");
        var retained = Hit(2, 22, "green", previous: true);
        var plan = DocumentChatPlanner.Plan("P0420", [first, retained]);
        Assert.Equal(new[] { first.Citation, "Previous indexed version: " + retained.Citation }, plan.Citations);
    }
}
