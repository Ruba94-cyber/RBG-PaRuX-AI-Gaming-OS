using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateVerifiedSpeedEndpointTests : IClassFixture<ApiSecurityTests.PaRuXFactory>, IDisposable
{
    private const string Route = "/api/v1/models/candidate-utility/verified-speed";
    private const string FileName = "fixture.gguf";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-speed-route-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<global::Program> _factory;
    private readonly RuntimeProbe _runtime = new();
    private readonly string _key;
    private readonly string _digest;
    private readonly long _size;
    private readonly string _modelPath;
    private readonly DateTime _recordedUtc = DateTime.UtcNow.AddMinutes(-1);

    public CandidateVerifiedSpeedEndpointTests(ApiSecurityTests.PaRuXFactory baseFactory)
    {
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);
        _modelPath = Path.Combine(models, FileName);
        byte[] content = "synthetic model bytes"u8.ToArray();
        File.WriteAllBytes(_modelPath, content);
        string digest = _digest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        _size = content.Length;
        const string repository = "fixture/model";
        string revision = new('a', 40);
        _key = ModelDiscoveryIdentity.Key(repository, revision, FileName);
        string url = ModelDiscoveryIdentity.PinnedUrl(repository, revision, FileName);
        var catalog = new ModelDiscoveryCatalogStore(_root);
        catalog.Save(new ModelDiscoveryCatalog { Candidates = new()
        {
            new()
            {
                RepoId = repository, Revision = revision, RepoFilePath = FileName,
                Key = _key, PinnedUrl = url, DeclaredLicense = "MIT", DeclaredSha256 = digest,
                DeclaredSizeBytes = content.Length, FirstSeenUtc = _recordedUtc, LastSeenUtc = _recordedUtc
            }
        } });
        ModelDownloadProvenanceManifestStore.Upsert(models, FileName, new ModelDownloadProvenance
        {
            RepoId = repository, Revision = revision, RepoFilePath = FileName, PinnedSourceUrl = url,
            ModelCardUrl = $"https://huggingface.co/{repository}/tree/{revision}",
            LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = "MIT",
            MetadataObservedUtc = _recordedUtc, ExpectedSha256 = digest, ComputedSha256 = digest,
            IntegrityStatus = "verified", SizeBytes = content.Length, CompletedUtc = _recordedUtc,
            FileLastWriteUtc = File.GetLastWriteTimeUtc(_modelPath)
        });
        var store = new CandidateEvidenceStore(_root);
        var service = new CandidateEvidenceService(catalog, store, models);
        var identity = Assert.IsType<CandidateEvidenceIdentity>(service.TryCaptureProvenanceSnapshot(_key, FileName));
        var record = CandidateEvidenceServiceTests.Performance(identity);
        record.Environment = RuntimeProbe.Plan(_modelPath).Environment;
        record.RecordedUtc = _recordedUtc;
        store.AddPerformance(record);

        _factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<CandidateEvidenceService>();
            services.RemoveAll<ITextPerformanceRuntime>();
            services.AddSingleton(service);
            services.AddSingleton<ITextPerformanceRuntime>(_runtime);
        }));
    }

    [Fact]
    public async Task Desktop_post_returns_only_the_scope_matched_observation_and_never_uses_get_prefetch()
    {
        using HttpClient anonymous = _factory.CreateClient();
        using HttpResponseMessage unauthorized = await anonymous.PostAsJsonAsync(Route, Request());
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using HttpClient desktop = Desktop();
        using HttpResponseMessage get = await desktop.GetAsync(Route);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal(0, _runtime.Calls);
        Assert.False(WebSessionEndpointPolicy.IsAllowed("POST", new Microsoft.AspNetCore.Http.PathString(Route)));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", Route));

        using HttpResponseMessage response = await desktop.PostAsJsonAsync(Route, Request());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("measured", payload.RootElement.GetProperty("status").GetString());
        JsonElement observation = payload.RootElement.GetProperty("observation");
        Assert.Equal(new[] { "candidateKey", "decodeTokensPerSecond", "managedFileName", "recordedUtc", "reviewedPublisherPin", "verifiedUtc", "workloadId", "workloadVersion" }, // f86f5d2f5 added this Core's verification time
            observation.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(_key, observation.GetProperty("candidateKey").GetString());
        Assert.Equal(FileName, observation.GetProperty("managedFileName").GetString());
        JsonElement pin = observation.GetProperty("reviewedPublisherPin");
        Assert.Equal(new[] { "sha256", "sizeBytes" }, pin.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(_digest, pin.GetProperty("sha256").GetString());
        Assert.Equal(_size, pin.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(100d, observation.GetProperty("decodeTokensPerSecond").GetDouble());
        Assert.Equal(_recordedUtc, observation.GetProperty("recordedUtc").GetDateTime());
        Assert.Equal(1, _runtime.Calls);
    }

    [Fact]
    public async Task Rejects_nonexact_inputs_and_oversized_bodies_without_planning()
    {
        using HttpClient desktop = Desktop();
        string valid = JsonSerializer.Serialize(Request());
        foreach (string request in new[]
        {
            valid.Replace(FileName, "../another.gguf"),
            valid.Replace(_key, "not-a-candidate"),
            valid.Insert(valid.Length - 1, ",\"sha256\":\"client-supplied\""),
            valid.Insert(valid.Length - 1, ",\"managedFileName\":\"duplicated.gguf\""),
            JsonSerializer.Serialize(new { candidateKey = _key, managedFileName = FileName }),
            JsonSerializer.Serialize(new { candidateKey = _key, managedFileName = FileName, reviewedPublisherSha256 = _digest }),
            valid.Replace(_digest, _digest.ToUpperInvariant()),
            "[]",
        })
        {
            using var body = new StringContent(request, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await desktop.PostAsync(Route, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using HttpResponseMessage query = await desktop.PostAsJsonAsync(Route + "?model=other", Request());
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
        using var tooLarge = new StringContent(valid + new string(' ', 1024), Encoding.UTF8, "application/json");
        using HttpResponseMessage oversized = await desktop.PostAsync(Route, tooLarge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var streamedBody = new UnknownLengthJson(valid + new string(' ', 1024));
        using HttpResponseMessage streamedOversized = await desktop.PostAsync(Route, streamedBody);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, streamedOversized.StatusCode);
        Assert.Equal(0, _runtime.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refuses_a_stale_reviewed_pin_before_planning(bool changeDigest)
    {
        using HttpClient desktop = Desktop();
        using HttpResponseMessage response = await desktop.PostAsJsonAsync(Route, new
        {
            candidateKey = _key, managedFileName = FileName,
            reviewedPublisherSha256 = changeDigest ? new string(_digest[0] == '0' ? '1' : '0', 64) : _digest,
            reviewedPublisherSizeBytes = _size + (changeDigest ? 0 : 1)
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("unavailable", payload.RootElement.GetProperty("status").GetString());
        Assert.False(payload.RootElement.TryGetProperty("observation", out _));
        Assert.Equal(0, _runtime.Calls);
    }

    [Fact]
    public async Task Does_not_queue_concurrent_reads_and_releases_the_lane_after_completed_request()
    {
        using HttpClient desktop = Desktop();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.Wait = wait.Task;
        Task<HttpResponseMessage> first = desktop.PostAsJsonAsync(Route, Request());
        try
        {
            await _runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using HttpResponseMessage busy = await desktop.PostAsJsonAsync(Route, Request());
            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.Equal(1, _runtime.Calls);
        }
        finally
        {
            wait.TrySetResult();
            using HttpResponseMessage completed = await first.WaitAsync(TimeSpan.FromSeconds(5));
            completed.EnsureSuccessStatusCode();
        }
        using HttpResponseMessage next = await desktop.PostAsJsonAsync(Route, Request());
        next.EnsureSuccessStatusCode();
        Assert.Equal(2, _runtime.Calls);
    }

    [Fact]
    public async Task Gaming_started_during_the_probe_cancels_the_read_and_releases_the_lane()
    {
        string state = Path.Combine(_root, "localai-state");
        using var stateScope = LocalAiPaths.UseStateDirForTests(state);
        string markerPath = Path.Combine(state, "game-active.json");
        Assert.Equal(markerPath, Path.GetFullPath(LocalAiPaths.GameMarkerFile));
        using HttpClient desktop = Desktop();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.Wait = wait.Task;
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<HttpResponseMessage> first = desktop.PostAsJsonAsync(Route, Request(), requestTimeout.Token);
        bool ownsMarker = false;
        try
        {
            await _runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (var marker = new FileStream(markerPath, FileMode.CreateNew))
            {
                ownsMarker = true;
                marker.Write("{}"u8);
            }
            using HttpResponseMessage stopped = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);
            Assert.True(_runtime.Cancelled);
            using HttpResponseMessage stillGaming = await desktop.PostAsJsonAsync(Route, Request());
            Assert.Equal(HttpStatusCode.Conflict, stillGaming.StatusCode);
            Assert.Equal(1, _runtime.Calls);
        }
        finally
        {
            await requestTimeout.CancelAsync();
            wait.TrySetResult();
            if (ownsMarker) File.Delete(markerPath);
        }
        using HttpResponseMessage retry = await desktop.PostAsJsonAsync(Route, Request());
        retry.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Cancelling_the_http_request_cancels_the_runtime_probe()
    {
        using HttpClient desktop = Desktop();
        // Pay the cold host start outside the timed waits; this unknown candidate never reaches the runtime.
        using (HttpResponseMessage warmup = await desktop.PostAsJsonAsync(Route, new
        {
            candidateKey = new string('c', 64), managedFileName = FileName,
            reviewedPublisherSha256 = _digest, reviewedPublisherSizeBytes = _size
        })) warmup.EnsureSuccessStatusCode();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.Wait = wait.Task;
        using var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<HttpResponseMessage> first = desktop.PostAsJsonAsync(Route, Request(), requestCancellation.Token);
        try
        {
            await _runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await requestCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await _runtime.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await requestCancellation.CancelAsync();
            wait.TrySetResult();
        }
    }

    [Fact]
    public async Task Missing_evidence_returns_unavailable_without_echoing_file_identity()
    {
        using HttpClient desktop = Desktop();
        // 06774daec: a read without the publisher pin the owner reviewed is refused outright.
        using HttpResponseMessage unpinned = await desktop.PostAsJsonAsync(Route,
            new { candidateKey = new string('c', 64), managedFileName = FileName });
        Assert.Equal(HttpStatusCode.BadRequest, unpinned.StatusCode);
        Assert.DoesNotContain(FileName, await unpinned.Content.ReadAsStringAsync());
        using HttpResponseMessage response = await desktop.PostAsJsonAsync(Route, new
        {
            candidateKey = new string('c', 64), managedFileName = FileName,
            reviewedPublisherSha256 = _digest, reviewedPublisherSizeBytes = _size
        });
        response.EnsureSuccessStatusCode();
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("unavailable", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal("status", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        Assert.Equal(0, _runtime.Calls);
    }

    private object Request() => new
    {
        candidateKey = _key, managedFileName = FileName,
        reviewedPublisherSha256 = _digest, reviewedPublisherSizeBytes = _size
    };

    private HttpClient Desktop()
    {
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", _factory.Services.GetRequiredService<ServerState>().Token);
        return client;
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class UnknownLengthJson : HttpContent
    {
        private readonly byte[] _payload;

        internal UnknownLengthJson(string json)
        {
            _payload = Encoding.UTF8.GetBytes(json);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_payload.AsMemory()).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RuntimeProbe : ITextPerformanceRuntime
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Wait = Task.CompletedTask;
        internal int Calls;
        internal readonly TaskCompletionSource CancellationObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;

        public Task<TextQualityRuntimeResolution> ResolveForModelAsync(string modelPath, CancellationToken ct) =>
            throw new InvalidOperationException("The speed read must use its adapter-continuity planner.");

        // d361b8aa6: an explicit speed read has its own planner that keeps the exact adapter stable.
        public async Task<TextQualityRuntimeResolution> ResolveForVerifiedSpeedReadAsync(string modelPath, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            try { await Wait.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled = true;
                CancellationObserved.TrySetResult();
                throw;
            }
            return new TextQualityRuntimeResolution(Plan(modelPath), null);
        }

        internal static TextQualityRuntimeSpec Plan(string modelPath)
        {
            const string backend = "text-cuda";
            string[] arguments = { "--model", modelPath, "--ctx-size", "4096" };
            var environment = new Dictionary<string, string>();
            var launch = TextLaunchDescriptor.Create(backend, arguments, environment).Descriptor!;
            return new TextQualityRuntimeSpec("fixture-runtime", backend, new CandidateEvaluationEnvironment
            {
                HardwareFingerprint = "hw2-sha256:" + new string('1', 64), RuntimeFingerprint = backend + ":fixture",
                BinaryFingerprint = "rtv2-sha256:" + new string('2', 64),
                ConfigurationFingerprint = launch.Fingerprint,
                WorkloadFingerprint = CandidateTextPerformanceWorkload.WorkloadFingerprint
            }, new EvaluationLaunch(arguments, environment, launch, modelPath));
        }

        public Task<TextQualityRuntimeSpec?> ResolveAsync(CancellationToken ct) =>
            throw new InvalidOperationException("The legacy evaluator must not be used.");

        public Task<ITextPerformanceSession> StartAsync(TextQualityRuntimeSpec spec, string modelPath, CancellationToken ct) =>
            throw new InvalidOperationException("The route never starts inference.");
    }
}
