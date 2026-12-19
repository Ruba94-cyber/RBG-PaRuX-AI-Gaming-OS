using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDownloadPlannerTextOnlyNoteTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void Vision_model_with_no_projector_keeps_the_existing_note()
    {
        ModelDownloadPlan plan = ModelDownloadPlanner.Plan("unsloth/Qwen3-VL-8B-Instruct-GGUF", Revision, new[]
        {
            E("Qwen3-VL-8B-Instruct-Q4_K_M.gguf")
        }, null);

        Assert.Equal(
            "This qwen3-vl model needs a vision projector, and this repository lists none. It will run text-only.",
            plan.TextOnlyNote);
    }

    [Fact]
    public void Vision_model_with_only_other_family_projectors_says_none_match_its_family()
    {
        ModelDownloadPlan plan = ModelDownloadPlanner.Plan("unsloth/Qwen3-VL-8B-Instruct-GGUF", Revision, new[]
        {
            E("Qwen3-VL-8B-Instruct-Q4_K_M.gguf"),
            E("mmproj-llava-v1.6-mistral-F16.gguf")
        }, null);

        Assert.Null(plan.Projector);
        Assert.Equal(
            "This qwen3-vl model needs a vision projector, but this repository lists projectors with no match for its family. It will run text-only.",
            plan.TextOnlyNote);
    }

    [Fact]
    public void Text_only_model_never_pairs_an_unrelated_projector()
    {
        ModelDownloadPlan plan = ModelDownloadPlanner.Plan("Qwen/Qwen3-8B-GGUF", Revision, new[]
        {
            E("Qwen3-8B-Q4_K_M.gguf", 50),
            E("mmproj-Qwen3-VL-8B-F16.gguf", 17)
        }, "Q4_K_M");

        Assert.Null(plan.Projector);
        Assert.Null(plan.TextOnlyNote);
        Assert.Equal(50, plan.TotalBytes);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("digest")]
    [InlineData("incomplete")]
    [InlineData("identical")]
    public void Repeated_selected_projector_paths_are_not_download_plans(string duplicate)
    {
        const string model = "Qwen3-VL-8B-Instruct-Q4_K_M.gguf";
        const string projector = "weights/mmproj-Qwen3-VL-8B-F16.gguf";
        var first = new GgufSplitSetGrouper.Entry(projector, 17, new string('a', 64));
        var second = duplicate switch
        {
            "size" => first with { SizeBytes = 18 },
            "digest" => first with { Sha256 = new string('b', 64) },
            "incomplete" => first with { SizeBytes = 0, Sha256 = null },
            _ => first
        };
        // Input order cannot choose which publisher pin appears reviewed.
        foreach (var rows in new[] { new[] { E(model), first, second }, new[] { E(model), second, first } })
        {
            InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
                ModelDownloadPlanner.Plan("sample/Qwen3-VL-GGUF", Revision, rows, "Q4_K_M"));
            Assert.Contains("selected vision projector is ambiguous", error.Message);
        }
    }

    [Fact]
    public void A_unique_matching_projector_retains_exact_pin_despite_unrelated_duplicates()
    {
        const string model = "Qwen3-VL-8B-Instruct-Q4_K_M.gguf";
        const string projector = "weights/mmproj-Qwen3-VL-8B-F16.gguf";
        const string unrelated = "mmproj-llava-v1.6-mistral-F16.gguf";
        string digest = new('a', 64);
        ModelDownloadPlan plan = ModelDownloadPlanner.Plan("sample/Qwen3-VL-GGUF", Revision,
            [E(model), new(projector, 17, digest), E(unrelated), E(unrelated, 18)], "Q4_K_M");

        var chosen = Assert.IsType<ModelDownloadPlanFile>(plan.Projector);
        Assert.Equal(projector, chosen.RepoFilePath);
        Assert.Equal(17, chosen.SizeBytes);
        Assert.Equal(digest, chosen.Sha256);
        Assert.EndsWith(Revision + "/" + projector, chosen.DownloadUrl);
        Assert.Null(plan.TextOnlyNote);
    }

    private static GgufSplitSetGrouper.Entry E(string path, long size = 100) => new(path, size, null);
}
