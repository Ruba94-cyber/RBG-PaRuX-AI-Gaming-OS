using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowAuthoringSnapshotTests
{
    private static WorkflowQueueIdentity Peer() =>
        new(new Uri("http://127.0.0.1:5250"), "fixture-owner", 40, 10, 20, "fixture-image", "fixture-bootstrap");

    [Fact]
    public void Ownership_follows_the_displayed_object_not_an_equal_looking_row()
    {
        var shown = new WorkflowDto { Id = "fixture-row", VersionNumber = 1 };
        var other = new WorkflowDto { Id = shown.Id, VersionNumber = shown.VersionNumber };
        var list = new[] { shown };
        var snapshot = new WorkflowAuthoringSnapshot(Peer(), list);
        list[0] = other;
        Assert.Same(shown, Assert.Single(snapshot.Rows));
        Assert.True(snapshot.Owns(shown));
        Assert.False(snapshot.Owns(other));
    }

    [Fact]
    public void An_incomplete_or_duplicate_history_cannot_replace_displayed_rows()
    {
        var row = new WorkflowDto { Id = "fixture-row" };
        Assert.Throws<InvalidDataException>(() => new WorkflowAuthoringSnapshot(Peer(), [row, new WorkflowDto { Id = row.Id }]));
        Assert.Throws<InvalidDataException>(() => new WorkflowAuthoringSnapshot(Peer(), [row, null!]));
        Assert.Throws<InvalidDataException>(() => new WorkflowAuthoringSnapshot(Peer(), [new WorkflowDto { Id = "" }]));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("endpoint")]
    [InlineData("process")]
    [InlineData("started")]
    [InlineData("owner")]
    public void Initial_start_must_establish_the_exact_bootstrap(string change)
    {
        var peer = Peer();
        var bootstrap = new ServerBootstrap
        {
            Endpoint = peer.Endpoint.AbsoluteUri, ProcessId = peer.ProcessId,
            StartedUtc = new DateTime(peer.BootstrapUtcTicks, DateTimeKind.Utc), Token = peer.OwnerToken
        };
        switch (change)
        {
            case "endpoint": bootstrap.Endpoint = "http://127.0.0.1:5251"; break;
            case "process": bootstrap.ProcessId++; break;
            case "started": bootstrap.StartedUtc = bootstrap.StartedUtc.AddTicks(1); break;
            case "owner": bootstrap.Token = "different-fixture"; break;
        }
        Assert.Equal(change == "same", WorkflowAuthoringSnapshot.MatchesBootstrap(peer, bootstrap));
        Assert.False(WorkflowAuthoringSnapshot.MatchesBootstrap(null, bootstrap));
    }

    [Fact]
    public void Editor_history_and_save_use_same_peer_without_legacy_fallback()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        string client = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "WorkflowClient.cs"));
        Assert.Contains("TryReadReviewedCoreIdentity() != history.Core", view);
        Assert.Contains("_workflowHistory = history;", view);
        Assert.Contains("!history.Owns(previous) || !history.Owns(copyFrom)", view);
        Assert.Contains("!history.Owns(restoreStepsFrom)", view);
        Assert.Contains("editorPeer = history.Core;", view);
        Assert.Contains("SaveAuthoringDraftAsync(editorPeer!, request, timeout.Token)", view);
        Assert.Contains("if (!OwnsSaveVisit() || !SameAuthoringCore())", view);
        Assert.Contains("if (refreshRequired) await RefreshAsync(editorPeer);", view);
        Assert.Contains("requiredPeer is null && _workflowHistory is null", view);
        int start = client.IndexOf("internal Task<WorkflowDto> SaveAuthoringDraftAsync", StringComparison.Ordinal);
        int end = client.IndexOf("public Task<WorkflowRunResult>", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string path = client[start..end];
        Assert.Contains("peer, HttpMethod.Post, AuthoringRoute", path);
        Assert.DoesNotContain("EnsureRunningAsync", path);
        Assert.DoesNotContain("CreateAsync(", path);
    }
}
