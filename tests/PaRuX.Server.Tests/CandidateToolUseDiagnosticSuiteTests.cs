using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateToolUseDiagnosticSuiteTests
{
    private const string Alias = "fixture-local";

    [Fact]
    public void The_complete_call_is_a_slot_observation_not_a_text_answer()
    {
        byte[] response = Response();
        var completion = CandidateToolUseDiagnosticSuite.ParseResponse(response, Alias);
        Assert.Equal(new TextQualityCompletion("A-012", "tool_calls"), completion);
        Assert.Throws<InvalidDataException>(() => LlamaTextQualitySession.ParseCompletion(response, Alias));
        Assert.Equal(new TextQualityCompletion("READY", "stop"),
            CandidateToolUseDiagnosticSuite.ParseResponse(Encoding.UTF8.GetBytes("""
                {"model":"fixture-local","choices":[{"index":0,"finish_reason":"stop",
                "message":{"role":"assistant","content":"READY"}}]}
                """), Alias));
    }

    [Theory]
    [InlineData("different", "tool_calls", "lookup_fixture", "{\"slot\":\"A-012\"}", 1)]
    [InlineData(Alias, "stop", "lookup_fixture", "{\"slot\":\"A-012\"}", 1)]
    [InlineData(Alias, "tool_calls", "unexpected", "{\"slot\":\"A-012\"}", 1)]
    [InlineData(Alias, "tool_calls", "lookup_fixture", "{\"slot\":\"A-012\",\"slot\":\"C-031\"}", 1)]
    [InlineData(Alias, "tool_calls", "lookup_fixture", "{\"slot\":\"A-012\",\"extra\":1}", 1)]
    [InlineData(Alias, "tool_calls", "lookup_fixture", "{\"slot\":12}", 1)]
    [InlineData(Alias, "tool_calls", "lookup_fixture", "{\"slot\":\"other\"}", 1)]
    [InlineData(Alias, "tool_calls", "lookup_fixture", "{\"slot\":\"A-012\"}", 2)]
    public void Invalid_or_multiple_calls_do_not_become_evidence(string alias, string reason, string tool, string args, int count) =>
        Assert.Throws<InvalidDataException>(() => CandidateToolUseDiagnosticSuite.ParseResponse(
            Response(alias, reason, tool, args, count), Alias));

    [Fact]
    public void Fixture_is_fixed_and_not_a_utility_scope()
    {
        var payload = new JsonObject();
        CandidateToolUseDiagnosticSuite.AddInertTool(payload);
        Assert.Equal("auto", payload["tool_choice"]?.GetValue<string>());
        var tool = Assert.Single(payload["tools"]!.AsArray());
        Assert.Equal("lookup_fixture", tool!["function"]!["name"]?.GetValue<string>());
        var profile = CandidateEvaluationProfileCatalog.ToolUseDiagnostic;
        Assert.True(profile.QualityOnly);
        Assert.Equal(4, profile.QualityCases.Count);
        Assert.All(profile.QualityCases, item => Assert.True(item.OfferFixtureTool));
        Assert.Equal(2, profile.QualityCases.Count(item => item.ExpectedFinishReason == "tool_calls"));
        Assert.Null(profile.AutoProfile);
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveCapability(profile.Capability, out _));
    }

    private static byte[] Response(string alias = Alias, string reason = "tool_calls", string tool = "lookup_fixture",
        string args = "{\"slot\":\"A-012\"}", int count = 1) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = alias,
            choices = new[]
            {
                new
                {
                    index = 0, finish_reason = reason,
                    message = new
                    {
                        role = "assistant", content = (string?)null,
                        tool_calls = Enumerable.Range(1, count).Select(i =>
                            new { id = "call_" + i, type = "function", function = new { name = tool, arguments = args } })
                    }
                }
            }
        });
}
