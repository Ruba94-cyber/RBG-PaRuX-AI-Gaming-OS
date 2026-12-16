using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedModelUpdatePlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-update-plan-" + Guid.NewGuid().ToString("N"));
    private static readonly ManagedAiAssetIdentity Asset = new(ManagedAiAssetKind.Model, "fixture/model", "Fixture", "model.Q4_K_M.gguf");
    private static readonly ManagedAiAssetIdentity Blocker = new(ManagedAiAssetKind.Model, "fixture/blocker", "Blocker", "blocker.Q4_K_M.gguf");
    private static readonly byte[] Original = Encoding.UTF8.GetBytes("synthetic original fixture only");
    private static readonly byte[] Changed = Encoding.UTF8.GetBytes("synthetic replacement fixture only");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("replace revision")]
    [InlineData("same version pin")]
    [InlineData("round trip")]
    [InlineData("user managed")]
    [InlineData("queued cancel")]
    public async Task Original_admission_cannot_send_or_mutate_a_replacement_observed_while_queued(string scenario)
    {
        using var fixture = Create();
        Offer(fixture.Store, Blocker, 'a', Original);
        Offer(fixture.Store, Asset, 'a', Original);
        var blocker = fixture.Jobs.Start(Blocker);
        try
        {
            await fixture.Transport.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queued = fixture.Jobs.Start(Asset);
            var expected = scenario switch
            {
                "replace revision" or "queued cancel" => Offer(fixture.Store, Asset, 'b', Changed),
                "same version pin" => Offer(fixture.Store, Asset, 'a', Changed),
                "user managed" => Offer(fixture.Store, Asset, 'a', Original, userManaged: true),
                "round trip" => ReplaceAndRestore(fixture.Store),
                _ => throw new InvalidOperationException()
            };
            if (scenario == "queued cancel") Assert.True(fixture.Jobs.Cancel(queued.Id));
            fixture.Transport.Release.TrySetResult(true);
            Assert.Equal("completed", (await Wait(fixture.Jobs, blocker.Id)).State);

            var final = await Wait(fixture.Jobs, queued.Id);
            Assert.Equal(scenario == "queued cancel" ? "cancelled" : "failed", final.State);
            Assert.Null(final.StagedFilePath);
            Assert.Equal(0, fixture.Transport.ModelRequests);
            var stored = Assert.IsType<ManagedAiUpdateRecord>(fixture.Store.Find(Asset));
            Assert.Equal(expected.AvailableVersion, stored.AvailableVersion);
            Assert.Equal(expected.ExpectedSha256, stored.ExpectedSha256);
            Assert.Equal(expected.UserManaged, stored.UserManaged);
            Assert.Equal(ManagedAiUpdateState.Available, stored.State);
        }
        finally { fixture.Transport.Release.TrySetResult(true); }
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("different revision", false)]
    [InlineData("different digest", false)]
    [InlineData("lost ownership", false)]
    [InlineData("cancel after newer", false)]
    public async Task Stage_and_terminal_job_status_require_the_exact_current_owned_plan(string scenario, bool complete)
    {
        using var fixture = Create(blockModel: true);
        var originalOffer = Offer(fixture.Store, Asset, 'a', Original);
        var job = fixture.Jobs.Start(Asset);
        try
        {
            await fixture.Transport.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ManagedAiUpdateState.Downloading, fixture.Store.Find(Asset)!.State);
            var expected = scenario switch
            {
                "different revision" or "cancel after newer" => Offer(fixture.Store, Asset, 'b', Changed),
                "different digest" => Offer(fixture.Store, Asset, 'a', Changed),
                "lost ownership" => Offer(fixture.Store, Asset, 'a', Original, userManaged: true),
                _ => Offer(fixture.Store, Asset, 'a', Original)
            };
            if (scenario == "unchanged") fixture.Store.Acknowledge(Asset);
            if (scenario == "cancel after newer") Assert.True(fixture.Jobs.Cancel(job.Id));
            fixture.Transport.Release.TrySetResult(true);

            var final = await Wait(fixture.Jobs, job.Id);
            var stored = Assert.IsType<ManagedAiUpdateRecord>(fixture.Store.Find(Asset));
            Assert.Equal(1, fixture.Transport.ModelRequests);
            Assert.Equal(originalOffer.SourceUri, fixture.Transport.OriginalModelUri);
            Assert.Equal(expected.ExpectedSha256, stored.ExpectedSha256);
            if (complete)
            {
                Assert.Equal("completed", final.State);
                Assert.Equal(ManagedAiUpdateState.Staged, stored.State);
                Assert.NotNull(final.StagedFilePath);
                Assert.Equal(Original, await File.ReadAllBytesAsync(final.StagedFilePath));
            }
            else
            {
                Assert.Equal(scenario == "cancel after newer" ? "cancelled" : "failed", final.State);
                Assert.Null(final.StagedFilePath);
                Assert.Equal(ManagedAiUpdateState.Available, stored.State);
                string stage = ManagedModelUpdateInstallJobService.BuildStagedFileName(
                    Asset.VariantId!, originalOffer.SourceRevision![..16], originalOffer.ExpectedSha256!);
                string models = Path.Combine(_root, "models");
                Assert.Empty(Directory.GetFileSystemEntries(models));
                var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revision.json"));
                Assert.Null(revisions.Find(stage, Asset.AssetId));
            }
        }
        finally { fixture.Transport.Release.TrySetResult(true); }
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("duplicate")]
    [InlineData("unchanged")]
    public async Task Store_claim_rechecks_the_exact_durable_receipt_at_transport_handoff(string kind)
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "updates.json");
        var store = new ManagedAiUpdateStore(path);
        var original = Offer(store, Asset, 'a', Original);
        var receipt = Assert.IsType<ManagedAiUpdateRecord>(
            store.TransitionExactModelPlan(original, ManagedAiUpdateState.Downloading, "fixture claim"));
        var reloaded = new ManagedAiUpdateStore(path);
        if (kind == "replacement") Offer(reloaded, Asset, 'a', Changed);
        else if (kind == "duplicate")
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
            json.Add(json[0]!.DeepClone());
            File.WriteAllText(path, json.ToJsonString());
        }
        else Offer(reloaded, Asset, 'a', Original);

        var handoff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<bool> Send()
        {
            calls++;
            return handoff.Task;
        }
        if (kind == "unchanged")
        {
            Task<bool> pending = reloaded.StartExactModelPlanDownload(receipt, Send);
            Assert.False(pending.IsCompleted);
            // The asynchronous response is not awaited under the store gate.
            reloaded.Acknowledge(Asset);
            handoff.SetResult(true);
            Assert.True(await pending);
            Assert.Equal(1, calls);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => { _ = reloaded.StartExactModelPlanDownload(receipt, Send); });
            Assert.Equal(0, calls);
            Assert.Null(reloaded.TransitionExactModelPlan(receipt, ManagedAiUpdateState.Staged, "not owned"));
        }
    }

    [Fact]
    public void One_legacy_model_observation_can_be_claimed_only_once()
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "updates.json");
        var store = new ManagedAiUpdateStore(path);
        Offer(store, Asset, 'a', Original);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        Assert.True(json[0]!.AsObject().Remove("modelPlanReceipt"));
        File.WriteAllText(path, json.ToJsonString());

        var prior = Assert.IsType<ManagedAiUpdateRecord>(store.Find(Asset));
        Assert.Null(prior.ModelPlanReceipt);
        var owned = Assert.IsType<ManagedAiUpdateRecord>(
            store.TransitionExactModelPlan(prior, ManagedAiUpdateState.Downloading, "fixture claim"));
        Assert.NotNull(owned.ModelPlanReceipt);
        Assert.Null(store.TransitionExactModelPlan(prior, ManagedAiUpdateState.Downloading, "duplicate claim"));
        Assert.Null(store.TransitionExactModelPlan(owned, ManagedAiUpdateState.Downloading, "renew claim"));
    }

    [Fact]
    public void Internal_model_receipt_round_trips_on_disk_but_never_in_update_responses()
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "updates.json");
        var store = new ManagedAiUpdateStore(path);
        var offer = Offer(store, Asset, 'a', Original);
        Guid receipt = Assert.IsType<Guid>(offer.ModelPlanReceipt);
        using var persisted = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(receipt, persisted.RootElement[0].GetProperty("modelPlanReceipt").GetGuid());

        var reloaded = new ManagedAiUpdateStore(path);
        Assert.Equal(receipt, reloaded.Find(Asset)!.ModelPlanReceipt);
        var owned = Assert.IsType<ManagedAiUpdateRecord>(
            reloaded.TransitionExactModelPlan(offer, ManagedAiUpdateState.Downloading, "fixture claim"));
        var summary = new ManagedAiUpdateDiscoverySummary { Updates = [owned] };
        AssertNoReceipt(reloaded.List());
        AssertNoReceipt(summary);
        var dismissed = reloaded.Transition(Asset, ManagedAiUpdateState.Dismissed);
        AssertNoReceipt(dismissed);
        Assert.Null(reloaded.TransitionExactModelPlan(owned, ManagedAiUpdateState.Staged, "retired claim"));

        static void AssertNoReceipt<T>(T result)
        {
            string body = System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.Contains("availableVersion", body);
            Assert.DoesNotContain("modelPlanReceipt", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("retained after persistence failure")]
    [InlineData("digest mismatch")]
    public async Task Only_verified_staged_bytes_recover_the_revision_without_a_new_transfer(string scenario)
    {
        using var fixture = Create();
        var offer = Offer(fixture.Store, Asset, 'a', Original);
        string name = ManagedModelUpdateInstallJobService.BuildStagedFileName(
            Asset.VariantId!, offer.SourceRevision![..16], offer.ExpectedSha256!.ToLowerInvariant());
        string directory = Path.Combine(_root, "models");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        bool digestMismatch = scenario == "digest mismatch";
        byte[] existing = digestMismatch ? Changed : Original;
        await File.WriteAllBytesAsync(path, existing);
        string revisionPath = Path.Combine(_root, "revision.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);

        if (scenario == "retained after persistence failure")
        {
            string blocked = revisionPath + ".tmp";
            Directory.CreateDirectory(blocked);
            var failed = await Wait(fixture.Jobs, fixture.Jobs.Start(Asset).Id);
            Assert.Equal("failed", failed.State);
            Assert.Null(failed.StagedFilePath);
            Assert.Equal(ManagedAiUpdateState.Failed, fixture.Store.Find(Asset)!.State);
            Assert.Null(revisions.Find(name, Asset.AssetId));
            Directory.Delete(blocked);
        }

        var complete = await Wait(fixture.Jobs, fixture.Jobs.Start(Asset).Id);
        Assert.Equal(0, fixture.Transport.ModelRequests);
        if (digestMismatch)
        {
            Assert.Equal("failed", complete.State);
            Assert.Null(complete.StagedFilePath);
            Assert.Equal(ManagedAiUpdateState.Failed, fixture.Store.Find(Asset)!.State);
            Assert.Null(revisions.Find(name, Asset.AssetId));
            Assert.Equal(existing, await File.ReadAllBytesAsync(path));
            return;
        }

        Assert.Equal("completed", complete.State);
        Assert.Equal(path, complete.StagedFilePath);
        Assert.Equal(ManagedAiUpdateState.Staged, fixture.Store.Find(Asset)!.State);
        var record = Assert.IsType<ManagedModelRevisionRecord>(revisions.Find(name, Asset.AssetId));
        Assert.Equal(offer.SourceRevision, record.RepoRevision);
        Assert.Equal(offer.ExpectedSha256.ToLowerInvariant(), record.LocalSha256);
        Assert.Equal(record.LocalSha256, record.UpstreamArtifactSha256);
        Assert.Equal((long)Original.Length, record.SizeBytes);
        Assert.Equal(File.GetLastWriteTimeUtc(path), record.LastWriteTimeUtc);
        Assert.Equal(Original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("linked leaf")]
    [InlineData("dangling leaf")]
    [InlineData("linked folder")]
    [InlineData("directory leaf")]
    public async Task Unavailable_or_indirected_staged_entries_do_not_repair_a_receipt_or_transfer(string scenario)
    {
        // Creating symbolic links on Windows can need OS-level developer permissions.
        if (scenario != "directory leaf" && !OperatingSystem.IsLinux()) return;
        using var fixture = Create();
        var offer = Offer(fixture.Store, Asset, 'a', Original);
        string name = ManagedModelUpdateInstallJobService.BuildStagedFileName(
            Asset.VariantId!, offer.SourceRevision![..16], offer.ExpectedSha256!.ToLowerInvariant());
        string models = Path.Combine(_root, "models");
        string ordinary = Path.Combine(_root, "ordinary");
        Directory.CreateDirectory(ordinary);
        string target = Path.Combine(ordinary, name);
        await File.WriteAllBytesAsync(target, Original);

        string path = Path.Combine(models, name);
        if (scenario == "linked folder")
            Directory.CreateSymbolicLink(models, ordinary);
        else
        {
            Directory.CreateDirectory(models);
            if (scenario == "directory leaf") Directory.CreateDirectory(path);
            else File.CreateSymbolicLink(path, scenario == "dangling leaf" ? target + ".missing" : target);
        }

        string revisionPath = Path.Combine(_root, "revision.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        revisions.Save(new ManagedModelRevisionRecord
        {
            FileName = name,
            RepoId = Asset.AssetId,
            RepoRevision = new string('b', 40),
            LocalSha256 = Convert.ToHexString(SHA256.HashData(Changed)),
            SizeBytes = Changed.Length
        });
        byte[] originalReceipt = await File.ReadAllBytesAsync(revisionPath);
        var result = await Wait(fixture.Jobs, fixture.Jobs.Start(Asset).Id);
        Assert.Equal(0, fixture.Transport.ModelRequests);
        Assert.Equal("failed", result.State);
        Assert.Null(result.StagedFilePath);
        Assert.Equal(ManagedAiUpdateState.Failed, fixture.Store.Find(Asset)!.State);
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(revisionPath));
        Assert.Equal(Original, await File.ReadAllBytesAsync(target));
    }

    private Fixture Create(bool blockModel = false)
    {
        Directory.CreateDirectory(_root);
        var lifecycle = new InternetSettingsService(_root);
        lifecycle.SetEnabled(true);
        var handler = new PausedTransport(blockModel);
        var http = new HttpClient(handler);
        var store = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        var revision = new ManagedModelRevisionStore(Path.Combine(_root, "revision.json"));
        return new Fixture(ModelDownloadService.UseModelsDirectoryForTests(Path.Combine(_root, "models")),
            http, handler, store, new ManagedModelUpdateInstallJobService(store, revision, http, internet: lifecycle));
    }

    private static ManagedAiUpdateRecord Offer(ManagedAiUpdateStore store, ManagedAiAssetIdentity asset, char revision,
        byte[] bytes, bool userManaged = false)
    {
        string pin = new(revision, 40);
        return store.UpsertAvailable(asset, "original-version", "fixture-version-" + revision, pin,
            "https://huggingface.co/" + asset.AssetId + "/resolve/" + pin + "/" + asset.VariantId,
            Convert.ToHexString(SHA256.HashData(bytes)), userManaged);
    }

    private static ManagedAiUpdateRecord ReplaceAndRestore(ManagedAiUpdateStore store)
    {
        Offer(store, Asset, 'b', Changed);
        return Offer(store, Asset, 'a', Original);
    }

    private static async Task<ManagedModelUpdateInstallJobStatus> Wait(ManagedModelUpdateInstallJobService jobs, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            ManagedModelUpdateInstallJobStatus? current = jobs.Get(id);
            if (current?.State is "completed" or "failed" or "cancelled") return current;
            await Task.Delay(1, timeout.Token);
        }
    }

    private sealed class Fixture(IDisposable scope, HttpClient http, PausedTransport transport, ManagedAiUpdateStore store,
        ManagedModelUpdateInstallJobService jobs) : IDisposable
    {
        internal readonly PausedTransport Transport = transport;
        internal readonly ManagedAiUpdateStore Store = store;
        internal readonly ManagedModelUpdateInstallJobService Jobs = jobs;
        public void Dispose()
        {
            Jobs.Dispose();
            http.Dispose();
            scope.Dispose();
        }
    }

    private sealed class PausedTransport(bool blockModel) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource<bool> Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ModelRequests;
        internal string? OriginalModelUri;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string target = request.RequestUri!.AbsoluteUri;
            bool blocker = target.Contains("/fixture/blocker/", StringComparison.Ordinal);
            if (!blocker)
            {
                Interlocked.Increment(ref ModelRequests);
                OriginalModelUri = target;
            }
            if (blocker || blockModel)
            {
                Waiting.TrySetResult(true);
                await Release.Task.WaitAsync(ct);
            }
            byte[] bytes = target.Contains("/resolve/" + new string('b', 40) + "/", StringComparison.Ordinal) ? Changed : Original;
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new SyntheticContent(bytes) };
        }
    }

    // Do not exercise host storage-budget probes or touch a live endpoint.
    private sealed class SyntheticContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
