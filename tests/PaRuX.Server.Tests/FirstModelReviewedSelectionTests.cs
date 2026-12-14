using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelReviewedSelectionTests
{
    [Theory]
    [InlineData("revision")]
    [InlineData("quantization")]
    [InlineData("size")]
    [InlineData("file")]
    [InlineData("digest")]
    [InlineData("part-order")]
    [InlineData("repo")]
    [InlineData("lane")]
    [InlineData("unpinned")]
    [InlineData("ambiguous")]
    public void Reused_id_only_preserves_the_exact_manual_artifact(string change)
    {
        FirstModelCandidate original = Published();
        FirstModelCandidate refreshed = Published();
        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(original);
        FirstModelCandidate automatic = Published();
        automatic.Model.Id = "current-automatic";
        List<FirstModelCandidate> candidates = [refreshed, automatic];
        switch (change)
        {
            case "revision": refreshed.Model.ProviderRevision = new string('b', 40); break;
            case "quantization": refreshed.Model.ChosenQuant = "Q8_0"; break;
            case "size": refreshed.Model.ProviderFiles[0].SizeBytes++; break;
            case "file": refreshed.Model.ProviderFiles[0].Path = "changed.gguf"; break;
            case "digest": refreshed.Model.ProviderFiles[0].Sha256 = new string('b', 64); break;
            case "part-order": refreshed.Model.ProviderFiles.Reverse(); break;
            case "repo": refreshed.Model.HuggingFaceRepoId = "fixture/changed"; break;
            case "lane": refreshed.Model.ContentProfileId = ModelContentProfileIds.Uncensored; break;
            case "unpinned": refreshed.Model.ProviderFiles.Clear(); break;
            case "ambiguous": candidates.Add(Published()); break;
        }
        var advice = new FirstModelAdvice { RecommendedId = automatic.Model.Id, Candidates = candidates };
        var selection = FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed);
        Assert.False(selection.IsExplicit);
        Assert.Same(automatic, selection.Candidate);
    }

    [Fact]
    public void An_ambiguous_current_default_id_cannot_be_substituted_for_a_manual_choice()
    {
        var old = Published();
        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(old);
        var advice = new FirstModelAdvice { Candidates = [Published(), Published()], RecommendedId = old.Model.Id };
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed));
    }

    [Fact]
    public void An_identical_pin_retains_the_choice_and_displays_refreshed_fit()
    {
        var old = Published();
        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(old);
        old.Model.ProviderFiles[0].Sha256 = new string('b', 64); // the review stores immutable values
        var current = Published();
        current.Suitability = "TooLarge";
        current.Reason = "The available memory fell.";
        var advice = new FirstModelAdvice { Candidates = [current] };

        var selection = FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed);
        Assert.True(selection.IsExplicit);
        Assert.Same(current, selection.Candidate);
        Assert.Contains("memory fell", selection.Candidate!.Reason);
    }

    [Fact]
    public void Unverified_discovery_can_be_browsed_but_not_reattributed_to_a_new_snapshot()
    {
        var old = Published();
        old.Model.ProviderFiles.Clear();
        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(old);
        Assert.True(FirstModelRecommendationPresenter.ResolveReviewedSelection(new() { Candidates = [old] }, reviewed).IsExplicit);
        var current = Published();
        current.Model.ProviderFiles.Clear();
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveReviewedSelection(new() { Candidates = [current] }, reviewed));
    }

    [Fact]
    public void Installed_choice_uses_only_the_same_observed_file_metadata_after_refresh()
    {
        var old = Installed();
        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(old);
        var current = Installed();
        var advice = new FirstModelAdvice { Candidates = [current] };
        Assert.Same(current, FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed).Candidate);
        current.Model.InstalledObservationWriteUtc = current.Model.InstalledObservationWriteUtc!.Value.AddTicks(1);
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed));
    }

    private static FirstModelCandidate Published() => new()
    {
        Suitability = "FitsOnGpu", Rank = 100,
        Model = new RecommendedModel
        {
            Id = "reused-id", HuggingFaceRepoId = "fixture/model", CapabilityIds = [ModelCapabilityIds.GeneralChat],
            SourceKind = "discovered", ChosenQuant = "Q4_K_M", EstimatedSizeBytes = 200,
            ProviderRevision = new string('a', 40), ProviderFiles =
            [
                new() { Path = "model-00001-of-00002.gguf", SizeBytes = 100, Sha256 = new string('a', 64) },
                new() { Path = "model-00002-of-00002.gguf", SizeBytes = 100, Sha256 = new string('c', 64) }
            ]
        }
    };

    private static FirstModelCandidate Installed() => new()
    {
        IsInstalled = true, Suitability = "CpuOnly",
        Model = new RecommendedModel
        {
            Id = "local:fixture", SourceKind = "installed", EstimatedSizeBytes = 100,
            InstalledObservationWriteUtc = new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc)
        }
    };
}
