using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowTemplateExchangeTests
{
    private static WorkflowDto Source() => new()
    {
        Id = Guid.NewGuid().ToString("N"), PreviousVersionId = Guid.NewGuid().ToString("N"), VersionNumber = 3,
        Name = "Café fixture 🌿", Description = "A local fixture", Steps =
        [
            new() { Name = "Origin", Goal = "Treat {{input}} as reviewed text.\nSecond line.", Role = "planner" },
            new() { Name = "Second", Goal = "A benign placeholder." },
            new() { Name = "End", Goal = "Local output.", Role = "review", DependsOnStepIndexes = [1, 0] }
        ]
    };

    [Fact]
    public void Text_round_trips_only_template_fields_and_preserves_ordinals_literal_text_and_unicode()
    {
        var source = Source();
        string text = Assert.IsType<string>(WorkflowTemplateExchange.Format(source));
        Assert.DoesNotContain(source.Id, text);
        Assert.DoesNotContain(source.PreviousVersionId!, text);
        Assert.DoesNotContain("versionNumber", text);
        var draft = Assert.IsType<CreateWorkflowRequest>(WorkflowTemplateExchange.Parse(text));
        Assert.Null(draft.PreviousVersionId);
        Assert.Equal(source.Name, draft.Name);
        Assert.Equal(source.Steps[0].Goal, draft.Steps[0].Goal);
        Assert.Null(draft.Steps[1].Role);
        Assert.Equal(new[] { 1, 0 }, draft.Steps[2].DependsOnStepIndexes);
        draft.Steps[0].Goal = "An edited draft only";
        Assert.Contains("{{input}}", source.Steps[0].Goal);
    }

    [Fact]
    public void Unknown_duplicate_and_wrong_case_fields_do_not_bypass_the_whitelist()
    {
        string text = WorkflowTemplateExchange.Format(Source())!;
        foreach (string extra in new[] {
            "\"previousVersionId\":null", "\"id\":null", "\"schedule\":{}", "\"owner\":true",
            "\"publisher\":\"fixture\"", "\"run\":true", "\"format\":\"parux-workflow-template-v1\"" })
            Assert.Null(WorkflowTemplateExchange.Parse(text.Insert(1, extra + ",")));
        foreach (string extra in new[] { "\"role\":\"planner\"", "\"credentials\":null", "\"endpoint\":null" })
            Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("\"dependsOnStepIndexes\":", extra + ",\"dependsOnStepIndexes\":")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("\"name\"", "\"Name\"")));
    }

    [Fact]
    public void Broken_graph_wrong_version_and_unsupported_roles_are_not_silently_reinterpreted()
    {
        var source = Source();
        string text = WorkflowTemplateExchange.Format(source)!;
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("template-v1", "template-v2")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("\"planner\"", "\"computer-use\"")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("      1,", "      2,")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("      1,", "      0,")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("      1,", "      \"1\",")));
        source.Steps[0].Role = "computer-use";
        Assert.Null(WorkflowTemplateExchange.Format(source));
    }

    [Fact]
    public void Ill_formed_or_hidden_text_and_oversize_payload_are_refused()
    {
        string text = WorkflowTemplateExchange.Format(Source())!;
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("Local output.", "hidden\\u202eorder")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("Local output.", "invalid\\ud800")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("Local output.", "raw\ud800")));
        Assert.Null(WorkflowTemplateExchange.Parse(text.Replace("Local output.", new string('x', 16_001))));
        Assert.Null(WorkflowTemplateExchange.Parse(new string(' ', 2 * 1024 * 1024 + 1)));
    }
}
