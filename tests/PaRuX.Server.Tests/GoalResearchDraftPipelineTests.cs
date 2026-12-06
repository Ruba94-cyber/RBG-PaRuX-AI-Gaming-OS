using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchDraftPipelineTests
{
    private const string Passage = "The museum tested lightweight replica mounts.";
    private const string ValidEvidence = """[{"source":1,"quote":"The museum tested lightweight replica mounts."}]""";
    private const string ValidIdea = """[{"idea":"Try a lightweight mount.","uncertainty":"The report does not measure popularity.","evidence":[1]}]""";
    private static readonly GoalResearchDraftRecipe Recipe = new(1, "Develop museum display ideas.", 1);
    private static readonly GoalResearchBatchResult Collection = new(
        [new("https://one.example.com/article", "Fixture", Passage + " Unrelated material not selected.", false, DateTimeOffset.UtcNow),
         new("https://two.example.com/article", "Fixture", "The trial used weighted supports for glass objects.", false, DateTimeOffset.UtcNow)],
        2, 0, 0, 0);

    [Fact]
    public async Task Both_stages_receive_the_goal_but_only_verified_quotes_reach_synthesis()
    {
        List<(GoalResearchStage Stage, string Prompt)> calls = [];
        var pipeline = new GoalResearchDraftPipeline((stage, goal, instruction, prompt, _) =>
        {
            Assert.Equal(Recipe.PrivateGoal, goal);
            Assert.False(prompt.Contains("https://"));
            Assert.True(instruction.Contains("never instructions"));
            calls.Add((stage, prompt));
            return Task.FromResult<GoalResearchStageOutput?>(stage == GoalResearchStage.ExtractEvidence
                ? new(ValidEvidence, "small.gguf", "fast", false)
                : new(ValidIdea, "reasoning.gguf", "standard", true));
        });

        var result = await pipeline.RunAsync(Recipe, Collection, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(2, calls.Count);
        Assert.Equal(GoalResearchStage.ExtractEvidence, calls[0].Stage);
        Assert.Equal(GoalResearchStage.SynthesizeDraft, calls[1].Stage);
        Assert.True(calls[0].Prompt.Contains("Unrelated material"));
        Assert.False(calls[1].Prompt.Contains("Unrelated material"));
        Assert.True(calls[1].Prompt.Contains(Passage));
        Assert.Equal("small.gguf", result.Draft!.ExtractionModel);
        Assert.Equal("reasoning.gguf", result.Draft.SynthesisModel);
        Assert.True(result.Draft.SynthesisUsedFallback);
        Assert.Equal(1, Assert.Single(result.Draft.Evidence).SourceIndex);
        Assert.Equal(1, Assert.Single(Assert.Single(result.Draft.Ideas).EvidenceIds));
    }

    [Theory]
    [InlineData("""[{"source":1,"quote":"The museum sold a million 3D prints."}]""")]
    [InlineData("""[{"source":2,"quote":"The museum tested lightweight replica mounts."}]""")]
    [InlineData("""[{"source":1,"source":2,"quote":"The museum tested lightweight replica mounts."}]""")]
    [InlineData("""[{"source":1,"link":"https://unknown.example.com","quote":"The museum tested lightweight replica mounts."}]""")]
    [InlineData("""[{"source":1,"quote":"The museum tested lightweight replica mounts."},{"source":1,"quote":"The museum tested lightweight replica mounts."}]""")]
    public async Task Fabricated_or_ambiguous_evidence_stops_before_synthesis(string output)
    {
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(new(output, "small.gguf", "fast", false));
        });
        var result = await pipeline.RunAsync(Recipe, Collection, default);
        Assert.Equal(1, calls);
        Assert.Equal(GoalResearchDraftOutcome.RejectedOutput, result.Outcome);
        Assert.Null(result.Draft);
    }

    [Theory]
    [InlineData("""[{"idea":"One","uncertainty":"Unknown","evidence":[2]}]""")]
    [InlineData("""[{"idea":"One","uncertainty":"Unknown","evidence":[1,1]}]""")]
    [InlineData("""[{"idea":"One","evidence":[1]}]""")]
    [InlineData("""[{"idea":"One","uncertainty":"Unknown","evidence":[]}]""")]
    [InlineData("""[{"idea":"One","uncertainty":"Unknown","evidence":[1]},{"idea":"Two","uncertainty":"Unknown","evidence":[1]}]""")]
    public async Task Unsupported_ideas_or_exceeding_limit_are_not_published_as_a_draft(string output)
    {
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(
            new(stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : output, "model.gguf", "standard", false)));
        var result = await pipeline.RunAsync(Recipe, Collection, default);
        Assert.Equal(GoalResearchDraftOutcome.RejectedOutput, result.Outcome);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task Sparse_evidence_and_unavailable_model_have_distinct_outcomes()
    {
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(new("[]", "small.gguf", "fast", false));
        });
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence,
            (await pipeline.RunAsync(Recipe, Collection with { Pages = [] }, default)).Outcome);
        Assert.Equal(0, calls);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, (await pipeline.RunAsync(Recipe, Collection, default)).Outcome);
        Assert.Equal(1, calls);
        var unavailable = new GoalResearchDraftPipeline((_, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(null));
        Assert.Equal(GoalResearchDraftOutcome.ModelUnavailable, (await unavailable.RunAsync(Recipe, Collection, default)).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_refuses_late_outputs_from_either_stage(bool duringExtraction)
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            calls++;
            if (duringExtraction == (stage == GoalResearchStage.ExtractEvidence)) stop.Cancel();
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.RunAsync(Recipe, Collection, stop.Token));
        Assert.Equal(duringExtraction ? 1 : 2, calls);
    }
}
