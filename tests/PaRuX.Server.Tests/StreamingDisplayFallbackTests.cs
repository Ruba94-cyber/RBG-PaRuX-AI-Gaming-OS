using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StreamingDisplayFallbackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-fallback-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "display-journal.json");

    public StreamingDisplayFallbackTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static StreamingDisplayCandidate C(string id, string? stable = null) => new(id, stable);

    // ---- Pure decision: ChooseTarget ----

    [Fact]
    public void ChooseTarget_RequestedConnected_ReturnsRequested()
    {
        var connected = new[] { C("DISPLAY1", "tvA"), C("DISPLAY2", "tvB") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected, C("DISPLAY2", "tvB"), new[] { C("DISPLAY1", "tvA") });
        Assert.Equal(StreamingTargetOutcome.Requested, d.Outcome);
        Assert.Equal("DISPLAY2", d.Chosen!.DisplayId);
    }

    [Fact]
    public void ChooseTarget_RequestedMissing_KnownConnected_UsesFirstKnownInOwnerOrder()
    {
        var connected = new[] { C("DISPLAY3", "tvC"), C("DISPLAY2", "tvB") };
        var known = new[] { C("DISPLAY9", "tvX"), C("DISPLAY2", "tvB"), C("DISPLAY3", "tvC") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected, C("DISPLAY1", "tvA"), known);
        Assert.Equal(StreamingTargetOutcome.Fallback, d.Outcome);
        Assert.Equal("DISPLAY2", d.Chosen!.DisplayId);
        Assert.Contains("not connected", d.Reason);
    }

    [Fact]
    public void ChooseTarget_NothingConnected_ReturnsNotConnectedWithReason()
    {
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(Array.Empty<StreamingDisplayCandidate>(), C("DISPLAY1", "tvA"),
            new[] { C("DISPLAY2", "tvB") });
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
        Assert.Null(d.Chosen);
        Assert.Contains("left unchanged", d.Reason);
    }

    [Fact]
    public void ChooseTarget_NeverPicksArbitraryMonitor_WhenRequestedStableIdIsMissing()
    {
        // The Windows name DISPLAY1 is now a different monitor (other stable id). Must not be taken for the requested TV.
        var connected = new[] { C("DISPLAY1", "otherMonitor") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected, C("DISPLAY1", "tvA"), Array.Empty<StreamingDisplayCandidate>());
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
    }

    [Fact]
    public void ChooseTarget_IdenticalTvNames_PrefersStableIdMatch()
    {
        // Two identical TV models: same Windows-facing name, distinguished only by stable id.
        var connected = new[] { C("Samsung TV", "tvA"), C("Samsung TV", "tvB") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected, C("Samsung TV", "tvB"), Array.Empty<StreamingDisplayCandidate>());
        Assert.Equal(StreamingTargetOutcome.Requested, d.Outcome);
        Assert.Equal("tvB", d.Chosen!.StableId);
    }

    [Fact]
    public void ChooseTarget_KnownFallbackMatchedByStableId_NotByReusedName()
    {
        var connected = new[] { C("DISPLAY2", "tvOther") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected, C("DISPLAY1", "tvA"), new[] { C("DISPLAY2", "tvB") });
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
    }

    [Fact]
    public void FromTopology_UnsupportedSnapshot_YieldsNoCandidates()
    {
        var snap = new GamingDisplaySnapshotDto(false, "unavailable", Array.Empty<GamingDisplayModeDto>());
        Assert.Empty(StreamingModeService.FromTopology(snap));
    }

    // ---- Service-level: fallback and refusal before change ----

    private sealed class FakeHost : IStreamingHost
    {
        public readonly List<string> Log = new();
        public SunshineProbe ProbeSunshine() => new(true, false);
        public Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct) { Log.Add("start"); return Task.FromResult(new OwnedProcessHandle(1, DateTime.UtcNow)); }
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle h, CancellationToken ct) { Log.Add("stop"); return Task.FromResult(true); }
    }

    private sealed class FakeDisplay : IStreamingDisplayController
    {
        public readonly Dictionary<string, string> Values = new() { ["DISPLAY1|Hdr"] = "off", ["DISPLAY2|Hdr"] = "off", ["DISPLAY1|Resolution"] = "1920x1080", ["DISPLAY2|Resolution"] = "1920x1080" };
        public bool FailApply;
        public string? Read(string id, DisplayChangeKind k) => Values.TryGetValue(id + "|" + k, out string? v) ? v : null;
        public bool Apply(string id, DisplayChangeKind k, string v)
        {
            if (FailApply) return false;
            Values[id + "|" + k] = v; return true;
        }
        public RestoreOutcome Restore(DisplayJournalEntry e) { Values[e.DisplayId + "|" + e.Kind] = e.PreviousValue; return RestoreOutcome.Restored; }
    }

    private (StreamingModeService svc, FakeHost host, FakeDisplay disp, DisplayChangeJournal journal) Make(
        Func<IReadOnlyList<StreamingDisplayCandidate>>? probe)
    {
        var host = new FakeHost(); var disp = new FakeDisplay(); var journal = new DisplayChangeJournal(JournalPath);
        return (new StreamingModeService(host, disp, journal, TimeSpan.FromMilliseconds(500), probe), host, disp, journal);
    }

    private static StreamingStartRequest Req(StreamingDisplayTarget? display, IReadOnlyList<StreamingDisplayCandidate>? known = null) =>
        new(true, display, true, known);

    [Fact]
    public async Task Start_RequestedNotConnected_NoKnownFallback_LeavesDisplayUnchanged_AndDoesNotStartSunshine()
    {
        var (svc, host, disp, journal) = Make(() => new[] { C("DISPLAY2", "tvB") });
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Hdr, "on", "tvA");
        StreamingStatus s = await svc.StartAsync(Req(target), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Contains("left unchanged", s.Message);
        Assert.Equal("off", disp.Values["DISPLAY1|Hdr"]);
        Assert.Equal("off", disp.Values["DISPLAY2|Hdr"]);
        Assert.Empty(journal.Pending());
        Assert.Empty(host.Log);
    }

    [Fact]
    public async Task Start_RequestedNotConnected_KnownConnected_ChangesOnlyFallbackDisplay()
    {
        var (svc, _, disp, journal) = Make(() => new[] { C("DISPLAY2", "tvB") });
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Resolution, "3840x2160", "tvA");
        StreamingStatus s = await svc.StartAsync(Req(target, new[] { C("DISPLAY2", "tvB") }), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.Equal("1920x1080", disp.Values["DISPLAY1|Resolution"]);
        Assert.Equal("3840x2160", disp.Values["DISPLAY2|Resolution"]);
        Assert.Equal("DISPLAY2", journal.Pending()[0].DisplayId);
        Assert.Equal("tvB", journal.Pending()[0].StableId);
        Assert.Contains(s.Steps, x => x.Name == "display-target" && x.Detail.Contains("known display 'DISPLAY2'"));
    }

    [Fact]
    public async Task Hdr_never_changes_fallback_monitor_even_if_known()
    {
        var (svc, host, disp, journal) = Make(() => new[] { C("DISPLAY2", "tvB") });
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Hdr, "on", "tvA");
        var result = await svc.StartAsync(Req(target, new[] { C("DISPLAY2", "tvB") }), default);
        Assert.Equal(StreamingState.Failed, result.State);
        Assert.Empty(host.Log);
        Assert.Empty(journal.Pending());
        Assert.Equal("off", disp.Values["DISPLAY2|Hdr"]);
    }

    [Fact]
    public async Task Start_UnsupportedMode_IsRefusedByDisplaySeam_WithNoChangeAndNoPendingJournal()
    {
        var (svc, _, disp, journal) = Make(() => new[] { C("DISPLAY1", "tvA") });
        disp.FailApply = true;
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Resolution, "9999x9999", "tvA");
        StreamingStatus s = await svc.StartAsync(Req(target), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Equal("off", disp.Values["DISPLAY1|Hdr"]);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Start_WithoutTopologyProbe_NameOnlyCheck_StillChangesConnectedRequestedDisplay()
    {
        var (svc, _, disp, _) = Make(null);
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Hdr, "on");
        StreamingStatus s = await svc.StartAsync(Req(target), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.Equal("on", disp.Values["DISPLAY1|Hdr"]);
    }

    [Fact]
    public async Task Start_UnsupportedTopologyProbe_FallsBackToNameOnlyCheck_InsteadOfRefusing()
    {
        var (svc, _, disp, _) = Make(() => Array.Empty<StreamingDisplayCandidate>());
        var target = new StreamingDisplayTarget("DISPLAY1", DisplayChangeKind.Hdr, "on");
        StreamingStatus s = await svc.StartAsync(Req(target), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.Equal("on", disp.Values["DISPLAY1|Hdr"]);
    }

    [Fact]
    public void ChooseTarget_KnownEntryWithoutStableId_IsNotUsedOnAVerifiedTopology()
    {
        var connected = new[] { new StreamingDisplayCandidate("DISPLAY2", "otherMonitor") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected,
            new StreamingDisplayCandidate("DISPLAY1", "tvA"), new[] { new StreamingDisplayCandidate("DISPLAY2") });
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
    }

    [Fact]
    public void ChooseTarget_RequestedStableId_RefusesReusedNameAndBareFallback_WhenTopologyHasNoIdentities()
    {
        var connected = new[] { C("DISPLAY1"), C("DISPLAY2") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected,
            C("DISPLAY1", "tvA"), new[] { C("DISPLAY2") });
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
        Assert.Null(d.Chosen);
    }

    [Fact]
    public void ChooseTarget_DuplicateStableId_IsNotAnIdentifiedMonitor()
    {
        var connected = new[] { C("DISPLAY1", "tvA"), C("DISPLAY2", "tvA") };
        StreamingTargetDecision d = StreamingModeService.ChooseTarget(connected,
            C("DISPLAY1", "tvA"), Array.Empty<StreamingDisplayCandidate>());
        Assert.Equal(StreamingTargetOutcome.NotConnected, d.Outcome);
    }

    [Fact]
    public void FromTopology_PartialSnapshotCannotAuthorizeKnownDisplay()
    {
        var snap = new GamingDisplaySnapshotDto(true, "partial", new[]
        {
            new GamingDisplayModeDto("DISPLAY1", true, 0, 0, 1920, 1080, 60) { StableId = "tvA" }
        }) { InventoryIncomplete = true };
        Assert.Empty(StreamingModeService.FromTopology(snap));
    }

    [Theory]
    [InlineData(true, "Resolution", "3840x2160", "1920x1080")]
    [InlineData(false, "Resolution", "3840x2160", "1920x1080")]
    [InlineData(true, "RefreshRate", "120", "60")]
    [InlineData(false, "RefreshRate", "120", "60")]
    public async Task Start_DoesNotChangeReusedAliasWhenOwnerChoseStableTv(
        bool nameOnlySnapshot, string kindName, string target, string current)
    {
        DisplayChangeKind kind = Enum.Parse<DisplayChangeKind>(kindName);
        Func<IReadOnlyList<StreamingDisplayCandidate>>? probe =
            nameOnlySnapshot ? () => new[] { C("DISPLAY1") } : null;
        var (svc, host, disp, journal) = Make(probe);
        string key = "DISPLAY1|" + kind;
        disp.Values[key] = current;

        StreamingStatus status = await svc.StartAsync(Req(new("DISPLAY1", kind, target, "tvA"),
            new[] { C("DISPLAY2") }), default);

        Assert.Equal(StreamingState.Failed, status.State);
        Assert.Empty(host.Log);
        Assert.Empty(journal.Pending());
        Assert.Equal(current, disp.Values[key]);
    }

    [Fact]
    public async Task Start_ExplicitNameOnlyResolutionStillUsesThatAliasAndRestoresIt()
    {
        var (svc, _, disp, journal) = Make(null);
        StreamingStatus status = await svc.StartAsync(Req(new("DISPLAY1", DisplayChangeKind.Resolution, "3840x2160")), default);
        Assert.Equal(StreamingState.Active, status.State);
        DisplayJournalEntry entry = Assert.Single(journal.Pending());
        Assert.Equal("DISPLAY1", entry.DisplayId);
        Assert.Null(entry.StableId);
        Assert.Equal("3840x2160", disp.Values["DISPLAY1|Resolution"]);

        Assert.Equal(StreamingState.Idle, (await svc.StopAsync()).State);
        Assert.Empty(journal.Pending());
        Assert.Equal("1920x1080", disp.Values["DISPLAY1|Resolution"]);
    }

    [Fact]
    public void Api_known_displays_are_bounded_trimmed_and_invalid_entries_dropped()
    {
        var known = new List<StreamingKnownDisplayRequest> { new(" DISPLAY2 ", " tvB "), new(null, "x"), new("", null), new(new string('a', 65), null) };
        known.AddRange(Enumerable.Range(3, 10).Select(i => new StreamingKnownDisplayRequest("DISPLAY" + i, null)));
        IReadOnlyList<StreamingDisplayCandidate> parsed = StreamingEndpoints.ParseKnown(known);
        Assert.Equal(8, parsed.Count);
        Assert.Equal(new StreamingDisplayCandidate("DISPLAY2", "tvB"), parsed[0]);
        Assert.Empty(StreamingEndpoints.ParseKnown(null));
        Assert.True(StreamingEndpoints.TryParseDisplay(new StreamingDisplayRequest("DISPLAY1", "RefreshRate", "120", " tvA "), out StreamingDisplayTarget? t, out _));
        Assert.Equal("tvA", t!.StableId);
    }

    [Fact]
    public async Task Start_WithoutTopologyProbe_MissingName_DoesNotFallBack()
    {
        var (svc, _, disp, _) = Make(null);
        var target = new StreamingDisplayTarget("DISPLAY7", DisplayChangeKind.Hdr, "on");
        StreamingStatus s = await svc.StartAsync(Req(target, new[] { C("DISPLAY1") }), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Equal("off", disp.Values["DISPLAY1|Hdr"]);
    }
}
