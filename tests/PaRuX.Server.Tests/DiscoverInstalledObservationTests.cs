using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverInstalledObservationTests
{
    [Theory]
    [InlineData("matching", true)]
    [InlineData("unknown-repo-on-both", true)]
    [InlineData("same-size-replacement", false)]
    [InlineData("other-publisher", false)]
    [InlineData("publisher-no-longer-known", false)]
    [InlineData("projector-detached", false)]
    [InlineData("projector-added", false)]
    [InlineData("older-core-without-observation", false)]
    [InlineData("invalid-advice-time", false)]
    [InlineData("invalid-inventory-time-kind", false)]
    [InlineData("incomplete-split", false)]
    [InlineData("complete-split", true)]
    [InlineData("ambiguous-basename", false)]
    [InlineData("ordinary-remote", false)]
    public void CurrentInventoryCannotInheritAdviceFromADifferentObservation(string scenario, bool bound)
    {
        DateTime writeUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string name = scenario.EndsWith("-split", StringComparison.Ordinal) ? "model-00001-of-00002.gguf" : "model.gguf";
        var row = new ManagedModelInfo
        {
            FileName = name, FilePath = "managed/" + name, LastWriteTimeUtc = writeUtc,
            SizeBytes = 1_000, RepoId = "fixture/Original"
        };
        var advice = new RecommendedModel
        {
            SourceKind = "installed", SizeBasis = "exact_local_file",
            Id = "local:" + name[..^5], EstimatedSizeBytes = row.SizeBytes, HuggingFaceRepoId = row.RepoId,
            InstalledObservationWriteUtc = writeUtc
        };
        var inventory = new List<ManagedModelInfo> { row };
        switch (scenario)
        {
            case "unknown-repo-on-both": row.RepoId = null; advice.HuggingFaceRepoId = ""; break;
            case "same-size-replacement": row.LastWriteTimeUtc = writeUtc.AddSeconds(1); break;
            case "other-publisher": row.RepoId = "fixture/Replacement"; break;
            case "publisher-no-longer-known": row.RepoId = null; break;
            case "projector-detached": advice.HasVisionProjector = true; break;
            case "projector-added": row.ProjectorFileName = "mmproj.gguf"; break;
            case "older-core-without-observation": advice.InstalledObservationWriteUtc = null; break;
            case "invalid-advice-time": advice.InstalledObservationWriteUtc = DateTime.SpecifyKind(default, DateTimeKind.Utc); break;
            case "invalid-inventory-time-kind": row.LastWriteTimeUtc = DateTime.SpecifyKind(writeUtc, DateTimeKind.Unspecified); break;
            case "incomplete-split": row.SplitSet = new() { PartCount = 2, Complete = false }; break;
            case "complete-split": row.SplitSet = new() { PartCount = 2, Complete = true }; break;
            case "ambiguous-basename": inventory.Add(new() { FileName = name.ToUpperInvariant(), FilePath = "other/" + name }); break;
            case "ordinary-remote": advice.SourceKind = "discovered"; break;
        }

        DiscoverLocalFile? result = ModelDiscoverPolicy.BindInstalledFile(advice, inventory);
        if (!bound) Assert.Null(result);
        else Assert.Equal(row.FilePath, Assert.IsType<DiscoverLocalFile>(result).FilePath);
    }
}
