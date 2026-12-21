using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverTaskProfileTests
{
    [Theory]
    [InlineData(DiscoverTask.Coding, ModelCapabilityIds.Coding, RoleProfile.Coding)]
    [InlineData(DiscoverTask.Reasoning, ModelCapabilityIds.Reasoning, RoleProfile.Reasoning)]
    [InlineData(DiscoverTask.Vision, ModelCapabilityIds.Vision, RoleProfile.Vision)]
    public void The_task_profile_is_not_a_chat_selection(DiscoverTask task, string capability, RoleProfile role)
    {
        var (entry, advice, model) = Fixture(task, capability);
        Assert.Equal(role, ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model])?.Profile);
        Assert.False(ModelDiscoverPolicy.CanChooseSpecialistInChat(entry, advice, [model]));
        advice.CapabilityIds.Add(ModelCapabilityIds.GeneralChat);
        Assert.True(ModelDiscoverPolicy.CanChooseSpecialistInChat(entry, advice, [model]));
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry with { Task = DiscoverTask.Chat }, advice, [model]));
    }

    [Theory]
    [InlineData("changed-part")]
    [InlineData("reordered")]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("changed-repository")]
    [InlineData("changed-first-observation")]
    [InlineData("duplicate")]
    public void Whole_set_navigation_does_not_rebind_to_another_inventory(string change)
    {
        var (entry, advice, model) = Fixture(DiscoverTask.Coding, ModelCapabilityIds.Coding, split: true);
        var target = ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model])!;
        Assert.NotNull(target);
        Assert.True(ModelDiscoverPolicy.MatchesTaskProfileInventory(target, [model]));
        switch (change)
        {
            case "changed-part": model.SplitSet!.PartFileNames[1] = "Different-00002-of-00002.gguf"; break;
            case "reordered": model.SplitSet!.PartFileNames.Reverse(); break;
            case "missing": model.SplitSet!.PartFileNames.RemoveAt(1); break;
            case "incomplete": model.SplitSet!.Complete = false; break;
            case "changed-repository": model.RepoId = "publisher/other"; break;
            case "changed-first-observation": model.LastWriteTimeUtc = model.LastWriteTimeUtc.AddTicks(1); break;
            case "duplicate":
                Assert.False(ModelDiscoverPolicy.MatchesTaskProfileInventory(target, [model, model]));
                Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model, model]));
                return;
        }
        Assert.False(ModelDiscoverPolicy.MatchesTaskProfileInventory(target, [model]));
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model]));
    }

    [Fact]
    public void Vision_without_its_projector_does_not_appear_ready_but_can_still_be_an_explicit_chat_choice()
    {
        var (entry, advice, model) = Fixture(DiscoverTask.Vision, ModelCapabilityIds.Vision);
        model.ProjectorFileName = null;
        advice.HasVisionProjector = false;
        advice.CapabilityIds.Add(ModelCapabilityIds.GeneralChat);
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry with { HasVisionProjector = false }, advice, [model]));
        Assert.True(ModelDiscoverPolicy.CanChooseSpecialistInChat(entry with { HasVisionProjector = false }, advice, [model]));
    }

    [Fact]
    public void Role_handoff_excludes_older_nonstandard_and_unbound_cards()
    {
        var (entry, advice, model) = Fixture(DiscoverTask.Coding, ModelCapabilityIds.Coding);
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry, null, [model]));
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry with { SourceKind = "discovered" }, advice, [model]));
        advice.ContentProfileId = ModelContentProfileIds.Uncensored;
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model]));
        advice.ContentProfileId = ModelContentProfileIds.Standard;
        advice.InstalledObservationWriteUtc = null;
        Assert.Null(ModelDiscoverPolicy.BindTaskProfile(entry, advice, [model]));
    }

    private static (DiscoverEntry, RecommendedModel, ManagedModelInfo) Fixture(DiscoverTask task, string capability, bool split = false)
    {
        string file = split ? "Local-Q4-00001-of-00002.gguf" : "Local-Q4.gguf";
        var stamp = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        string repo = "publisher/model";
        var model = new ManagedModelInfo
        {
            FileName = file, FilePath = "/fixture/models/" + file, SizeBytes = 48, LastWriteTimeUtc = stamp, RepoId = repo,
            ProjectorFileName = task == DiscoverTask.Vision ? "mmproj-model.gguf" : null,
            SplitSet = split ? new()
            {
                PartCount = 2, Complete = true, SetName = "Local-Q4",
                PartFileNames = [file, "Local-Q4-00002-of-00002.gguf"]
            } : null,
        };
        var advice = new RecommendedModel
        {
            Id = "local:" + file[..^5], HuggingFaceRepoId = repo, SourceKind = "installed", EstimatedSizeBytes = 48,
            InstalledObservationWriteUtc = stamp, SizeBasis = "exact_local_file",
            CapabilityIds = [capability], ContentProfileId = ModelContentProfileIds.Standard,
            HasVisionProjector = model.ProjectorFileName is not null,
        };
        var entry = new DiscoverEntry(advice.Id, "Local model", "", repo, task, true, 48, "Q4", "", 0,
            DiscoverFit.Unknown, null, false, true, false, HasVisionProjector: advice.HasVisionProjector,
            SourceKind: "installed", LocalFile: new(file, model.FilePath, 48, stamp));
        return (entry, advice, model);
    }
}
