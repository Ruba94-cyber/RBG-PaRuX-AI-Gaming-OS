using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalImageJudgeEndpointTests(ApiSecurityTests.PaRuXFactory factory)
    : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    private const string Status = "/api/v2/media/engines/diffusers";
    private const string InstallPath = Status + "/install";
    private const string Validate = InstallPath + "?localJudgeOnly=true";

    [Fact]
    public async Task Local_only_validation_is_owner_only_and_cannot_create_a_missing_installation()
    {
        string rendererPath = Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "media-diffusers-zimage");
        Assert.False(Directory.Exists(rendererPath));
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage denied = await anonymous.PostAsync(Validate, null);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.False(WebSessionEndpointPolicy.IsAllowed("POST", new Microsoft.AspNetCore.Http.PathString(InstallPath)));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", InstallPath));

        using HttpClient desktop = factory.CreateClient();
        desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        using HttpResponseMessage refused = await desktop.PostAsync(Validate, null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.False(Directory.Exists(rendererPath));
        var state = await desktop.GetFromJsonAsync<ManagedMediaEngineStatus>(Status);
        Assert.NotNull(state);
        Assert.False(state.Ready);
        Assert.Equal("local_snapshot_unavailable", state.SemanticJudgeStatusCode);
        Assert.False(Directory.Exists(rendererPath));
    }

    [Fact]
    public async Task Renderer_setup_with_no_local_snapshot_refuses_before_creating_a_runtime()
    {
        string rendererPath = Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "media-diffusers-zimage");
        Assert.False(Directory.Exists(rendererPath));
        using HttpClient desktop = factory.CreateClient();
        desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        using HttpResponseMessage response = await desktop.PostAsync(InstallPath, null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("publisher_hash_missing", await response.Content.ReadAsStringAsync());
        var state = await desktop.GetFromJsonAsync<ManagedMediaEngineStatus>(Status);
        Assert.NotNull(state);
        Assert.False(state.Ready);
        Assert.Equal("publisher_hash_missing", state.StatusCode);
        Assert.False(Directory.Exists(rendererPath));
    }

    [LinuxOwnedMediaFact]
    public async Task Renderer_setup_with_a_local_layout_and_internet_off_never_creates_dependencies()
    {
        using var settingsRoot = new TempSettingsDirectory();
        using var offlineCore = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<InternetSettingsService>();
            services.AddSingleton(new InternetSettingsService(settingsRoot.Path));
        }));
        var directory = Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "media-diffusers-zimage");
        Assert.False(Directory.Exists(directory));
        try
        {
            // Linux sparse files provide only layout, never valid model bytes.
            // If setup incorrectly tries to verify them first it will refuse with a different reason.
            foreach (PinnedLocalMediaSnapshot.Entry entry in DiffusersZImageLocalSnapshot.Entries)
            {
                string file = Path.Combine(directory, "model", entry.FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var stream = new FileStream(file, FileMode.CreateNew);
                stream.SetLength(entry.Bytes);
            }
            using HttpClient desktop = offlineCore.CreateClient();
            desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", offlineCore.Services.GetRequiredService<ServerState>().Token);
            using HttpResponseMessage response = await desktop.PostAsync(InstallPath, null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("internet_off", await response.Content.ReadAsStringAsync());
            var state = await desktop.GetFromJsonAsync<ManagedMediaEngineStatus>(Status);
            Assert.NotNull(state);
            Assert.True(state.ModelInstalled);
            Assert.Equal("internet_off", state.StatusCode);
            Assert.False(Directory.Exists(Path.Combine(directory, "venv")));
            Assert.False(Directory.Exists(Path.Combine(directory, "semantic-judge")));
            Assert.False(File.Exists(Path.Combine(directory, "last-install-error.txt")));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
    [Fact]
    public async Task Corrupt_media_readiness_records_never_break_the_status_routes()
    {
        string renderer = Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "media-diffusers-zimage");
        Assert.False(Directory.Exists(renderer));
        try
        {
            string judge = Path.Combine(renderer, "semantic-judge");
            Directory.CreateDirectory(judge);
            await File.WriteAllTextAsync(Path.Combine(renderer, "ready.json"), "[]");
            await File.WriteAllTextAsync(Path.Combine(judge, "ready.json"), "{\"judgeVersion\":3}");
            using HttpClient desktop = factory.CreateClient();
            desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
            var engine = await desktop.GetFromJsonAsync<ManagedMediaEngineStatus>(Status);
            Assert.NotNull(engine);
            Assert.False(engine.Ready);
            Assert.Equal("publisher_hash_missing", engine.StatusCode);
            var judgeStatus = await desktop.GetFromJsonAsync<ManagedClipJudgeStatus>("/api/v2/media/engine-race/judge");
            Assert.NotNull(judgeStatus);
            Assert.False(judgeStatus.Ready);
            Assert.Equal("local_snapshot_unavailable", judgeStatus.StatusCode);
        }
        finally
        {
            if (Directory.Exists(renderer)) Directory.Delete(renderer, recursive: true);
        }
    }

    private sealed class TempSettingsDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("offline-diffusers-settings-fixture-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
