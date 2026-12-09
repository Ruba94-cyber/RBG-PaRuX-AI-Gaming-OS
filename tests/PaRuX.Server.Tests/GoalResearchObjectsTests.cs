using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchObjectsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "parux-objects-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private static GoalResearchDraft Draft(params string[] ideas) => new([new(1, "a quoted passage from a source")],
        ideas.Select(idea => new GoalResearchDraftIdea(idea, "demand unknown", [1])).ToArray(), "m.gguf", "m.gguf", false, false);

    private static async Task<GoalResearchDraft> AddAsync(GoalResearchDraft draft, string folder,
        Func<string, CancellationToken, Task<PrintableModelResponse>> design, Action checkAdmission, TimeSpan budget,
        CancellationToken ct) =>
        (await GoalResearchObjects.PrepareAsync(draft, folder, design, checkAdmission, budget, ct)).Draft;

    private static PrintableModelResponse Made() => new() { StlBase64 = "c3Rs", PreviewPngBase64 = "cG5n" };

    [Theory]
    [InlineData("Propose ten 3D-printable product ideas", true)]
    [InlineData("Idee da stampare in 3D", true)]
    [InlineData("Give me the STL of each idea", true)]
    [InlineData("Proponi idee 3D stampabili per organizzare i cavi", true)]
    [InlineData("Summarise what is new about local AI models", false)]
    [InlineData("Find animation fans talking about 3D scenes", false)]
    [InlineData("Print the report about recent 3D animation", false)]
    [InlineData("Trova spunti per storie 3D e video", false)]
    [InlineData("Find 3D printing trends without generating files", false)]
    [InlineData("For 3D printing ideas, text only and no STL", false)]
    [InlineData("Cerca spunti per la stampa 3D senza generare file", false)]
    [InlineData("Trova idee 3D stampabili, non creare STL", false)]
    public void Only_goals_about_3d_printing_get_files(string goal, bool wanted) =>
        Assert.Equal(wanted, GoalResearchObjects.Wanted(goal));

    [Fact]
    public async Task Each_idea_that_can_be_designed_gets_its_own_file_and_the_others_stay_text()
    {
        var draft = await AddAsync(Draft("hook", "cloud", "tray"), _folder,
            (idea, _) => Task.FromResult(idea == "cloud" ? new PrintableModelResponse { ErrorCode = "not_printable" } : Made()),
            () => { }, TimeSpan.FromMinutes(1), default);

        Assert.Equal([true, false, true], draft.Ideas.Select(idea => idea.StlFile is not null));
        Assert.All(draft.Ideas.Where(idea => idea.StlFile is not null), idea => Assert.True(GoalResearchObjects.IsFileName(idea.StlFile!)));
        Assert.True(File.Exists(Path.Combine(_folder, Path.ChangeExtension(draft.Ideas[2].StlFile!, ".png"))));
        Assert.StartsWith("idea-3-", draft.Ideas[2].StlFile);
    }

    [Fact]
    public async Task A_new_run_keeps_the_saved_drafts_files_until_it_is_saved_itself()
    {
        var first = await AddAsync(Draft("hook"), _folder, (_, _) => Task.FromResult(Made()), () => { }, TimeSpan.FromMinutes(1), default);
        var second = await AddAsync(Draft("tray"), _folder, (_, _) => Task.FromResult(Made()), () => { }, TimeSpan.FromMinutes(1), default);

        Assert.True(File.Exists(Path.Combine(_folder, first.Ideas[0].StlFile!)));
        string unrelated = Path.Combine(_folder, "idea-9-11223344.stl");
        File.WriteAllText(unrelated, "unowned");
        GoalResearchObjects.PruneSuperseded(_folder, first, second);
        Assert.Equal("unowned", File.ReadAllText(unrelated));
        Assert.False(File.Exists(Path.Combine(_folder, first.Ideas[0].StlFile!)));
        Assert.True(File.Exists(Path.Combine(_folder, second.Ideas[0].StlFile!)));
    }

    [Theory]
    [InlineData("idea-1.stl", true)]
    [InlineData("idea-10-0a1b2c3d.stl", true)]
    [InlineData("idea-1.stl\n", false)]
    [InlineData("..\\idea-1.stl", false)]
    public void Only_plain_idea_file_names_are_accepted(string name, bool ok)
    {
        Assert.Equal(ok, GoalResearchObjects.IsFileName(name));
    }

    [Fact]
    public async Task A_design_that_runs_out_of_time_does_not_stop_the_next_ideas()
    {
        var draft = await AddAsync(Draft("hook", "tray"), _folder,
            (idea, _) => Task.FromResult(idea == "hook" ? new PrintableModelResponse { ErrorCode = "model_unavailable" } : Made()),
            () => { }, TimeSpan.FromMinutes(1), default);

        Assert.Equal([false, true], draft.Ideas.Select(idea => idea.StlFile is not null));
    }

    [Fact]
    public async Task Without_a_large_model_the_ideas_are_kept_and_nothing_else_is_tried()
    {
        int calls = 0;
        var draft = await AddAsync(Draft("hook", "tray"), _folder,
            (_, _) => { calls++; return Task.FromResult(new PrintableModelResponse { ErrorCode = "needs_larger_model" }); },
            () => { }, TimeSpan.FromMinutes(1), default);

        Assert.Equal(1, calls);
        Assert.Equal(2, draft.Ideas.Count);
        Assert.All(draft.Ideas, idea => Assert.Null(idea.StlFile));
    }

    [Fact]
    public async Task Missing_or_malformed_artifact_keeps_the_idea_without_publishing_a_file()
    {
        var draft = await AddAsync(Draft("empty", "broken", "tray"), _folder,
            (idea, _) => Task.FromResult(idea switch
            {
                "empty" => new PrintableModelResponse { StlBase64 = "", PreviewPngBase64 = "cG5n" },
                "broken" => new PrintableModelResponse { StlBase64 = "c3Rs", PreviewPngBase64 = "!invalid" },
                _ => Made()
            }), () => { }, TimeSpan.FromMinutes(1), default);
        Assert.Equal([false, false, true], draft.Ideas.Select(idea => idea.StlFile is not null));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Theory]
    [InlineData("observed.gguf", "coding", "text-vulkan", true)]
    [InlineData("private/observed.gguf", "coding", "text-vulkan", false)]
    [InlineData("observed.gguf", "reasoning", "text-vulkan", false)]
    [InlineData("observed.gguf", "coding", "external", false)]
    public async Task Records_only_valid_observations_on_complete_pairs(string model, string role, string backend, bool valid)
    {
        var trace = new GoalResearchDesignObservation("local_model", model, false, new(role, "coding", backend));
        var draft = await AddAsync(Draft("complete", "missing"), _folder, (idea, _) =>
        {
            var result = Made();
            result.GenerationKind = "local_model";
            result.ModelFile = model;
            result.DesignObservation = trace;
            if (idea == "missing") result.PreviewPngBase64 = "";
            return Task.FromResult(result);
        }, () => { }, TimeSpan.FromMinutes(1), default);
        Assert.Equal(valid ? trace : null, draft.Ideas[0].Design);
        Assert.NotNull(draft.Ideas[0].StlFile);
        Assert.Null(draft.Ideas[1].StlFile);
        Assert.Null(draft.Ideas[1].Design);
    }

    [Fact]
    public async Task Missing_or_invalid_folder_is_resolved_before_admitting_any_design()
    {
        Directory.CreateDirectory(_folder);
        string ordinary = Path.Combine(_folder, "ordinary", "nested");
        Assert.True(GoalResearchObjects.TryPrepareOutputFolder(ordinary));
        Assert.True(Directory.Exists(ordinary));

        string leaf = Path.Combine(_folder, "not-a-folder");
        await File.WriteAllTextAsync(leaf, "ordinary synthetic fixture");
        var draft = await AddAsync(Draft("tray"), Path.Combine(leaf, "nested"),
            (_, _) => throw new InvalidOperationException("The design must not start."), () => { },
            TimeSpan.FromMinutes(1), default);
        Assert.Null(Assert.Single(draft.Ideas).StlFile);
        Assert.Equal("ordinary synthetic fixture", await File.ReadAllTextAsync(leaf));
    }

    [Fact]
    public async Task A_preview_name_collision_preserves_the_other_file_and_removes_only_the_new_stl()
    {
        Directory.CreateDirectory(_folder);
        string preview = Path.Combine(_folder, "idea-1-12345678.png");
        await File.WriteAllTextAsync(preview, "previous file");
        await Assert.ThrowsAsync<IOException>(() => GoalResearchObjects.WritePairAsync(
            _folder, "idea-1-12345678.stl", new byte[] { 1 }, new byte[] { 2 }, default));
        Assert.Equal(preview, Assert.Single(Directory.GetFiles(_folder)));
        Assert.Equal("previous file", await File.ReadAllTextAsync(preview));
    }

    [Fact]
    public async Task Explicit_stop_discards_only_pairs_created_by_the_interrupted_run()
    {
        var prior = await AddAsync(Draft("saved"), _folder,
            (_, _) => Task.FromResult(Made()), () => { }, TimeSpan.FromMinutes(1), default);
        string[] oldFiles = Directory.GetFiles(_folder).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AddAsync(
            Draft("new", "stopped"), _folder, (idea, _) =>
            {
                if (idea == "stopped") stop.Cancel();
                return Task.FromResult(Made());
            }, () => { }, TimeSpan.FromMinutes(1), stop.Token));
        Assert.Equal(oldFiles, Directory.GetFiles(_folder).OrderBy(path => path, StringComparer.Ordinal).ToArray());
        Assert.NotNull(prior.Ideas[0].StlFile);
    }

    [Fact]
    public async Task Discard_tracks_created_files_not_all_references_in_the_prepared_draft()
    {
        var old = await AddAsync(Draft("old"), _folder, (_, _) => Task.FromResult(Made()),
            () => { }, TimeSpan.FromMinutes(1), default);
        var input = Draft("new");
        input = input with { Ideas = [old.Ideas[0], input.Ideas[0]] };
        var prepared = await GoalResearchObjects.PrepareAsync(input, _folder, (idea, _) => Task.FromResult(
            idea == "old" ? new PrintableModelResponse { ErrorCode = "unavailable" } : Made()),
            () => { }, TimeSpan.FromMinutes(1), default);

        string oldStl = Path.Combine(_folder, prepared.Draft.Ideas[0].StlFile!);
        string newStl = Path.Combine(_folder, prepared.Draft.Ideas[1].StlFile!);
        Assert.True(File.Exists(oldStl) && File.Exists(newStl));
        prepared.DiscardUnpublishedFiles();
        Assert.Equal("stl", await File.ReadAllTextAsync(oldStl));
        Assert.Equal("png", await File.ReadAllTextAsync(Path.ChangeExtension(oldStl, ".png")));
        Assert.False(File.Exists(newStl));
        Assert.False(File.Exists(Path.ChangeExtension(newStl, ".png")));
        await File.WriteAllTextAsync(newStl, "later occupant");
        prepared.DiscardUnpublishedFiles();
        Assert.Equal("later occupant", await File.ReadAllTextAsync(newStl));
    }

    [Fact]
    public async Task Running_out_of_time_keeps_the_files_already_made_but_a_stop_cancels_the_run()
    {
        var draft = await AddAsync(Draft("hook", "tray"), _folder,
            async (idea, ct) => { if (idea == "tray") await Task.Delay(Timeout.Infinite, ct); return Made(); },
            () => { }, TimeSpan.FromSeconds(1), default);
        Assert.Equal([true, false], draft.Ideas.Select(idea => idea.StlFile is not null));

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AddAsync(Draft("hook"), _folder,
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Made(); }, () => { }, TimeSpan.FromMinutes(1), stop.Token));
    }
}
