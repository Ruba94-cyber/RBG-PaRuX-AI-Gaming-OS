using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextProfileWriteFenceTests
{
    [Fact]
    public void Restored_marker_cannot_revive_a_request_admitted_before_a_Core_lane_write()
    {
        var gate = new TextProfileWriteFence();
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "STANDARD");
            var first = gate.Observe();
            Assert.True(gate.IsCurrent(first));
            gate.WriteMarker(file, "UNCENSORED", () => File.WriteAllText(file, "UNCENSORED"));
            gate.WriteMarker(file, "STANDARD", () => File.WriteAllText(file, "STANDARD"));
            Assert.Equal(TextProfileWriteFence.TextLane.Standard, TextProfileWriteFence.ReadTextLane(file));
            Assert.False(gate.IsCurrent(first));
            Assert.True(gate.IsCurrent(gate.Observe()));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void No_current_observation_can_be_minted_while_the_Core_write_is_in_progress()
    {
        var gate = new TextProfileWriteFence();
        var first = gate.Observe();
        gate.WriteMarker("unused-by-alternate", "UNCENSORED", () =>
        {
            Assert.Null(gate.Observe());
            Assert.False(gate.IsCurrent(first));
            Assert.False(gate.IsCurrent(null));
        });
        Assert.False(gate.IsCurrent(first));
        Assert.True(gate.IsCurrent(gate.Observe()));
    }

    [Fact]
    public void A_failed_Core_write_cannot_revalidate_the_previous_observation()
    {
        var gate = new TextProfileWriteFence();
        var first = gate.Observe();
        Assert.Throws<IOException>(() => gate.WriteMarker("unused-by-alternate", "UNCENSORED", () => throw new IOException()));
        Assert.False(gate.IsCurrent(first));
        Assert.True(gate.IsCurrent(gate.Observe()));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("STANDARD", true)]
    [InlineData("UNCENSORED", false)]
    [InlineData("bad marker", false)]
    public void Core_standard_load_preserves_only_an_existing_semantic_standard_lane(string? marker, bool retain)
    {
        var gate = new TextProfileWriteFence();
        var first = gate.Observe();
        string file = Path.GetTempFileName();
        try
        {
            if (marker is null) File.Delete(file); else File.WriteAllText(file, marker);
            gate.WriteMarker(file, "STANDARD", () =>
            {
                Assert.False(gate.IsCurrent(first));
                File.WriteAllText(file, "STANDARD");
            });
            Assert.Equal(retain, gate.IsCurrent(first));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Standard_materialization_must_create_a_provable_marker()
    {
        var gate = new TextProfileWriteFence();
        var first = gate.Observe();
        string file = Path.GetTempFileName();
        File.Delete(file);
        gate.WriteMarker(file, "STANDARD", () => { });
        Assert.False(gate.IsCurrent(first));
    }

    [Fact]
    public void Exact_production_writer_and_both_comic_worker_paths_use_the_same_fence()
    {
        const string endpointPath = "src/PaRuX.Server/ComicStoryDraftEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, endpointPath))) root = root.Parent;
        Assert.NotNull(root);
        string endpoint = File.ReadAllText(Path.Combine(root.FullName, endpointPath));
        string manager = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/LocalAiProcessManager.cs"));
        Assert.Contains("TextProfileWrites.WriteMarker(path, lane, () => WriteState(path, lane))", manager);
        Assert.Contains("var laneWrites = LocalAiProcessManager.TextProfileWrites;", endpoint);
        Assert.Contains("var lane = laneWrites.Observe();", endpoint);
        Assert.Contains("ReviewedIsCurrent() => laneWrites.IsCurrent(lane)", endpoint);
        Assert.Contains("AutomaticIsCurrent() => laneWrites.IsCurrent(lane)", endpoint);
        Assert.Contains("if (!ReviewedIsCurrent()) return Refuse(ComicRoutingRefusal.RoutingChanged);", endpoint);
        Assert.Contains("if (!AutomaticIsCurrent()) return Refuse(ComicRoutingRefusal.RoutingChanged);", endpoint);
    }
}
