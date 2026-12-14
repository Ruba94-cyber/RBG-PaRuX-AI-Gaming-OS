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
        Assert.Contains("directory: plan.Directory, partCount: 1", body[replan..]);
        Assert.Contains("ownsJobs: false", body[replan..]);
    }

    private static GgufSplitSetGrouper.Entry Entry(string path) => new(path, 123, new string('b', 64));
}
