using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PublisherPinnedPlanRouteTests
{
    [Fact]
    public async Task Publisher_pinned_route_requires_desktop_epoch_and_reviewed_inventory()
    {
        const string endpoint = "/api/v1/models/download-plan/start-publisher-pinned";
        const string revision = "0123456789abcdef0123456789abcdef01234567";
        const string path = "chat-8b.Q4_K_M.gguf";
        string publisherHash = new('a', 64);
        string listing = System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "fixture/chat",
            sha = revision,
            siblings = new[] { new { rfilename = path, lfs = new { size = 8, oid = publisherHash } } }
        });
        string state = Path.Combine(Path.GetTempPath(), "parux-pinned-plan-route-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var providerHandler = new ListingOnlyHandler(listing);
            using var providerHttp = new HttpClient(providerHandler);
            var downloads = new ModelDownloadService(providerHttp, providerHttp);
            var internet = new InternetSettingsService(state);
            using var baseFactory = new ApiSecurityTests.PaRuXFactory();
            using WebApplicationFactory<global::Program> factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ModelDownloadService>();
                    services.RemoveAll<InternetSettingsService>();
                    services.AddSingleton(downloads);
                    services.AddSingleton(internet);
                }));
            using HttpClient desktop = factory.CreateClient();
            using HttpClient anonymous = factory.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CancellationToken ct = deadline.Token;
            var request = new ModelDownloadPlanRequest
            {
                RepoId = "fixture/chat", Quantization = "Q4_K_M", Revision = revision,
                ExpectedPublisherFiles = [new() { Path = path, SizeBytes = 8, Sha256 = new string('b', 64) }]
            };

            using HttpResponseMessage unsigned = await anonymous.PostAsJsonAsync(endpoint, request, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
            ApiKeyCreated apiKey = factory.Services.GetRequiredService<ApiKeyService>().Create("pinned plan fixture");
            using var keyed = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
            keyed.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Key);
            using HttpResponseMessage notOwner = await anonymous.SendAsync(keyed, ct);
            Assert.Equal(HttpStatusCode.Forbidden, notOwner.StatusCode);

            WebAccessService web = factory.Services.GetRequiredService<WebAccessService>();
            web.Reset();
            web.SetPassphrase("correct horse battery staple");
            web.SetEnabled(true);
            try
            {
                using HttpResponseMessage signIn = await anonymous.PostAsJsonAsync("/api/v1/web/session",
                    new WebSessionRequest { Passphrase = "correct horse battery staple" }, ct);
                signIn.EnsureSuccessStatusCode();
                WebSessionResponse browser = (await signIn.Content.ReadFromJsonAsync<WebSessionResponse>(ct))!;
                using var browserRequest = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
                browserRequest.Headers.Add("Cookie", signIn.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
                browserRequest.Headers.Add(WebAccessService.CsrfHeaderName, browser.CsrfToken);
                using HttpResponseMessage browserDenied = await anonymous.SendAsync(browserRequest, ct);
                Assert.Equal(HttpStatusCode.Forbidden, browserDenied.StatusCode);
            }
            finally { web.Reset(); }

            desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
            using HttpResponseMessage off = await desktop.PostAsJsonAsync(endpoint, request, ct);
            Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
            internet.SetEnabled(true);
            using HttpResponseMessage unpinned = await desktop.PostAsJsonAsync(endpoint,
                new ModelDownloadPlanRequest { RepoId = request.RepoId, Quantization = request.Quantization, Revision = revision }, ct);
            Assert.Equal(HttpStatusCode.BadRequest, unpinned.StatusCode);
            Assert.Contains("exact reviewed publisher file set is required", await unpinned.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, providerHandler.RequestCount);

            using HttpResponseMessage changed = await desktop.PostAsJsonAsync(endpoint, request, ct);
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
            Assert.Contains("publisher file set changed", await changed.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, providerHandler.RequestCount);
            Assert.Empty(downloads.List());
            Assert.False(WebSessionEndpointPolicy.IsAllowed("POST", new Microsoft.AspNetCore.Http.PathString(endpoint)));
            Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", endpoint));
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    private sealed class ListingOnlyHandler(string listing) : HttpMessageHandler
    {
        private int _requests;
        internal int RequestCount => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != "/api/models/fixture/chat")
                throw new InvalidOperationException("The refused plan must not request file metadata or weight bytes.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(listing, Encoding.UTF8, "application/json")
            });
        }
    }
}
