using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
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
}
