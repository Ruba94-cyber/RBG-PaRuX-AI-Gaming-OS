using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedMediaAssistantPlanTests
{
    private const string Repo = "fixture/Qwen3.5-4B-GGUF";
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Runtime_assistant_leaf_selects_the_same_one_part_in_the_review_and_replan(bool includeAlternative)
    {
        string leaf = LocalAiPaths.StandardAssistantFileName;
        string stem = Path.GetFileNameWithoutExtension(leaf);
        string exactPath = "quants/" + leaf;
        var entries = new List<GgufSplitSetGrouper.Entry> { Entry(exactPath) };
        if (includeAlternative)
            entries.Add(Entry("misc/another-model-Q4_K_M.gguf"));
        ModelDownloadPlan reviewed = ModelDownloadPlanner.Plan(Repo, Revision, entries, "Q4_K_M", setName: stem, partCount: 1);
        ModelDownloadPlan replanned = ModelDownloadPlanner.Plan(Repo, reviewed.Revision, entries, "Q4_K_M",
            setName: stem, directory: reviewed.Directory, partCount: 1);
        Assert.Equal(exactPath, Assert.Single(reviewed.Parts).RepoFilePath);
        Assert.Equal(exactPath, Assert.Single(replanned.Parts).RepoFilePath);
        Assert.Equal(leaf, replanned.Parts[0].FileName);
        Assert.Equal(Revision, replanned.Revision);
        Assert.Equal(1, replanned.PartCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("split")]
    [InlineData("duplicate")]
    public void No_exact_unique_single_file_is_refused(string scenario)
    {
        string leaf = LocalAiPaths.StandardAssistantFileName;
        string stem = Path.GetFileNameWithoutExtension(leaf);
        GgufSplitSetGrouper.Entry[] entries = scenario switch
        {
            "missing" => [Entry("quants/another-model-Q4_K_M.gguf")],
            "split" => [Entry("quants/" + stem + "-00001-of-00002.gguf"), Entry("quants/" + stem + "-00002-of-00002.gguf")],
            _ => [Entry("one/" + leaf), Entry("two/" + leaf)]
        };
        Assert.Throws<InvalidDataException>(() =>
            ModelDownloadPlanner.Plan(Repo, Revision, entries, "Q4_K_M", setName: stem, partCount: 1));
    }

    [Fact]
    public void Guided_setup_reviews_and_replans_the_runtime_leaf_without_owning_other_transfer_jobs()
    {
        const string relative = "src/PaRuX.Server/MediaSetupService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);

        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("private async Task DownloadAssistantAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("private sealed record PreparedGuidedCheckpoint", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string body = source[start..end];
        Assert.Contains("Path.GetFileNameWithoutExtension(LocalAiPaths.StandardAssistantFileName)", body);
        int review = body.IndexOf("PlanModelDownloadAsync", StringComparison.Ordinal);
        int replan = body.IndexOf("StartModelDownloadPlanAsync", StringComparison.Ordinal);
        Assert.True(review >= 0 && replan > review);
        Assert.Contains("setName: setName, partCount: 1", body[review..replan]);
        Assert.Contains("setName: setName, expectedRevision: plan.Revision", body[replan..]);
        Assert.Contains("RequireAssistantPublisherPins(plan)", body[review..replan]);
        Assert.Contains("directory: plan.Directory, partCount: 1, expectedPublisherFiles: reviewedFiles", body[replan..]);
        Assert.Contains("ownsJobs: false", body[replan..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Guided_assistant_captures_detached_exact_pins_for_the_whole_planned_set(bool withProjector)
    {
        ModelDownloadPlanFile model = FilePin(LocalAiPaths.StandardAssistantFileName, 123, 'A');
        ModelDownloadPlanFile projector = FilePin("mmproj-fixture.gguf", 456, 'b');
        var plan = new ModelDownloadPlan { PartCount = 1, Parts = [model], Projector = withProjector ? projector : null };

        var reviewed = MediaSetupService.RequireAssistantPublisherPins(plan);
        model.Sha256 = null;
        projector.SizeBytes = 1;

        Assert.Equal(withProjector ? 2 : 1, reviewed.Count);
        Assert.Equal(("quants/" + model.FileName, 123L, new string('a', 64)),
            (reviewed[0].Path, reviewed[0].SizeBytes, reviewed[0].Sha256));
        if (withProjector)
            Assert.Equal(("quants/" + projector.FileName, 456L, new string('b', 64)),
                (reviewed[1].Path, reviewed[1].SizeBytes, reviewed[1].Sha256));
    }

    [Theory]
    [InlineData("leaf")]
    [InlineData("split")]
    [InlineData("missing")]
    [InlineData("model-hash")]
    [InlineData("projector-hash")]
    [InlineData("projector-size")]
    [InlineData("projector-path")]
    public void Guided_assistant_refuses_unreviewable_or_inexact_plans(string fault)
    {
        ModelDownloadPlanFile model = FilePin(LocalAiPaths.StandardAssistantFileName, 123, 'a');
        ModelDownloadPlanFile projector = FilePin("mmproj-fixture.gguf", 456, 'b');
        var plan = new ModelDownloadPlan { PartCount = 1, Parts = [model], Projector = projector };
        switch (fault)
        {
            case "leaf": model.FileName = "another-model.gguf"; break;
            case "split": plan.PartCount = 2; break;
            case "missing": plan.Parts.Clear(); break;
            case "model-hash": model.Sha256 = null; break;
            case "projector-hash": projector.Sha256 = "unverified"; break;
            case "projector-size": projector.SizeBytes = 0; break;
            case "projector-path": projector.RepoFilePath = "../unreviewed.gguf"; break;
        }
        Assert.Throws<InvalidDataException>(() => MediaSetupService.RequireAssistantPublisherPins(plan));
    }

    private static ModelDownloadPlanFile FilePin(string fileName, long size, char hash) =>
        new() { FileName = fileName, RepoFilePath = "quants/" + fileName, SizeBytes = size, Sha256 = new string(hash, 64) };

    private static GgufSplitSetGrouper.Entry Entry(string path) => new(path, 123, new string('b', 64));
}
