using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppConnectorDiscoveryTests : IDisposable
{
    private const string Route = "/api/v2/connectors";
    private readonly string _root = Directory.CreateTempSubdirectory("parux-connector-discovery-").FullName;

    [Fact]
    public async Task Owner_discovers_only_registered_local_capabilities_and_no_saved_path_or_source_content()
    {
        using var root = new ApiSecurityTests.PaRuXFactory();
        string state = Path.Combine(_root, "state");
        var sources = new DesktopIntegrationService(state);
        using var app = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<DesktopIntegrationService>();
            services.AddSingleton(sources);
        }));
        using HttpClient client = DesktopClient(app);

        var legacy = await client.GetFromJsonAsync<List<DesktopIntegrationStatus>>("/api/v1/desktop/integrations");
        Assert.Contains(legacy!, source => source.Id == "notes-folder");
        AppConnectorDiscoveryResponse before = await Discover(client);
        Assert.Equal(1, before.SchemaVersion);
        Assert.False(before.DiscoveryRequiresOnline);
        Assert.Equal(DesktopIntegrationCatalog.All.Select(s => s.Id), before.Connectors.Select(s => s.Id));
        Assert.All(before.Connectors, source => Assert.Equal(AppConnectorSelection.RequiresLocalSelection, source.Selection));
        Assert.False(File.Exists(Path.Combine(state, "desktop-integrations.json")));

        string sourcePath = Directory.CreateDirectory(Path.Combine(_root, "private-directory-marker")).FullName;
        File.WriteAllText(Path.Combine(sourcePath, "data.txt"), "PRIVATE_SYNTHETIC_CONTENT");
        using var connect = await client.PostAsJsonAsync("/api/v1/desktop/integrations/notes-folder/connect",
            new ConnectDesktopIntegrationRequest { Path = sourcePath });
        connect.EnsureSuccessStatusCode();

        var preview = await client.GetFromJsonAsync<List<DesktopIntegrationItem>>("/api/v1/desktop/integrations/notes-folder/preview");
        Assert.Contains(preview!, item => item.Excerpt.Contains("PRIVATE_SYNTHETIC_CONTENT", StringComparison.Ordinal));
        Directory.Delete(sourcePath, recursive: true); // A saved choice no longer proves a usable source.
        string store = Path.Combine(state, "desktop-integrations.json");
        byte[] originalState = File.ReadAllBytes(store);

        using HttpResponseMessage response = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        string payload = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-directory-marker", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SYNTHETIC_CONTENT", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("connectedPath", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lastError", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("account", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalState, File.ReadAllBytes(store));

        AppConnectorDiscoveryResponse after = JsonSerializer.Deserialize<AppConnectorDiscoveryResponse>(payload,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.All(after.Connectors, source =>
        {
            Assert.Equal(1, source.Version);
            Assert.Equal(AppConnectorTransport.LocalFiles, source.Transport);
            Assert.Equal(AppConnectorAuthorization.DesktopOwnerAndExplicitSourceSelection, source.SelectionAuthorization);
            Assert.Equal(AppConnectorOfflineScope.RequiresAvailableLocalFiles, source.OfflineScope);
            Assert.Equal(new[] { AppConnectorCapability.ReadOnlyPreview }, source.Capabilities);
            Assert.Equal(source.Id == "notes-folder" ? AppConnectorSelection.SelectionSavedUnverified : AppConnectorSelection.RequiresLocalSelection,
                source.Selection);
        });
        Assert.Equal(AppConnectorResourceKind.Documents,
            Assert.Single(after.Connectors, source => source.Id == "onedrive-documents").ResourceKind);

        using var disconnect = await client.DeleteAsync("/api/v1/desktop/integrations/notes-folder");
        disconnect.EnsureSuccessStatusCode();
        Assert.All((await Discover(client)).Connectors,
            source => Assert.Equal(AppConnectorSelection.RequiresLocalSelection, source.Selection));
    }

    [Fact]
    public async Task An_anonymous_request_and_a_signed_in_browser_are_refused()
    {
        const string passphrase = "fixture local browser passphrase";
        using var root = new ApiSecurityTests.PaRuXFactory();
        var web = new WebAccessService(Path.Combine(_root, "browser.json"));
        web.SetPassphrase(passphrase);
        web.SetEnabled(true);
        using var app = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<WebAccessService>();
            services.AddSingleton(web);
        }));
        using HttpClient browser = app.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        using HttpResponseMessage anonymous = await browser.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using HttpResponseMessage signIn = await browser.PostAsJsonAsync("/api/v1/web/session", new WebSessionRequest { Passphrase = passphrase });
        signIn.EnsureSuccessStatusCode();
        string cookie = Assert.Single(signIn.Headers.GetValues("Set-Cookie")).Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, Route);
        request.Headers.Add("Cookie", cookie);
        using HttpResponseMessage denied = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task A_valid_paired_LAN_principal_cannot_read_the_desktop_catalog()
    {
        const string host = "parux-fixture.example";
        const string lan = "192.168.77.1";
        IPAddress device = IPAddress.Parse("192.168.77.2");
        string config = Path.Combine(_root, "remote.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            enabled = true, address = lan, port = 55100, certificateAddress = lan, devices = Array.Empty<object>()
        }));
        var remote = new RemoteAccessService(config, () => DateTime.UtcNow, address => address == lan, () => "fixture");
        var paired = remote.CompletePairing(new PairingCompleteRequest
        {
            Code = remote.StartPairing().Code,
            DeviceName = "Synthetic paired client"
        }, device);
        using var root = new ApiSecurityTests.PaRuXFactory();
        using var app = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<RemoteAccessService>();
            services.AddSingleton(remote);
            services.RemoveAll<PrincipalRoleStore>();
            services.AddSingleton(new PrincipalRoleStore(Path.Combine(_root, "roles.json")));
            services.RemoveAll<HostHeaderPolicy>();
            services.AddSingleton(new HostHeaderPolicy(() => new[] { host }, () => new[] { IPAddress.Parse(lan) }, () => DateTime.UtcNow));
            services.AddSingleton<IStartupFilter>(new LanAddressFilter(device));
        }));
        using HttpClient client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://" + host) });
        client.DefaultRequestHeaders.Add(PaRuXHeaders.DeviceToken, paired.DeviceToken);
        using HttpResponseMessage authenticated = await client.GetAsync("/api/v1/remote/address");
        Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode); // Reached Core as an authenticated paired principal.
        foreach (string route in new[] { Route, "/api/v1/desktop/integrations", "/api/v1/desktop/integrations/notes-folder/preview" })
        {
            using HttpResponseMessage denied = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
    }

    private static HttpClient DesktopClient(WebApplicationFactory<Program> app)
    {
        HttpClient client = app.CreateClient();
        client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, app.Services.GetRequiredService<ServerState>().Token);
        return client;
    }

    private static async Task<AppConnectorDiscoveryResponse> Discover(HttpClient client) =>
        (await client.GetFromJsonAsync<AppConnectorDiscoveryResponse>(Route))!;

    private sealed class LanAddressFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                context.Connection.RemoteIpAddress = address;
                await continuation();
            });
            next(app);
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
