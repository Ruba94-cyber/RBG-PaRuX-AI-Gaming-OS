using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Workflow;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchLocalStageTests
{
    [Theory]
    [InlineData("extract", "standard")]
    [InlineData("synthesize", "reasoning")]
    [InlineData("design", "coding")]
    public void Each_stage_requests_its_own_text_role_even_when_the_goal_names_other_tools(string operation, string role)
    {
        const string goal = "Generate an image using a script, then compare the coverage.";
        GoalResearchStage stage = operation switch
        {
            "extract" => GoalResearchStage.ExtractEvidence,
            "synthesize" => GoalResearchStage.SynthesizeDraft,
            _ => GoalResearchStage.DesignObject
        };
        var route = GoalResearchLocalStage.BuildRoute(stage, goal);
        Assert.Equal(role, route.TaskType);
        Assert.Equal(role, SmartRouterService.MapTaskTypeToRole(route.TaskType));
        Assert.Equal(AutoIntelligenceProfile.MaxIntelligence, route.AutoProfile);
        Assert.Equal(RouteMode.Auto, route.Mode);
        Assert.Null(route.Role);
        Assert.Null(route.ExactManagedModelFileName);
        Assert.Equal(goal, route.PromptText);
    }

    [Theory]
    [InlineData(false, "integer", 256)]
    [InlineData(true, "uncertainty", 2560)]
    public void Each_stage_asks_for_its_own_JSON_shape_at_low_temperature(bool synthesis, string shape, int tokens)
    {
        var stage = synthesis ? GoalResearchStage.SynthesizeDraft : GoalResearchStage.ExtractEvidence;
        string body = JsonSerializer.Serialize(GoalResearchLocalStage.BuildBody(stage, "local-compare", "system", "user"));
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        Assert.InRange(root.GetProperty("temperature").GetDouble(), 0.0, 0.5);
        Assert.Equal(tokens, root.GetProperty("max_tokens").GetInt32());
        Assert.Contains(shape, root.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "same", "local-compare", true)]
    [InlineData(false, "same", "local-compare", false)]
    [InlineData(true, "different", "local-compare", false)]
    [InlineData(true, "relative", "local-compare", false)]
    [InlineData(true, "same", null, false)]
    [InlineData(true, "same", "foreign/model", false)]
    public void Admits_only_matching_routed_file_with_alias_from_launch(bool success, string pathKind, string? alias, bool expected)
    {
        string path = Path.GetFullPath("test/a.gguf");
        string routed = pathKind switch
        {
            "different" => Path.GetFullPath("different/a.gguf"),
            "relative" => "test/a.gguf",
            _ => path
        };
        var route = new RouteDecisionDto
        {
            Mode = RouteMode.Auto, TaskType = "standard", ResolvedRole = "fast", FellBackToStandard = false, Success = success,
            Swapped = false, ModelPath = routed, Message = "", DurationMs = 0, DecidedUtc = DateTime.UnixEpoch
        };
        string[] args = alias is null ? ["--model", path] : ["--model", path, "--alias", alias];
        TextLaunchDescriptor descriptor = TextLaunchDescriptor.Create("text-cuda", args, null).Descriptor!;
        var launch = new TextLaunchBinding(new(1234, 5678, Path.GetFullPath("llama-server.exe")), descriptor);
        Assert.Equal(expected, GoalResearchLocalStage.TryAdmit(GoalResearchStage.ExtractEvidence, route, launch, out var selectedAlias));
        Assert.Equal(expected ? "local-compare" : "", selectedAlias);
        Assert.False(GoalResearchLocalStage.TryAdmit(GoalResearchStage.ExtractEvidence, route, null, out _));
    }

    [Theory]
    [InlineData("reasoning", "reasoning", false, true)]
    [InlineData("reasoning", "standard", true, true)]
    [InlineData("reasoning", "fast", true, false)]
    [InlineData("reasoning", "vision", false, false)]
    [InlineData("reasoning", "uncensored", false, false)]
    [InlineData("coding", "reasoning", false, false)]
    [InlineData(null, "reasoning", false, false)]
    public void Matching_model_file_cannot_authorize_a_different_stage_or_inadmissible_fallback(
        string? task, string resolved, bool fallback, bool expected)
    {
        string path = Path.GetFullPath("test/a.gguf");
        var route = new RouteDecisionDto
        {
            Mode = RouteMode.Auto, TaskType = task, ResolvedRole = resolved, FellBackToStandard = fallback,
            Success = true, Swapped = false, ModelPath = path, Message = "", DurationMs = 0, DecidedUtc = DateTime.UnixEpoch
        };
        TextLaunchDescriptor descriptor = TextLaunchDescriptor.Create("text-vulkan",
            ["--model", path, "--alias", "example"], null).Descriptor!;
        var launch = new TextLaunchBinding(new(1234, 5678, Path.GetFullPath("llama-server.exe")), descriptor);

        Assert.Equal(expected, GoalResearchLocalStage.TryAdmit(GoalResearchStage.SynthesizeDraft, route, launch, out var alias));
        Assert.Equal(expected ? "example" : "", alias);
        route.RequestedRole = "reasoning";
        Assert.False(GoalResearchLocalStage.TryAdmit(GoalResearchStage.SynthesizeDraft, route, launch, out _));
        route.RequestedRole = null;
        route.Mode = RouteMode.Manual;
        Assert.False(GoalResearchLocalStage.TryAdmit(GoalResearchStage.SynthesizeDraft, route, launch, out _));
    }

    [Fact]
    public void Alias_changes_wire_identity_without_changing_configuration_fingerprint()
    {
        var a = TextLaunchDescriptor.Create("text-vulkan", ["--model", "a.gguf", "--alias", "local-compare"], null).Descriptor!;
        var b = TextLaunchDescriptor.Create("text-vulkan", ["--model", "b.gguf", "--alias", "local-default"], null).Descriptor!;
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.Equal("local-compare", a.ModelAlias);
        Assert.Equal("local-default", b.ModelAlias);
    }

    [Theory]
    [InlineData("local-compare", "stop", false, "Report text.")]
    [InlineData("different", "stop", false, null)]
    [InlineData("local-compare", "length", false, null)]
    [InlineData("local-compare", "stop", true, null)]
    public void Accepts_only_complete_plain_text_from_the_pinned_alias(string alias, string finish, bool hasTools, string? expected)
    {
        var message = new Dictionary<string, object> { ["content"] = "Report text." };
        if (hasTools) message["tool_calls"] = new[] { new { id = "untrusted" } };
        byte[] response = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = alias, choices = new[] { new { finish_reason = finish, message } }
        });
        Assert.Equal(expected, GoalResearchLocalStage.ParseResponse(response, "local-compare"));
    }

    [Theory]
    [InlineData("""{"model":"other","model":"local-compare","choices":[{"finish_reason":"stop","message":{"content":"result"}}]}""")]
    [InlineData("""{"model":"local-compare","error":{"message":"failed"},"choices":[{"finish_reason":"stop","message":{"content":"result"}}]}""")]
    [InlineData("""{"model":"local-compare","choices":[{"index":1,"finish_reason":"stop","message":{"content":"result"}}]}""")]
    [InlineData("""{"model":"local-compare","choices":[{"finish_reason":"stop","message":{"role":"user","content":"result"}}]}""")]
    [InlineData("""{"model":"local-compare","choices":[{"finish_reason":"stop","message":{"content":"\ud800"}}]}""")]
    public void Contradictory_or_malformed_runtime_responses_cannot_supply_a_research_stage(string wire)
    {
        Assert.Null(GoalResearchLocalStage.ParseResponse(Encoding.UTF8.GetBytes(wire), "local-compare"));
    }

    [Theory]
    [InlineData("unknown", "text-cuda")]
    [InlineData("standard", "external")]
    [InlineData("standard", null)]
    public void Unrecognized_local_route_metadata_is_not_projected(string role, string? backend)
    {
        Assert.Null(GoalResearchLocalStage.StageRoute(GoalResearchStage.SynthesizeDraft,
            new GoalResearchStageOutput("result", "fixture.gguf", role, false, backend)));
    }

    [Fact]
    public void Invalid_utf8_in_an_unused_field_cannot_supply_a_stage()
    {
        byte[] prefix = "{\"model\":\"local-compare\",\"unused\":\""u8.ToArray();
        byte[] suffix = "\",\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"result\"}}]}"u8.ToArray();
        byte[] bytes = [.. prefix, 0xC0, 0xAF, .. suffix];
        Assert.Null(GoalResearchLocalStage.ParseResponse(bytes, "local-compare"));
    }
}
