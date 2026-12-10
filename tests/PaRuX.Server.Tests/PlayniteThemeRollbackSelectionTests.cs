using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteThemeRollbackSelectionTests : IDisposable
{
    private const string Folder = "Aniki_ReMake_bb8728bd-ac83-4324-88b1-ee5c586527d1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-theme-selection-test-" + Guid.NewGuid().ToString("N"));
    private readonly PlayniteThemeStore _store;
    private readonly FakeEnvironment _environment = new();
    private readonly HttpClient _http = new(new NeverHttp());
    private readonly PlayniteThemeService _service;
    private string Config => Path.Combine(_root, "playnite", "fullscreenConfig.json");
    private string Theme => Path.Combine(_root, "playnite", "Themes", "Fullscreen", Folder);

    public PlayniteThemeRollbackSelectionTests()
    {
        Directory.CreateDirectory(Theme);
        File.WriteAllText(Path.Combine(Theme, "theme.yaml"), $"Id: {Folder}\nName: Aniki ReMake\nVersion: 1.0\nMode: Fullscreen\n");
        _store = new PlayniteThemeStore(Path.Combine(_root, "theme-state.json"));
        Assert.True(_store.Update(s =>
        {
            s.DataFolder = Path.GetDirectoryName(Config);
            s.ManagedDataFolder = s.DataFolder;
            s.ManagedFolderName = Folder;
        }));
        _service = new(_http, _environment, _store, () => throw new InvalidOperationException("Unexpected location discovery."),
            Path.Combine(_root, "work"), Path.Combine(_root, "backups"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"Theme\":\"Other\",\"Theme\":\"Ambiguous\"}")]
    [InlineData("{\"Theme\":\"\"}")]
    public void Unknown_fullscreen_selection_does_not_offer_or_execute_rollback(string? config)
    {
        if (config is not null) File.WriteAllText(Config, config);
        var status = _service.Detect();
        var result = _service.Rollback(true);

        Assert.True(status.Detected);
        Assert.False(status.CanRollback);
        Assert.DoesNotContain("rollback", status.Actions);
        Assert.False(result.Ok);
        Assert.True(File.Exists(Path.Combine(Theme, "theme.yaml")));
        Assert.Equal(Folder, _store.Get().ManagedFolderName);
        if (config is null) Assert.False(File.Exists(Config));
        else Assert.Equal(config, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Selection_that_becomes_active_or_unreadable_during_preflight_keeps_the_theme(bool active)
    {
        File.WriteAllText(Config, "{\"Theme\":\"OtherTheme\"}");
        _environment.BeforeProcessResult = call =>
        {
            if (call != 3) return;
            if (active) File.WriteAllText(Config, $"{{\"Theme\":\"{Folder}\"}}");
            else File.Delete(Config);
        };

        Assert.False(_service.Rollback(true).Ok);
        Assert.Equal(3, _environment.ProcessCalls);
        Assert.True(File.Exists(Path.Combine(Theme, "theme.yaml")));
        Assert.Equal(Folder, _store.Get().ManagedFolderName);
        if (active) Assert.Equal($"{{\"Theme\":\"{Folder}\"}}", File.ReadAllText(Config));
        else Assert.False(File.Exists(Config));
    }

    [Fact]
    public void Confirmed_other_active_selection_still_allows_owned_removal_without_editing_config()
    {
        const string config = "{\"Theme\":\"OtherTheme\", \"keep\": true}";
        File.WriteAllText(Config, config);
        Assert.True(_service.Detect().CanRollback);
        Assert.Equal("removed", _service.Rollback(true).Outcome);
        Assert.False(Directory.Exists(Theme));
        Assert.Null(_store.Get().ManagedFolderName);
        Assert.Equal(config, File.ReadAllText(Config));
    }

    private string Backup => Path.Combine(Path.GetDirectoryName(Theme)!, ".parux-backup-fixture");

    private void RecordBackup(string backup)
    {
        Assert.True(_store.Update(state => state.BackupFolder = backup));
        File.WriteAllText(Config, "{\"Theme\":\"OtherTheme\"}");
    }

    [Theory]
    [InlineData("missing-original")]
    [InlineData("outside-profile")]
    public void Replacement_without_its_exact_in_profile_original_never_offers_rollback(string scenario)
    {
        string root = scenario == "outside-profile" ? Path.Combine(_root, ".parux-backup-other") : Backup;
        Directory.CreateDirectory(scenario == "outside-profile" ? Path.Combine(root, Folder) : root);
        RecordBackup(root);
        var state = _service.Detect();
        Assert.True(state.RollbackBackupUnavailable);
        Assert.False(state.CanRollback);
        Assert.DoesNotContain("rollback", state.Actions);
        Assert.False(_service.Rollback(true).Ok);
        Assert.True(File.Exists(Path.Combine(Theme, "theme.yaml")));
        Assert.Equal(root, _store.Get().BackupFolder);
    }

    [Fact]
    public void The_verified_original_can_be_reinstated()
    {
        string original = Path.Combine(Backup, Folder);
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original, "owner.txt"), "original");
        RecordBackup(Backup);
        var state = _service.Detect();
        Assert.False(state.RollbackBackupUnavailable);
        Assert.True(state.CanRollback);
        Assert.Contains("rollback", state.Actions);

        Assert.Equal("rolled-back", _service.Rollback(true).Outcome);
        Assert.Equal("original", File.ReadAllText(Path.Combine(Theme, "owner.txt")));
        Assert.Null(_store.Get().BackupFolder);
    }

    [Fact]
    public void A_backup_that_disappears_after_preflight_cannot_turn_rollback_into_removal()
    {
        string original = Path.Combine(Backup, Folder);
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original, "owner.txt"), "original");
        string movedByOwner = Path.Combine(_root, "owner-held-original");
        RecordBackup(Backup);
        byte[] before = File.ReadAllBytes(Path.Combine(Theme, "theme.yaml"));
        _environment.BeforeProcessResult = call =>
        {
            if (call == 3) Directory.Move(original, movedByOwner);
        };

        var outcome = _service.Rollback(true);
        Assert.Equal(3, _environment.ProcessCalls);
        Assert.False(outcome.Ok);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Theme, "theme.yaml")));
        Assert.Equal(Backup, _store.Get().BackupFolder);
        Assert.Equal(Folder, _store.Get().ManagedFolderName);
        Assert.Equal("original", File.ReadAllText(Path.Combine(movedByOwner, "owner.txt")));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(Theme)!, ".parux-backup-removed-*"));
    }

    [LinuxSymlinkFixture]
    public void A_link_to_an_outside_original_cannot_supply_rollback_eligibility()
    {
        Directory.CreateDirectory(Backup);
        string unrelated = Path.Combine(_root, "owner-directory");
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(unrelated, "owner.txt"), "original");
        Directory.CreateSymbolicLink(Path.Combine(Backup, Folder), unrelated);
        RecordBackup(Backup);
        var state = _service.Detect();
        Assert.True(state.RollbackBackupUnavailable);
        Assert.False(state.CanRollback);
        Assert.False(_service.Rollback(true).Ok);
        Assert.Equal("original", File.ReadAllText(Path.Combine(unrelated, "owner.txt")));
        Assert.True(File.Exists(Path.Combine(Theme, "theme.yaml")));
    }

    private sealed class LinuxSymlinkFixtureAttribute : FactAttribute
    {
        public LinuxSymlinkFixtureAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "This fixture observes a Linux directory link; Windows reparse-point acceptance is separate.";
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class NeverHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected network attempt.");
    }

    private sealed class FakeEnvironment : IPlayniteEnvironment
    {
        public int ProcessCalls { get; private set; }
        public Action<int>? BeforeProcessResult { get; set; }
        public IReadOnlyList<PlayniteRunningProcess> RunningPlaynite()
        {
            BeforeProcessResult?.Invoke(++ProcessCalls);
            return [];
        }

        public string AppData => throw new InvalidOperationException("No machine data allowed.");
        public string LocalAppData => throw new InvalidOperationException("No machine data allowed.");
        public string ProgramFiles => throw new InvalidOperationException("No machine data allowed.");
        public IEnumerable<PlayniteUninstallEntry> UninstallEntries() => throw new InvalidOperationException("No registry allowed.");
        public bool FileExists(string path) => throw new InvalidOperationException("No machine inventory allowed.");
        public string? FileVersion(string path) => throw new InvalidOperationException("No machine inventory allowed.");
    }
}
