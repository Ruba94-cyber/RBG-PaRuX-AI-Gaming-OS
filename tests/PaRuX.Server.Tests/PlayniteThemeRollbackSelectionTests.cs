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
