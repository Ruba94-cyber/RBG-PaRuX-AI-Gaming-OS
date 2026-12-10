using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSavedVersionComparisonTests
{
    private const string Prior = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Next = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void Reports_exact_changed_fields_by_position_and_no_goal_text()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        newer.Name = "New name";
        newer.Steps[2].Goal = "Do not render this full saved goal";
        newer.Steps[2].Role = "review";
        newer.Steps[2].DependsOnStepIndexes = [1, 0];
        newer.Steps.Add(new() { Goal = "New final step" });
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: false));
        Assert.Contains("Workflow name changed.", diff);
        Assert.Contains("Step 3: goal, role, dependency positions or order", diff);
        Assert.Contains("Step 4: Only in the newer version", diff);
        Assert.DoesNotContain("Do not render", diff);
        Assert.DoesNotContain("Step 1:", diff);
        Assert.Equal(new[] { 1, 0 }, newer.Steps[2].DependsOnStepIndexes);
    }

    [Fact]
    public void Can_report_shorter_and_unchanged_versions_in_italian()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        Assert.Contains("Nessun campo dei passaggi", WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: true));
        newer.Steps.RemoveAt(2);
        Assert.Contains("Passaggio 3: Solo nella versione precedente",
            WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: true));
    }

    [Fact]
    public void Refuses_unrelated_or_corrupt_saved_versions()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, Snapshot(new string('c', 32), null, 1), false));
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, Snapshot(Prior, null, 2), false));
        newer.Steps[2].DependsOnStepIndexes = [0, 0];
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, previous, false));
    }

    private static WorkflowDto Snapshot(string id, string? parent, int version) => new()
    {
        Id = id, PreviousVersionId = parent, VersionNumber = version, Name = "Example",
        Steps = [new() { Goal = "First" }, new() { Goal = "Second" }, new() { Goal = "Third", DependsOnStepIndexes = [0, 1] }]
    };
}
