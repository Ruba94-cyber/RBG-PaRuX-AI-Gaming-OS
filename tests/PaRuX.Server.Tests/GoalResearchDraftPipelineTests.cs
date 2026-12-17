using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchDraftPipelineTests
{
    private const string Passage = "The museum tested lightweight replica mounts.";
    private const string ValidEvidence = "[1]";
    private const string ValidIdea = """[{"idea":"Try a lightweight mount.","uncertainty":"The report does not measure popularity.","evidence":[1]}]""";
    [Fact]
    public void Printable_design_automatic_pool_excludes_unknown_and_undersized_files_before_ranking()
    {
        long floor = GoalResearchLocalStage.MinimumDesignModelBytes;
        static CandidateEvidenceDto Item(string file, long size, double? score = null) => new()
        {
            FilePath = Path.Combine("fixtures", file), FileName = file, IsCurrentAssignment = false,
            SizeBytes = size, IntelligenceScore = score
        };
        CandidateEvidenceDto[] pool =
        [
            Item("unknown.gguf", 0),
            Item("preferred-by-ranker.gguf", floor - 1, 100),
            Item("at-floor.gguf", floor, 2),
            Item("larger.gguf", floor + 1, 10),
        ];
        Assert.Equal(new[] { "at-floor.gguf", "larger.gguf" },
            SmartRouterService.FilterAutomaticStageCandidates(pool, floor).Select(c => c.FileName));
        Assert.Same(pool, SmartRouterService.FilterAutomaticStageCandidates(pool, 0));
        Assert.Empty(SmartRouterService.FilterAutomaticStageCandidates(pool, floor + 2));
    }

    private static readonly GoalResearchDraftRecipe Recipe = new(1, "Develop museum display ideas.", 1);
    private static readonly DateTimeOffset Retrieval = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly GoalResearchDeclaredPublication Recent = new("2026-12-01", "date");
    private static readonly GoalResearchBatchResult Collection = new(
        [new("https://one.example.com/article", "Fixture", Passage + " Unrelated material not selected.", false, Retrieval, Recent),
         new("https://two.example.com/article", "Fixture", "The trial used weighted supports for glass objects.", false, Retrieval, Recent)],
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
                ? new(ValidEvidence, "small.gguf", "fast", false, "text-vulkan")
                : new(ValidIdea, "reasoning.gguf", "standard", true, "text-cuda"));
        });

        var result = await pipeline.RunAsync(Recipe, Collection, Retrieval, default);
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
        Assert.Equal(new GoalResearchStageRouteView("standard", "fast", "text-vulkan"), result.Draft.ExtractionRoute);
        Assert.Equal(new GoalResearchStageRouteView("reasoning", "standard", "text-cuda"), result.Draft.SynthesisRoute);
        Assert.True(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft, Recipe, Collection));
        Assert.True(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with { ExtractionRoute = null, SynthesisRoute = null }, Recipe, Collection));
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with
        {
            SynthesisRoute = new GoalResearchStageRouteView("coding", "standard", "text-cuda")
        }, Recipe, Collection));
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with { ExtractionUsedFallback = true }, Recipe, Collection));
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with
        {
            SynthesisRoute = result.Draft.SynthesisRoute! with { ResolvedRole = "reasoning" }
        }, Recipe, Collection));
        string verified = new('a', 64);
        string fingerprint = "ld1-sha256:" + new string('b', 64);
        GoalResearchStageRouteView routed = result.Draft.ExtractionRoute!;
        Assert.True(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with
        {
            ExtractionRoute = routed with { LaunchConfigurationFingerprint = fingerprint, VerifiedAtLaunchModelSha256 = verified }
        }, Recipe, Collection));
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with
        {
            ExtractionRoute = routed with { VerifiedAtLaunchModelSha256 = verified }
        }, Recipe, Collection));
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(result.Draft with
        {
            ExtractionRoute = routed with { LaunchConfigurationFingerprint = "not-a-launch", VerifiedAtLaunchModelSha256 = verified }
        }, Recipe, Collection));
        Assert.Equal(1, Assert.Single(result.Draft.Evidence).SourceIndex);
        Assert.Equal(1, Assert.Single(Assert.Single(result.Draft.Ideas).EvidenceIds));
    }

    [Theory]
    [InlineData("standard", true)]
    [InlineData("reasoning", false)]
    [InlineData("fast", false)]
    [InlineData("coding", false)]
    public void A_reported_standard_fallback_only_projects_a_standard_route(string role, bool projects)
    {
        Assert.Equal(projects, GoalResearchLocalStage.StageRoute(GoalResearchStage.SynthesizeDraft,
            new GoalResearchStageOutput("result", "fixture.gguf", role, true, "text-cuda")) is not null);
    }

    [Fact]
    public void Recovered_extraction_refuses_a_route_contradicting_its_standard_fallback()
    {
        var checkpoint = new GoalResearchDraftExtraction(Retrieval, [new(1, Passage)], "model.gguf", true,
            new GoalResearchStageRouteView("standard", "fast", "text-vulkan"));
        Assert.False(GoalResearchDraftPipeline.IsValidExtraction(checkpoint, Collection, exact: true));
        Assert.True(GoalResearchDraftPipeline.IsValidExtraction(checkpoint with { Route = null }, Collection, exact: true));
        Assert.True(GoalResearchDraftPipeline.IsValidExtraction(checkpoint with
        {
            Route = checkpoint.Route! with { ResolvedRole = "standard" }
        }, Collection, exact: true));
    }

    [Fact]
    public async Task Old_undated_ambiguous_and_future_pages_are_not_evidence_for_new_drafts()
    {
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, prompt, _) =>
        {
            calls++;
            Assert.Contains(Passage, prompt);
            Assert.DoesNotContain("excluded", prompt);
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });
        var original = Collection.Pages[0];
        var withoutRecent = Collection with
        {
            Pages =
            [
                original with { DeclaredPublication = null, Excerpt = "excluded: a fresh fetch of an undated page." },
                original with { DeclaredPublication = new("2026-11-07", "date"), Excerpt = "excluded: an old publication." },
                original with { DeclaredPublication = new("2026-12-09", "date"), Excerpt = "excluded: a future date." },
                original with { DeclaredPublication = new("2026-12-01", "modified"), Excerpt = "excluded: a modification date." },
                original with { DeclaredPublication = new("2026-11-08", "date"), Excerpt = "excluded: cutoff day without a time." }
            ]
        };
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence,
            (await pipeline.RunAsync(Recipe, withoutRecent, Retrieval, default)).Outcome);
        Assert.Equal(0, calls);

        var atCutoff = original with { DeclaredPublication = new("2026-11-08T12:00:00.0000000Z", "instant") };
        var withRecent = Collection with { Pages = [..withoutRecent.Pages, atCutoff] };
        var result = await pipeline.RunAsync(Recipe, withRecent, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(6, Assert.Single(result.Draft!.Evidence).SourceIndex);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("2026-11-09", "date", false)] // Earliest possible UTC time: Nov 8 at 10:00.
    [InlineData("2026-11-10", "date", true)]
    [InlineData("2026-11-08T12:00:00.0000000Z", "instant", true)]
    public async Task Draft_and_resume_use_the_same_30_day_time_zone_safe_cutoff(
        string publication, string precision, bool recent)
    {
        var sources = Collection with
        {
            Pages = [Collection.Pages[0] with { DeclaredPublication = new(publication, precision) }]
        };
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });
        var extraction = new GoalResearchDraftExtraction(Retrieval, [new(1, Passage)], "model.gguf", false, null);
        Assert.Equal(recent, GoalResearchDraftPipeline.IsValidExtraction(extraction, sources, exact: true));
        Assert.Equal(recent, GoalResearchDraftPipeline.IsValidExtraction(extraction, sources, exact: false));
        Assert.Equal(recent, GoalResearchDraftPipeline.RecoveredExtractionIsCurrent(extraction, sources, Retrieval));
        var fresh = await pipeline.RunAsync(Recipe, sources, Retrieval, default);
        Assert.Equal(recent ? GoalResearchDraftOutcome.Ready : GoalResearchDraftOutcome.NoEvidence, fresh.Outcome);
        Assert.Equal(recent ? 2 : 0, calls);
    }

    [Fact]
    public async Task Draft_cutoff_uses_draft_start_and_does_not_accept_future_retrieval()
    {
        var original = Collection.Pages[0];
        var atDraftStart = Retrieval.AddDays(1);
        var expired = original with { DeclaredPublication = new("2026-11-08T12:00:00.0000000Z", "instant") };
        var futureReceipt = original with { RetrievedUtc = atDraftStart.AddTicks(1) };
        var collection = Collection with { Pages = [expired, futureReceipt] };
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });

        Assert.Equal(GoalResearchDraftOutcome.NoEvidence,
            (await pipeline.RunAsync(Recipe, collection, atDraftStart, default)).Outcome);
        Assert.Equal(0, calls);

        // An independent sentence isolates the date boundary: an exact copy of
        // the expired excerpt is rejected by the separate older-copy policy.
        var atNewCutoff = original with
        {
            DeclaredPublication = new("2026-11-09T12:00:00.0000000Z", "instant"),
            Excerpt = "A later workshop tested removable brackets."
        };
        var result = await pipeline.RunAsync(Recipe, collection with { Pages = [expired, futureReceipt, atNewCutoff] },
            atDraftStart, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new GoalResearchDraftQuote(3, atNewCutoff.Excerpt), Assert.Single(result.Draft!.Evidence));
        Assert.Equal(2, calls);
    }

    private const string OlderSentence = "The café’s “stable growth” claim was measured at −3%.";
    private const string RepostSentence = "The cafe\u0301's \"stable growth\" claim was measured at −3%.";
    private const string NovelSentence = "The recent workshop recorded a new coating trial.";

    [Fact]
    public async Task An_old_quoted_observation_does_not_make_a_later_repost_fresh_but_novel_text_survives()
    {
        var collection = WithPriorCopy(new("2026-10-01", "date"), Retrieval, RepostSentence + " " + NovelSentence);
        string? extractionPrompt = null;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, prompt, _) =>
        {
            if (stage == GoalResearchStage.ExtractEvidence) extractionPrompt = prompt;
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.DoesNotContain("stable growth", extractionPrompt);
        Assert.Equal(new GoalResearchDraftQuote(2, NovelSentence), Assert.Single(result.Draft!.Evidence));
        Assert.Contains(RepostSentence, collection.Pages[1].Excerpt);
    }

    [Fact]
    public async Task Recovered_extraction_must_not_replay_or_substitute_for_an_older_copy()
    {
        var collection = WithPriorCopy(new("2026-10-01", "date"), Retrieval, RepostSentence + " " + NovelSentence);
        var recovered = new GoalResearchDraftExtraction(Retrieval, [new(2, RepostSentence)], "model.gguf", false, null);
        Assert.True(GoalResearchDraftPipeline.IsValidExtraction(recovered, collection, exact: true)); // Legacy structure stays readable.
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception("No model or substitution."));
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default, recoveredExtraction: recovered);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, result.Outcome);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task Reposts_cannot_spend_the_passage_quota_before_the_real_update()
    {
        GoalResearchBatchResult collection = QuotaOfCopies();
        GoalResearchDraftExtraction? saved = null;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, prompt, _) =>
        {
            if (stage == GoalResearchStage.ExtractEvidence)
            {
                using var contents = System.Text.Json.JsonDocument.Parse(prompt);
                Assert.Equal(NovelSentence, contents.RootElement.GetProperty("passages")[0]
                    .GetProperty("text").GetString());
                Assert.DoesNotContain("Historic", prompt);
            }
            return Task.FromResult<GoalResearchStageOutput?>(new(
                stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false));
        });

        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default, stageExtraction: receipt =>
        {
            saved = receipt;
            return GoalResearchDraftPipeline.IsValidExtraction(receipt, collection, exact: true);
        });
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new GoalResearchDraftQuote(2, NovelSentence), Assert.Single(result.Draft!.Evidence));
        Assert.NotNull(saved);
        var resumed = await pipeline.RunAsync(Recipe, collection, Retrieval, default, recoveredExtraction: saved);
        Assert.Equal(result.Draft.Evidence, resumed.Draft!.Evidence);
    }

    [Fact]
    public async Task Still_fresh_legacy_citation_keeps_its_original_source_after_resampling()
    {
        GoalResearchBatchResult collection = QuotaOfCopies();
        var legacy = new GoalResearchDraftExtraction(Retrieval, [new(3, NovelSentence)], "model.gguf", false, null);
        Assert.True(GoalResearchDraftPipeline.IsValidExtraction(legacy, collection, exact: true));
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            Assert.Equal(GoalResearchStage.SynthesizeDraft, stage);
            return Task.FromResult<GoalResearchStageOutput?>(new(ValidIdea, "model.gguf", "standard", false));
        });

        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default, recoveredExtraction: legacy);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new GoalResearchDraftQuote(3, NovelSentence), Assert.Single(result.Draft!.Evidence));
    }

    private static GoalResearchBatchResult QuotaOfCopies()
    {
        string copies = string.Join(" ", Enumerable.Range(1, 24)
            .Select(number => $"Historic sample number {number} supports the early trial."));
        return new([
            new("https://one.example.com/article", "Archive fixture", copies, false, Retrieval, new("2026-10-01", "date")),
            new("https://two.example.com/update", "Later fixture", copies + " " + NovelSentence, false, Retrieval, Recent),
            new("https://three.example.com/update", "Independent fixture", NovelSentence, false, Retrieval, Recent),
            new("https://four.example.com/update", "Fourth fixture", "A different workshop used paper mounts.", false, Retrieval, Recent),
            new("https://five.example.com/update", "Fifth fixture", "A new lab used printed matte bases.", false, Retrieval, Recent),
            new("https://six.example.com/update", "Sixth fixture", "Trial users also compared wall fixtures.", false, Retrieval, Recent)
        ], 6, 0, 0, 0);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("2026-12-01", false)]
    [InlineData("2026-11-08", false)] // The cutoff crosses this imprecise day.
    [InlineData("2026-11-07", false)] // A western local day can still include the cutoff at noon UTC.
    [InlineData("2026-10-01", true)]  // A timestamp not observed by draft start cannot demote existing evidence.
    public async Task Unknown_same_date_cutoff_crossing_and_later_observations_do_not_demote_a_passage(string? priorDate, bool futureReceipt)
    {
        var publication = priorDate is null ? null : new GoalResearchDeclaredPublication(priorDate, "date");
        var collection = WithPriorCopy(publication, futureReceipt ? Retrieval.AddMinutes(1) : Retrieval, RepostSentence);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(new(
            stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false)));
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        var quote = Assert.Single(result.Draft!.Evidence);
        Assert.Contains("stable growth", quote.Quote);
        Assert.Contains(quote.Quote, collection.Pages[quote.SourceIndex - 1].Excerpt);
    }

    [Fact]
    public async Task Opposite_signed_observation_is_not_the_same_sentence()
    {
        string different = RepostSentence.Replace("−3%", "+3%", StringComparison.Ordinal);
        var collection = WithPriorCopy(new("2026-10-01", "date"), Retrieval, different);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(new(
            stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false)));
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new GoalResearchDraftQuote(2, different), Assert.Single(result.Draft!.Evidence));
    }

    [Fact]
    public async Task An_identical_partial_comma_chunk_is_not_a_whole_sentence_comparison()
    {
        const string prefix = "A repeated bounded heading introduces notes";
        var fixture = WithPriorCopy(new("2026-10-01", "date"), Retrieval, prefix + ", " + new string('x', 240) + ".");
        var collection = fixture with { Pages = [
            fixture.Pages[0] with { Excerpt = prefix + ", " + new string('y', 240) + "." },
            fixture.Pages[1]
        ] };
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(new(
            stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : ValidIdea, "model.gguf", "standard", false)));
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new GoalResearchDraftQuote(2, prefix + ","), Assert.Single(result.Draft!.Evidence));
    }

    private const string OlderLongStart = "Historic exhibit inventory recorded the first aluminum mounting tests";
    private static readonly string OlderLong =
        OlderLongStart + ", " + string.Join(" ", Enumerable.Repeat(
            "museum staff documented supports for the unchanged replica mounts", 5)) + ".";
    private const string NewLong = "A new museum trial found the removable bracket reduced setup time.";
    private const string IrrelevantLong = "The same publisher lists its annual governance meeting schedule.";
    private const string ConflictLong = "A conflicting workshop trial found the bracket did not save time.";

    private static GoalResearchBatchResult LongRepostCollection() => new([
        new("https://archive.example.com/original", "Archived", OlderLong, false, Retrieval, new("2026-10-01", "date")),
        new("https://report.example.com/repost", "Recent repost", OlderLong, false, Retrieval, Recent),
        new("https://brief.example.com/update", "Recent repost with more notice", OlderLong + " " + IrrelevantLong, false, Retrieval, Recent),
        new("https://report.example.com/trial", "Recent trial", NewLong, false, Retrieval, Recent),
        new("https://brief.example.com/trial", "Different trial", ConflictLong, false, Retrieval, Recent)
    ], 5, 0, 0, 0);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Quote_ids_preserve_exact_page_groups_for_new_and_restored_drafts(bool social, bool restore)
    {
        const string first = "The museum tested removable brackets in its first workshop.";
        const string second = "The museum noted fewer fasteners in the same trial.";
        const string third = "The later workshop observed no time savings for removable brackets.";
        var recipe = new GoalResearchDraftRecipe(1, "Compare museum bracket trials.", 2,
            social ? ApproveGoalResearchDraftRequest.SocialPostFormat : null);
        var collection = new GoalResearchBatchResult([
            new("https://archive.example.com/old", "Archive",
                "The old report predated the recent bracket trials.", false, Retrieval, new("2026-10-01", "date")),
            new("https://one.example.com/report", "Report", first + " " + second, false, Retrieval, Recent),
            new("https://two.example.com/report", "Other report", third, false, Retrieval, Recent)
        ], 3, 0, 0, 0);
        const string idea = """[{"idea":"Compare brackets.","uncertainty":"The trials do not establish demand.","evidence":[1,2,3]}]""";
        const string post = """[{"hook":"Compare brackets?","body":"Workshop results differed.","callToAction":"What would you test?","uncertainty":"The trials do not establish demand.","evidence":[1,2,3]}]""";
        var stages = new List<GoalResearchStage>();
        var pipeline = new GoalResearchDraftPipeline((stage, _, instruction, prompt, _) =>
        {
            stages.Add(stage);
            bool extracting = stage == GoalResearchStage.ExtractEvidence;
            using var json = System.Text.Json.JsonDocument.Parse(prompt);
            var rows = json.RootElement.GetProperty(extracting ? "passages" : "evidence").EnumerateArray().ToArray();
            Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => row.GetProperty("id").GetInt32()));
            Assert.Equal(extracting ? new[] { 2, 3, 2 } : new[] { 3, 2, 2 },
                rows.Select(row => row.GetProperty("page").GetInt32()));
            Assert.Equal(extracting ? new[] { first, third, second } : new[] { third, first, second },
                rows.Select(row => row.GetProperty(extracting ? "text" : "quote").GetString()));
            Assert.DoesNotContain("example.com", prompt);
            if (!extracting)
            {
                Assert.Contains("not independent corroboration", instruction);
                Assert.Contains("Different pages can share a publisher", instruction);
            }
            return Task.FromResult<GoalResearchStageOutput?>(new(extracting ? "[2,1,3]" : social ? post : idea,
                "model.gguf", extracting ? "fast" : "reasoning", false, "text-cuda"));
        });

        var recovered = restore ? new GoalResearchDraftExtraction(Retrieval,
            [new(3, third), new(2, first), new(2, second)], "model.gguf", false,
            GoalResearchLocalStage.StageRoute(GoalResearchStage.ExtractEvidence,
                new("[]", "model.gguf", "fast", false, "text-cuda"))) : null;
        var result = await pipeline.RunAsync(recipe, collection, Retrieval, default, recoveredExtraction: recovered);
        Assert.Equal(restore ? 1 : 2, stages.Count);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new[] { 3, 2, 2 }, result.Draft!.Evidence.Select(row => row.SourceIndex));
        Assert.Equal(new[] { 1, 2, 3 }, Assert.Single(result.Draft.Ideas).EvidenceIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reissued_chunks_do_not_feed_printable_ideas_or_private_social_drafts(bool social)
    {
        var recipe = new GoalResearchDraftRecipe(1, social
            ? "Draft social posts about recent museum mount trials."
            : "Develop ten 3D printable museum mount ideas.", 10, social ? ApproveGoalResearchDraftRequest.SocialPostFormat : null);
        var collection = LongRepostCollection();
        var stages = new List<GoalResearchStage>();
        var pipeline = new GoalResearchDraftPipeline((stage, goal, instruction, prompt, _) =>
        {
            stages.Add(stage);
            Assert.Equal(recipe.PrivateGoal, goal);
            Assert.DoesNotContain(OlderLongStart, prompt);
            using var json = System.Text.Json.JsonDocument.Parse(prompt);
            if (stage == GoalResearchStage.ExtractEvidence)
            {
                var ids = json.RootElement.GetProperty("passages").EnumerateArray()
                    .Where(x => x.GetProperty("text").GetString() is NewLong or ConflictLong)
                    .Select(x => x.GetProperty("id").GetInt32()).ToArray();
                Assert.Equal(2, ids.Length);
                return Task.FromResult<GoalResearchStageOutput?>(new(System.Text.Json.JsonSerializer.Serialize(ids),
                    "reader.gguf", "fast", false, "text-vulkan"));
            }

            Assert.DoesNotContain(IrrelevantLong, prompt);
            Assert.Contains(NewLong, prompt);
            Assert.Contains(ConflictLong, prompt);
            if (social) Assert.Contains("Do not publish", instruction);
            string output = social
                ? """[{"hook":"Compare a removable bracket?","body":"Two trial results differ.","callToAction":"What would you test?","uncertainty":"The measured time savings conflict.","evidence":[1,2]}]"""
                : """[{"idea":"Prototype one removable bracket.","uncertainty":"The measured time savings conflict.","evidence":[1,2]}]""";
            return Task.FromResult<GoalResearchStageOutput?>(new(output, "analyst.gguf", "reasoning", false, "text-cuda"));
        });

        var result = await pipeline.RunAsync(recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(new[] { GoalResearchStage.ExtractEvidence,
            social ? GoalResearchStage.SynthesizeSocialDraft : GoalResearchStage.SynthesizeDraft }, stages);
        var draft = Assert.IsType<GoalResearchDraft>(result.Draft);
        Assert.Equal(new[] { new GoalResearchDraftQuote(4, NewLong), new GoalResearchDraftQuote(5, ConflictLong) }, draft.Evidence);
        var idea = Assert.Single(draft.Ideas);
        Assert.Equal(new[] { 1, 2 }, idea.EvidenceIds);
        Assert.Equal("The measured time savings conflict.", idea.Uncertainty);
        Assert.Equal(social, idea.SocialPost is not null);
        Assert.Null(idea.StlFile);
        Assert.True(GoalResearchDraftPipeline.IsValidDraftReceipt(draft, recipe, collection));
    }

    [Fact]
    public async Task Collection_with_only_verbatim_long_reposts_does_not_invoke_a_model()
    {
        var collection = LongRepostCollection();
        collection = collection with { Pages = [collection.Pages[0], collection.Pages[1],
            collection.Pages[2] with { Excerpt = OlderLong }] };
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(null);
        });
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence,
            (await pipeline.RunAsync(Recipe, collection, Retrieval, default)).Outcome);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Recovered_extraction_cannot_resurrect_a_chunk_of_a_complete_old_sentence()
    {
        var collection = LongRepostCollection();
        var recovered = new GoalResearchDraftExtraction(Retrieval,
            [new(2, OlderLongStart + ",")], "reader.gguf", false, null);
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception("No model or substitution."));
        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default, recoveredExtraction: recovered);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, result.Outcome);
        Assert.Null(result.Draft);
    }

    private static GoalResearchBatchResult WithPriorCopy(GoalResearchDeclaredPublication? oldPublication, DateTimeOffset oldRetrieved,
        string newExcerpt) => new([
            new("https://one.example.com/article", "Earlier fixture", OlderSentence + " Archive notes discussed catalog metadata.", false, oldRetrieved, oldPublication),
            new("https://two.example.com/update", "Later fixture", newExcerpt, false, Retrieval, Recent)
        ], 2, 0, 0, 0);

    [Fact]
    public async Task Social_draft_keeps_exact_source_and_matches_legacy_phone_text_projection()
    {
        var recipe = Recipe with { OutputFormat = ApproveGoalResearchDraftRequest.SocialPostFormat };
        const string output = """[{"hook":"Looking for lighter mounts?","body":"A museum tested lightweight replica mounts.","callToAction":"What would you compare?","uncertainty":"The report does not measure popularity.","evidence":[1]}]""";
        var pipeline = new GoalResearchDraftPipeline((stage, _, instruction, prompt, _) =>
        {
            if (stage != GoalResearchStage.ExtractEvidence)
            {
                Assert.Contains("never claim popularity", instruction);
                Assert.Contains("Do not publish", instruction);
                Assert.Contains(Passage, prompt);
                var route = GoalResearchLocalStage.BuildRoute(stage, "Private social draft");
                Assert.Equal("reasoning", route.TaskType);
                var body = System.Text.Json.JsonSerializer.SerializeToElement(
                    GoalResearchLocalStage.BuildBody(stage, "local-test", instruction, prompt));
                var schema = body.GetProperty("response_format").GetProperty("json_schema")
                    .GetProperty("schema").GetProperty("items");
                var names = schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToArray();
                Assert.Equal(new[] { "hook", "body", "callToAction", "uncertainty", "evidence" }, names);
                Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
                var fields = schema.GetProperty("properties");
                Assert.Equal(65, fields.GetProperty("hook").GetProperty("maxLength").GetInt32());
                Assert.Equal(230, fields.GetProperty("body").GetProperty("maxLength").GetInt32());
                Assert.Equal(60, fields.GetProperty("callToAction").GetProperty("maxLength").GetInt32());
                Assert.False(fields.TryGetProperty("idea", out _));
            }
            return Task.FromResult<GoalResearchStageOutput?>(
                new(stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : output, "model.gguf", "standard",
                    stage != GoalResearchStage.ExtractEvidence, "text-vulkan",
                    "ld1-sha256:" + new string('b', 64), new string('a', 64)));
        });

        var result = await pipeline.RunAsync(recipe, Collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        var saved = result.Draft!;
        Assert.True(GoalResearchDraftPipeline.IsValidDraftReceipt(saved, recipe, Collection));
        Assert.Equal("reasoning", saved.SynthesisRoute!.RequestedRole);
        Assert.Equal("standard", saved.SynthesisRoute.ResolvedRole);
        Assert.Equal("text-vulkan", saved.SynthesisRoute.RuntimeBackend);
        Assert.True(saved.SynthesisUsedFallback);
        Assert.Equal("ld1-sha256:" + new string('b', 64), saved.SynthesisRoute.LaunchConfigurationFingerprint);
        Assert.Equal(new string('a', 64), saved.SynthesisRoute.VerifiedAtLaunchModelSha256);
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(saved, Recipe, Collection));
        Assert.Equal(Passage, Assert.Single(saved.Evidence).Quote);
        var idea = Assert.Single(saved.Ideas);
        Assert.Equal("What would you compare?", idea.SocialPost!.CallToAction);
        Assert.Equal(idea.SocialPost.Hook + "\n" + idea.SocialPost.Body + "\n" + idea.SocialPost.CallToAction, idea.Idea);
        Assert.False(GoalResearchDraftPipeline.IsValidDraftReceipt(saved with
        {
            Ideas = [idea with { Idea = "Changed text" }]
        }, recipe, Collection));
    }

    [Fact]
    public async Task Printable_synthesis_keeps_the_ordinary_idea_grammar_and_reasoning_route()
    {
        var printable = Recipe with { PrivateGoal = "Propose a 3D printable stand." };
        var pipeline = new GoalResearchDraftPipeline((stage, goal, instruction, prompt, cancellation) =>
        {
            if (stage == GoalResearchStage.ExtractEvidence)
                return Task.FromResult<GoalResearchStageOutput?>(new(ValidEvidence, "model.gguf", "standard", false));
            Assert.Equal(GoalResearchStage.SynthesizeDraft, stage);
            Assert.Equal("reasoning", GoalResearchLocalStage.BuildRoute(stage, goal).TaskType);
            Assert.Contains("one physical object", instruction);
            var body = System.Text.Json.JsonSerializer.SerializeToElement(
                GoalResearchLocalStage.BuildBody(stage, "local-test", instruction, prompt));
            var fields = body.GetProperty("response_format").GetProperty("json_schema")
                .GetProperty("schema").GetProperty("items").GetProperty("properties");
            Assert.True(fields.TryGetProperty("idea", out _));
            Assert.False(fields.TryGetProperty("hook", out _));
            return Task.FromResult<GoalResearchStageOutput?>(new(ValidIdea, "model.gguf", "reasoning", false, "text-vulkan"));
        });
        var result = await pipeline.RunAsync(printable, Collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Null(Assert.Single(result.Draft!.Ideas).SocialPost);
    }

    [Theory]
    [InlineData("""[{"hook":"Hook","body":"Body","callToAction":"Question?","uncertainty":"Unknown","evidence":[2]}]""")]
    [InlineData("""[{"hook":"Hook","body":"Body","callToAction":"Visit https://example.com","uncertainty":"Unknown","evidence":[1]}]""")]
    [InlineData("""[{"hook":"Hook","body":"Body","callToAction":"Ask","uncertainty":"Unknown","evidence":[1],"publish":true}]""")]
    [InlineData("""[{"hook":"Hook","body":"Body","uncertainty":"Unknown","evidence":[1]}]""")]
    [InlineData(ValidIdea)]
    public async Task Social_draft_refuses_other_shapes_or_invented_citations(string output)
    {
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(
            new(stage == GoalResearchStage.ExtractEvidence ? ValidEvidence : output, "model.gguf", "standard", false)));
        var result = await pipeline.RunAsync(Recipe with { OutputFormat = ApproveGoalResearchDraftRequest.SocialPostFormat },
            Collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.RejectedOutput, result.Outcome);
        Assert.Null(result.Draft);
    }

    [Theory]
    [InlineData("[99]")]
    [InlineData("[0]")]
    [InlineData("[1,1]")]
    [InlineData("""["The museum sold a million 3D prints."]""")]
    [InlineData("""[{"source":1,"quote":"The museum tested lightweight replica mounts."}]""")]
    [InlineData("```json\n[1]\n```")]
    public async Task Fabricated_or_ambiguous_evidence_stops_before_synthesis(string output)
    {
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(new(output, "small.gguf", "fast", false));
        });
        var result = await pipeline.RunAsync(Recipe, Collection, Retrieval, default);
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
        var result = await pipeline.RunAsync(Recipe, Collection, Retrieval, default);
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
            (await pipeline.RunAsync(Recipe, Collection with { Pages = [] }, Retrieval, default)).Outcome);
        Assert.Equal(0, calls);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, (await pipeline.RunAsync(Recipe, Collection, Retrieval, default)).Outcome);
        Assert.Equal(1, calls);
        var unavailable = new GoalResearchDraftPipeline((_, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(null));
        Assert.Equal(GoalResearchDraftOutcome.ModelUnavailable, (await unavailable.RunAsync(Recipe, Collection, Retrieval, default)).Outcome);
    }

    [Theory]
    [InlineData("café", "café")]
    [InlineData("café", "cafe\u0301")]
    [InlineData("cafe\u0301", "café")]
    public async Task Typographic_reposts_are_not_presented_as_distinct_evidence_but_exact_source_words_remain(
        string firstSpelling, string secondSpelling)
    {
        string original = $"The {firstSpelling}'s fixture carried -5 degrees of tilt.";
        string repeated = $"The {secondSpelling}’s fixture  carried -5 degrees of tilt.";
        string different = $"The {secondSpelling}’s fixture carried 5 degrees of tilt.";
        var collection = new GoalResearchBatchResult(
            [new("https://one.example.com/a", "A", original, false, Retrieval, Recent),
             new("https://two.example.com/b", "B", repeated + " " + different, false, Retrieval, Recent)],
            2, 0, 0, 0);
        string? extraction = null;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, input, _) =>
        {
            if (stage == GoalResearchStage.ExtractEvidence) extraction = input;
            return Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence
                ? "[1,2]" : ValidIdea, "model.gguf", "standard", false));
        });

        var result = await pipeline.RunAsync(Recipe, collection, Retrieval, default);
        Assert.Equal(GoalResearchDraftOutcome.Ready, result.Outcome);
        using var request = System.Text.Json.JsonDocument.Parse(extraction!);
        Assert.Equal(2, request.RootElement.GetProperty("passages").GetArrayLength());
        Assert.Equal(new[] { original, different }, result.Draft!.Evidence.Select(row => row.Quote).ToArray());
        Assert.Equal(new[] { 1, 2 }, result.Draft.Evidence.Select(row => row.SourceIndex).ToArray());
    }

    [Fact]
    public async Task Passages_are_exact_bounded_pieces_of_the_sources_interleaved_between_them()
    {
        string longSentence = "Vendors showed " + string.Join(", ", Enumerable.Repeat("a faster enclosed printer", 14)) + ".";
        var collection = new GoalResearchBatchResult(
            [new("https://one.example.com/a", "A", longSentence + " Ok.\nMakers ask for quieter fans in small rooms.", false, Retrieval, Recent),
             new("https://two.example.com/b", "B", "Weighted supports held the glass objects! " + new string('x', 300), false, Retrieval, Recent)],
            2, 0, 0, 0);
        string prompt = "";
        var pipeline = new GoalResearchDraftPipeline((_, _, _, input, _) =>
        {
            prompt = input;
            return Task.FromResult<GoalResearchStageOutput?>(new("[]", "small.gguf", "fast", false));
        });
        await pipeline.RunAsync(Recipe, collection, Retrieval, default);

        using var sent = System.Text.Json.JsonDocument.Parse(prompt);
        string[] texts = sent.RootElement.GetProperty("passages").EnumerateArray()
            .Select(row => row.GetProperty("text").GetString()!).ToArray();
        Assert.All(texts, text => Assert.InRange(text.Length, 20, 240));
        Assert.All(texts, text => Assert.Contains(collection.Pages, page => page.Excerpt.Contains(text, StringComparison.Ordinal)));
        Assert.StartsWith("Vendors showed", texts[0], StringComparison.Ordinal);
        Assert.Equal("Weighted supports held the glass objects!", texts[1]);
        Assert.Contains("Makers ask for quieter fans in small rooms.", texts);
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.RunAsync(Recipe, Collection, Retrieval, stop.Token));
        Assert.Equal(duringExtraction ? 1 : 2, calls);
    }
}
