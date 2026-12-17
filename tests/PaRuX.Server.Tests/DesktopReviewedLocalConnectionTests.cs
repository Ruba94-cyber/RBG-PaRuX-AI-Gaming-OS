using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DesktopReviewedLocalConnectionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("v0:absent:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("v1:absent:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1:absent:00000000000000000000000000000000")]
    [InlineData("v1:present:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa,v1:absent:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("v1:present:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ")]
    public void Missing_old_Core_capability_and_ambiguous_preconditions_are_not_approval(string? wire)
    {
        Assert.False(LocalSourceConnectPrecondition.TryRead(wire, out _));
    }

    [Fact]
    public void Exact_present_and_paused_revisions_allow_only_the_current_source()
    {
        using var fixture = new Fixture();
        var first = fixture.Read();
        Assert.True(first.RequiresAbsence);
        var connected = Assert.IsType<DesktopIntegrationStatus>(fixture.Connect(first, "alpha"));
        Assert.Equal(Fixture.FakePath("alpha"), connected.ConnectedPath);
        var present = fixture.Read();
        Assert.Equal(connected.SelectionRevision, present.Revision);
        Assert.Equal(present.Encode(), connected.ReviewedConnectPrecondition);
        Assert.False(present.RequiresAbsence);
        var paused = fixture.Core.SetReadsPaused(Fixture.First, present.Revision, true);
        var afterPause = fixture.Read();
        Assert.Equal(paused!.SelectionRevision, afterPause.Revision);
        Assert.NotEqual(present, afterPause);
        Assert.Null(fixture.Connect(present, "stale", (_, _) => throw new InvalidOperationException("No path probe permitted")));
        var replacement = Assert.IsType<DesktopIntegrationStatus>(fixture.Connect(afterPause, "beta"));
        Assert.False(replacement.ReadsPaused);
        Assert.Equal(Fixture.FakePath("beta"), replacement.ConnectedPath);
    }

    [Fact]
    public void Successful_unrelated_write_does_not_retire_this_sources_absence_but_own_ABA_does()
    {
        using var fixture = new Fixture();
        var absent = fixture.Read();
        Assert.NotNull(fixture.Connect(fixture.Read(Fixture.Second), "unrelated", id: Fixture.Second));
        Assert.Equal(absent, fixture.Read());
        Assert.NotNull(fixture.Connect(absent, "owned"));
        fixture.Core.Disconnect(Fixture.First);
        var newAbsent = fixture.Read();
        Assert.True(newAbsent.RequiresAbsence);
        Assert.NotEqual(absent.Revision, newAbsent.Revision);
        byte[] previous = fixture.Bytes();
        Assert.Null(fixture.Connect(absent, "old", (_, _) => throw new InvalidOperationException("No path probe permitted")));
        Assert.Equal(previous, fixture.Bytes());
        Assert.NotNull(fixture.Connect(newAbsent, "current"));
    }

    [Fact]
    public async Task Competing_same_source_selection_retires_the_earlier_awaiting_explicit_path()
    {
        using var fixture = new Fixture();
        var absent = fixture.Read();
        using var inValidation = new ManualResetEventSlim();
        using var restore = new ManualResetEventSlim();
        Task<DesktopIntegrationStatus?> old = Task.Run(() => fixture.Connect(absent, "old", (_, path) =>
        {
            inValidation.Set();
            if (!restore.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            return path;
        }));
        try
        {
            Assert.True(inValidation.Wait(TimeSpan.FromSeconds(8)));
            Assert.NotNull(fixture.Connect(absent, "winner"));
            fixture.Core.Disconnect(Fixture.First);
        }
        finally { restore.Set(); }

        Assert.Null(await old);
        Assert.True(fixture.Read().RequiresAbsence);
    }

    [Fact]
    public void Failed_store_commit_does_not_report_success_or_replace_the_prior_review()
    {
        using var fixture = new Fixture();
        var before = fixture.Read();
        Directory.CreateDirectory(fixture.StatePath);
        Assert.True(Record.Exception(() => fixture.Connect(before, "blocked")) is IOException or UnauthorizedAccessException);
        Assert.Equal(before, fixture.Read());
        Directory.Delete(fixture.StatePath);
        Assert.NotNull(fixture.Connect(before, "after-known-refusal"));
    }

    [Fact]
    public void Restart_does_not_inherit_an_old_absence_or_existing_revision()
    {
        using var fixture = new Fixture();
        var originalAbsent = fixture.Read(Fixture.Second);
        Assert.NotNull(fixture.Connect(fixture.Read(), "owned"));
        var present = fixture.Read();
        var restarted = new DesktopIntegrationService(Path.GetDirectoryName(fixture.StatePath)!);
        Assert.Null(restarted.ConnectReviewedSelection(Fixture.Second, Fixture.FakePath("stale-absent"), originalAbsent,
            (_, _) => throw new InvalidOperationException("No path probe permitted")));
        Assert.Null(restarted.ConnectReviewedSelection(Fixture.First, Fixture.FakePath("stale-present"), present,
            (_, _) => throw new InvalidOperationException("No path probe permitted")));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("not valid")]
    [InlineData("{\"obsidian\":null}")]
    [InlineData("{\"obsidian\":{\"path\":\"relative\"}}")]
    [InlineData("{\"obsidian\":{},\"Obsidian\":{}}")]
    [InlineData("{\"obsidian\":{\"path\":\"/temporary\",\"PATH\":\"/shadow\"}}")]
    [InlineData("{\"obsidian\":{\"path\":\"/temporary\",\"unknown\":1}}")]
    public void Malformed_settings_are_not_positive_absence_or_modified(string malformed)
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.StatePath, malformed);
        byte[] original = fixture.Bytes();
        var status = fixture.Status();
        Assert.Null(status.ReviewedConnectPrecondition);
        Assert.Null(fixture.Connect(new(true, Guid.NewGuid()), "candidate",
            (_, _) => throw new InvalidOperationException("No path probe permitted")));
        Assert.Equal(original, fixture.Bytes());
    }

    private sealed class Fixture : IDisposable
    {
        internal const string First = "obsidian";
        internal const string Second = "thunderbird";
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-reviewed-local-source-");
        internal DesktopIntegrationService Core { get; }
        internal string StatePath => Path.Combine(_root.FullName, "desktop-integrations.json");
        internal Fixture() => Core = new(_root.FullName);
        internal DesktopIntegrationStatus Status(string id = First) => Core.GetStatusesWithDetection(_ => null).Single(row => row.Id == id);
        internal LocalSourceConnectPrecondition Read(string id = First)
        {
            Assert.True(LocalSourceConnectPrecondition.TryRead(Status(id).ReviewedConnectPrecondition, out var exact));
            return exact;
        }
        internal DesktopIntegrationStatus? Connect(LocalSourceConnectPrecondition expected, string leaf,
            Func<DesktopSourceDefinition, string, string>? validate = null, string id = First) =>
            Core.ConnectReviewedSelection(id, FakePath(leaf), expected, validate ?? ((_, path) => path));
        internal byte[] Bytes() => File.ReadAllBytes(StatePath);
        internal static string FakePath(string leaf) => Path.GetFullPath("synthetic-local-connection-" + leaf);
        public void Dispose() => _root.Delete(recursive: true);
    }
}
