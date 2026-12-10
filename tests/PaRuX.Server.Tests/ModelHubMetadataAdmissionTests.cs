using System.Net;
using System.Net.Http.Json;
using PaRuX.Contracts;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubMetadataAdmissionTests
{
    private const string LicenseRoute = "/api/v1/models/license?repoId=fixture%2Fmodel";
    private const string PlanRoute = "/api/v1/models/download-plan?repoId=fixture%2Fmodel&quantization=Q4_K_M";
    private const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ArtifactDigest = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Theory]
    [InlineData(LicenseRoute)]
    [InlineData(PlanRoute)]
    [InlineData("/api/v1/models/search?query=fixture&limit=1")]
    [InlineData("/api/v1/models/details?repoId=fixture%2Fmodel")]
    public async Task Disabled_and_replaced_Internet_periods_cannot_release_model_metadata(string route)
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-model-metadata-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new FixtureProvider();
            using var upstream = new HttpClient(provider);
            using var root = new ApiSecurityTests.PaRuXFactory();
            var internet = new InternetSettingsService(directory);
            using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<InternetSettingsService>();
                services.AddSingleton(internet);
                services.RemoveAll<ModelDownloadService>();
                services.AddSingleton(new ModelDownloadService(httpClient: upstream, metadataProbe: upstream,
                    stateDirectory: directory, hubTokenProvider: () => null));
            }));
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);

            using HttpResponseMessage disabled = await client.GetAsync(route);
            await AssertUnavailableAsync(disabled);
            Assert.Equal(0, provider.Calls);

            internet.SetEnabled(true);
            Task<HttpResponseMessage> inFlight = client.GetAsync(route);
            try
            {
                await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                internet.SetEnabled(false);
                internet.SetEnabled(true);
                Assert.True(provider.CancellationObserved);
            }
            finally
            {
                provider.Release.TrySetResult();
            }

            using HttpResponseMessage stale = await inFlight.WaitAsync(TimeSpan.FromSeconds(10));
            await AssertUnavailableAsync(stale);

            using HttpResponseMessage fresh = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
            Assert.True(fresh.Headers.CacheControl?.NoStore);
            Assert.Contains("fixture/model", await fresh.Content.ReadAsStringAsync());
            Assert.True(provider.Calls > 1);
            if (route == LicenseRoute)
            {
                ModelRepoDetails license = Assert.IsType<ModelRepoDetails>(await fresh.Content.ReadFromJsonAsync<ModelRepoDetails>());
                Assert.Equal("mit", license.License);
                Assert.Equal(Revision, license.Revision);
            }
            if (route == PlanRoute)
            {
                ModelDownloadPlan plan = Assert.IsType<ModelDownloadPlan>(await fresh.Content.ReadFromJsonAsync<ModelDownloadPlan>());
                Assert.True(plan.Complete);
                Assert.Equal(Revision, plan.Revision);
                ModelDownloadPlanFile part = Assert.Single(plan.Parts);
                Assert.Equal("fixture-Q4_K_M.gguf", part.RepoFilePath);
                Assert.Equal(1048576L, part.SizeBytes);
                Assert.Equal(ArtifactDigest, part.Sha256);
                Assert.Equal($"https://huggingface.co/fixture/model/resolve/{Revision}/fixture-Q4_K_M.gguf", part.DownloadUrl);

                int admittedCalls = provider.Calls;
                using HttpResponseMessage invalid = await client.GetAsync("/api/v1/models/download-plan?repoId=fixture");
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.True(invalid.Headers.CacheControl?.NoStore);
                Assert.Contains("repoId must be", await invalid.Content.ReadAsStringAsync());
                Assert.Equal(admittedCalls, provider.Calls);
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Response_execution_refuses_result_prepared_by_previous_Internet_period()
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-model-metadata-" + Guid.NewGuid().ToString("N"));
        try
        {
            var internet = new InternetSettingsService(directory);
            internet.SetEnabled(true);
            using ServiceProvider services = new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var body = new MemoryStream();
            var context = new DefaultHttpContext { RequestServices = services };
            context.Response.Body = body;
            IResult prepared = await ModelHubMetadataAdmission.RunAsync(context, internet, CancellationToken.None,
                _ => Task.FromResult(new { model = "old-epoch-payload" }));

            internet.SetEnabled(false);
            internet.SetEnabled(true);
            await prepared.ExecuteAsync(context);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            string json = Encoding.UTF8.GetString(body.ToArray());
            Assert.Contains("model_metadata_internet_unavailable", json);
            Assert.DoesNotContain("old-epoch-payload", json);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Caller_canceled_before_dispatch_is_not_sent_upstream()
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-model-metadata-" + Guid.NewGuid().ToString("N"));
        try
        {
            var internet = new InternetSettingsService(directory);
            internet.SetEnabled(true);
            using var caller = new CancellationTokenSource();
            caller.Cancel();
            int calls = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelHubMetadataAdmission.RunAsync(
                new DefaultHttpContext(), internet, caller.Token, _ => Task.FromResult(++calls)));
            Assert.Equal(0, calls);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_metadata_internet_unavailable", body);
        Assert.DoesNotContain("fixture/model", body);
    }

    private sealed class FixtureProvider : HttpMessageHandler
    {
        private int _calls;
        private int _canceled;
        public int Calls => Volatile.Read(ref _calls);
        public bool CancellationObserved => Volatile.Read(ref _canceled) != 0;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri ?? throw new InvalidOperationException("The fixture request has no URI.");
            Assert.Equal("huggingface.co", uri.Host);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                using var callback = cancellationToken.Register(() => Interlocked.Exchange(ref _canceled, 1));
                Entered.TrySetResult();
                // Deliberately return after cancellation; this transport has no real network.
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            string json = uri.AbsolutePath switch
            {
                "/api/models" => """[{"id":"fixture/model","siblings":[{"rfilename":"fixture-Q4_K_M.gguf","size":1048576}]}]""",
                "/api/models/fixture/model" => $$$"""
                    {"id":"fixture/model","sha":"{{{Revision}}}","cardData":{"license":"mit"},
                     "siblings":[{"rfilename":"fixture-Q4_K_M.gguf","size":1048576,
                                  "lfs":{"size":1048576,"sha256":"{{{ArtifactDigest}}}"}}]}
                    """,
                _ => "Fixture README"
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
