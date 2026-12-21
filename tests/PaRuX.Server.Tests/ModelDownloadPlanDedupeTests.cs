using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDownloadPlanDedupeTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";

    [Theory]
    [InlineData("exact", 16, 48)]
    [InlineData("already-landed", 16, 48)]
    [InlineData("no-partial", 0, 64)]
    [InlineData("zero-partial", 0, 64)]
    [InlineData("oversized-partial", 65, 64)]
    [InlineData("another-repo", 16, 64)]
    [InlineData("another-revision", 16, 64)]
    [InlineData("changed-expected-size", 16, 64)]
    [InlineData("changed-hash", 16, 64)]
    [InlineData("another-source-url", 16, 64)]
    [InlineData("another-file-name", 16, 64)]
    [InlineData("missing-sidecar", 16, 64)]
    [InlineData("duplicate-sidecar-field", 16, 64)]
    [InlineData("invalid-sidecar", 16, 64)]
    [InlineData("oversized-sidecar", 16, 64)]
    public async Task Guided_plan_quota_credits_only_a_preserved_exact_partial_from_the_same_count(
        string scenario, int length, int expectedAdditional)
    {
        using var library = new IsolatedLibrary();
        const string repo = "acme/split";
        const string name = "fixture-Q4_K_M-00002-of-00002.gguf";
        const string landed = "fixture-Q4_K_M-00001-of-00002.gguf";
        string url = ModelDiscoveryIdentity.PinnedUrl(repo, Revision, name), sha = new('a', 64);
        var pin = new ModelDownloadPlanFile
        {
            Index = 2, FileName = name, RepoFilePath = name, DownloadUrl = url, SizeBytes = 64, Sha256 = sha
        };
        var first = new ModelDownloadPlanFile
        {
            Index = 1, FileName = landed, RepoFilePath = landed, SizeBytes = 64, Sha256 = new('b', 64),
            DownloadUrl = ModelDiscoveryIdentity.PinnedUrl(repo, Revision, landed)
        };
        var plan = new ModelDownloadPlan
        {
            RepoId = repo, Revision = Revision, Quantization = "Q4_K_M",
            PartCount = 2, Parts = [first, pin], TextWeightsOnly = true
        };
        if (scenario == "already-landed") File.WriteAllBytes(Path.Combine(library.Root, landed), new byte[64]);
        string path = Path.Combine(library.Root, name + ".guided-text-part");
        byte[] data = Enumerable.Repeat((byte)42, length).ToArray();
        if (scenario != "no-partial") File.WriteAllBytes(path, data);
        string sidecar = path + ".source.json";
        string json = JsonSerializer.Serialize(new
        {
            RepoId = scenario == "another-repo" ? "acme/another" : repo,
            Revision = scenario == "another-revision" ? new string('b', 40) : Revision,
            FileName = scenario == "another-file-name" ? name.ToUpperInvariant() : name,
            DownloadUrl = scenario == "another-source-url" ? url + "?download=true" : url,
            ExpectedSizeBytes = scenario == "changed-expected-size" ? 65 : 64,
            ExpectedSha256 = scenario == "changed-hash" ? new string('c', 64) : sha
        });
        if (scenario == "duplicate-sidecar-field")
            json = json.Replace("\"RepoId\":", "\"RepoId\":\"unauthorized/value\",\"RepoId\":", StringComparison.Ordinal);
        else if (scenario == "invalid-sidecar") json = "{";
        else if (scenario == "oversized-sidecar") json += new string(' ', 8192);
        if (scenario != "missing-sidecar") File.WriteAllText(sidecar, json);
        var result = await ModelDownloadService.ReadGuidedPlanQuotaAsync(plan, [pin], 64, CancellationToken.None);
        Assert.Equal(expectedAdditional, result.AdditionalBytes);
        Assert.True(result.Budget.UsedBytes >= length);
        // Consider a quota window of precisely the missing bytes. Crediting a foreign,
        // overlong or unreadable partial must not turn a refusal into admission.
        Assert.Equal(expectedAdditional == 48, AiStorageBudget.IsWithinBudget(AiStorageBudget.LimitBytes - 48, result.AdditionalBytes));
        if (scenario != "no-partial") Assert.Equal(data, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
        if (scenario != "missing-sidecar") Assert.Equal(json, File.ReadAllText(sidecar));
        else Assert.False(File.Exists(sidecar));
        Assert.False(File.Exists(Path.Combine(library.Root, name)));
    }

    [Fact]
    public async Task Guided_quota_never_credits_an_identically_sized_replacement_after_the_sample()
    {
        using var library = new IsolatedLibrary();
        const string repo = "acme/split", name = "fixture-Q4_K_M.gguf";
        string sha = new('a', 64), url = ModelDiscoveryIdentity.PinnedUrl(repo, Revision, name);
        var pin = new ModelDownloadPlanFile { FileName = name, DownloadUrl = url, SizeBytes = 64, Sha256 = sha };
        var plan = new ModelDownloadPlan { RepoId = repo, Revision = Revision, Parts = [pin], TextWeightsOnly = true };
        string path = Path.Combine(library.Root, name + ".guided-text-part");
        string movedPath = path + ".disposable-moved-fixture";
        byte[] chunk = new byte[16];
        File.WriteAllBytes(path, chunk);
        File.WriteAllText(path + ".source.json", JsonSerializer.Serialize(new
        {
            RepoId = repo, Revision, FileName = name, DownloadUrl = url,
            ExpectedSizeBytes = 64, ExpectedSha256 = sha
        }));
        DateTime sameTimestamp = File.GetLastWriteTimeUtc(path);
        bool attempt = false, moved = false;
        var result = await ModelDownloadService.ReadGuidedPlanQuotaAsync(plan, [pin], 64, CancellationToken.None,
            () =>
            {
                attempt = true;
                try { File.Move(path, movedPath); }
                catch (IOException) when (OperatingSystem.IsWindows()) { return; } // The retained read handle denies replacement.
                moved = true;
                File.WriteAllBytes(path, chunk);
                File.SetLastWriteTimeUtc(path, sameTimestamp);
            });
        Assert.True(attempt);
        if (OperatingSystem.IsLinux()) Assert.True(moved);
        Assert.Equal(moved ? 64 : 48, result.AdditionalBytes);
        Assert.Equal(chunk, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Guided_plan_aggregate_quota_review_obeys_cancellation_before_observing_the_set()
    {
        var plan = new ModelDownloadPlan();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ModelDownloadService.ReadGuidedPlanQuotaAsync(
            plan, [new ModelDownloadPlanFile()], 64, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Guided_plan_keeps_its_internet_epoch_after_admission_and_requires_a_new_review()
    {
        using var library = new IsolatedLibrary();
        const string model = "fixture-Q4_K_M.gguf";
        byte[] body = Enumerable.Repeat((byte)42, 64).ToArray();
        var files = new[] { (model, body) };
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PlanTransferHandler(Listing(files),
            new Dictionary<string, byte[]> { [model] = body }, releaseTransfers.Task, expectedListings: 1)
            { TreeJson = Tree(files) };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Quantization = "Q4_K_M", Revision = Revision,
            ExpectedPublisherFiles = [PublisherPin(model, body)]
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        internet.SetEnabled(true);
        var firstGrant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        ModelDownloadStatus first = Assert.Single(await StartAsync(firstGrant));
        try
        {
            await handler.FirstTransferPerPartStarted.WaitAsync(timeout.Token);
            Assert.Equal(first.Id, Assert.Single(await StartAsync(firstGrant)).Id);
            Assert.Equal(1, handler.TransferCount(model));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.StartModelDownloadPlanAsync(request.RepoId, request.Quantization, null, timeout.Token,
                    expectedRevision: request.Revision));

            internet.SetEnabled(false);
            // Do not wait for the worker to settle before creating a new Internet period.
            internet.SetEnabled(true);
            var secondGrant = RuntimeDependencyInternetAdmission.Capture(internet)!;
            ModelDownloadStatus second = Assert.Single(await StartAsync(secondGrant));
            Assert.NotEqual(first.Id, second.Id);
            ModelDownloadStatus retired = await WaitForTerminalAsync(service, first.Id).WaitAsync(timeout.Token);
            Assert.Equal("failed", retired.Status);
            Assert.Contains("Internet permission ended", retired.Error);
            Assert.True(retired.RequiresGgufPlanReview);
            Assert.False(service.Remove(first.Id));
            Assert.False(File.Exists(Path.Combine(library.Root, model)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.CreateDownloadAsync(new() { ResumeFromDownloadId = first.Id }, timeout.Token));
            Assert.Equal(second.Id, Assert.Single(await StartAsync(secondGrant)).Id);

            releaseTransfers.TrySetResult();
            Assert.Equal("completed", (await WaitForTerminalAsync(service, second.Id).WaitAsync(timeout.Token)).Status);
            Assert.Equal(body, File.ReadAllBytes(Path.Combine(library.Root, model)));
            Assert.Equal(2, handler.TransferCount(model));
        }
        finally
        {
            releaseTransfers.TrySetResult();
            foreach (ModelDownloadStatus job in service.List())
                await WaitForTerminalAsync(service, job.Id);
        }

        async Task<IReadOnlyList<ModelDownloadStatus>> StartAsync(RuntimeDependencyInternetAdmission grant)
        {
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, grant.Epoch);
            return await service.StartPublisherPinnedDownloadPlanAsync(request, grant, requestLifetime.Token);
        }
    }

    [Fact]
    public async Task Guided_plan_does_not_dispatch_a_queued_shard_after_internet_is_reenabled()
    {
        using var library = new IsolatedLibrary();
        var files = Enumerable.Range(1, 4)
            .Select(i => ($"queued-Q4_K_M-{i:00000}-of-00004.gguf", Enumerable.Repeat((byte)i, 64).ToArray()))
            .ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PlanTransferHandler(Listing(files),
            files.ToDictionary(file => file.Item1, file => file.Item2, StringComparer.Ordinal),
            releaseTransfers.Task, expectedListings: 1) { TreeJson = Tree(files) };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Quantization = "Q4_K_M", Revision = Revision,
            ExpectedPublisherFiles = files.Select(file => PublisherPin(file.Item1, file.Item2)).ToList()
        };

        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, grant.Epoch);
        var jobs = await service.StartPublisherPinnedDownloadPlanAsync(request, grant, requestLifetime.Token);
        try
        {
            Assert.Equal(4, jobs.Count);
            while (files.Sum(file => handler.TransferCount(file.Item1)) < 3)
                await Task.Delay(20, timeout.Token);
            Assert.Equal(3, files.Sum(file => handler.TransferCount(file.Item1)));

            internet.SetEnabled(false);
            internet.SetEnabled(true);
            foreach (ModelDownloadStatus job in jobs)
                Assert.Equal("failed", (await WaitForTerminalAsync(service, job.Id).WaitAsync(timeout.Token)).Status);
            Assert.Equal(3, files.Sum(file => handler.TransferCount(file.Item1)));
            Assert.All(files, file => Assert.False(File.Exists(Path.Combine(library.Root, file.Item1))));
        }
        finally
        {
            releaseTransfers.TrySetResult();
            foreach (ModelDownloadStatus job in jobs)
                await WaitForTerminalAsync(service, job.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guided_gaming_pause_resumes_the_exact_entry_only_with_its_current_grant(bool revokeBeforeReturning)
    {
        using var library = new IsolatedLibrary();
        const string model = "paused-Q4_K_M.gguf";
        byte[] body = Enumerable.Repeat((byte)42, 64).ToArray();
        var files = new[] { (model, body) };
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PlanTransferHandler(Listing(files),
            new Dictionary<string, byte[]> { [model] = body }, releaseTransfers.Task, expectedListings: 1)
            { TreeJson = Tree(files) };
        using var client = new HttpClient(handler);
        int gaming = 0;
        var service = new ModelDownloadService(client, client) { GamingActive = () => Volatile.Read(ref gaming) != 0 };
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Quantization = "Q4_K_M", Revision = Revision,
            ExpectedPublisherFiles = [PublisherPin(model, body)]
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, grant.Epoch);
        ModelDownloadStatus initial = Assert.Single(await service.StartPublisherPinnedDownloadPlanAsync(request, grant, requestLifetime.Token));
        try
        {
            await handler.FirstTransferPerPartStarted.WaitAsync(timeout.Token);
            Volatile.Write(ref gaming, 1);
            while (service.Get(initial.Id)?.Status != "paused") await Task.Delay(20, timeout.Token);
            Assert.False(service.Get(initial.Id)!.RequiresGgufPlanReview);
            if (revokeBeforeReturning)
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
            }
            Volatile.Write(ref gaming, 0);
            if (!revokeBeforeReturning)
            {
                Assert.Null(LandedSplitVerificationRequest.Observe(service.Get(initial.Id)!));
                Assert.Null(await service.RequestLandedSplitVerificationAsync(
                    new(initial.Id, model, Revision, 0), timeout.Token));
                Assert.Equal("paused", service.Get(initial.Id)!.Status);
                Assert.Equal(1, handler.TransferCount(model));
            }
            if (revokeBeforeReturning)
            {
                Assert.Equal(0, await service.ResumeGamingPausedAsync(timeout.Token));
                Assert.True(service.Get(initial.Id)!.RequiresGgufPlanReview);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.CreateDownloadAsync(new() { ResumeFromDownloadId = initial.Id }, timeout.Token));
                Assert.Equal(1, handler.TransferCount(model));
                Assert.False(File.Exists(Path.Combine(library.Root, model)));
            }
            else
            {
                Assert.Equal(1, await service.ResumeGamingPausedAsync(timeout.Token));
                Assert.Equal(initial.Id, Assert.Single(service.List()).Id);
                while (handler.TransferCount(model) < 2) await Task.Delay(20, timeout.Token);
                releaseTransfers.TrySetResult();
                Assert.Equal("completed", (await WaitForTerminalAsync(service, initial.Id).WaitAsync(timeout.Token)).Status);
                Assert.Equal(2, handler.TransferCount(model));
                Assert.Equal(body, File.ReadAllBytes(Path.Combine(library.Root, model)));
            }
        }
        finally
        {
            releaseTransfers.TrySetResult();
            if (service.Get(initial.Id)?.Status == "paused") service.Cancel(initial.Id);
            await WaitForTerminalAsync(service, initial.Id);
        }
    }

    [Fact]
    public async Task Guided_permanent_verification_failure_needs_a_full_review_even_with_internet_still_on()
    {
        using var library = new IsolatedLibrary();
        const string model = "inconsistent-Q4_K_M.gguf";
        byte[] expected = Enumerable.Repeat((byte)31, 64).ToArray();
        byte[] wrong = Enumerable.Repeat((byte)32, 64).ToArray();
        var files = new[] { (model, expected) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new PlanTransferHandler(Listing(files),
            new Dictionary<string, byte[]> { [model] = wrong }, Task.CompletedTask, expectedListings: 1) { TreeJson = Tree(files) };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Quantization = "Q4_K_M", Revision = Revision,
            ExpectedPublisherFiles = [PublisherPin(model, expected)]
        };
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, grant.Epoch);
        var job = Assert.Single(await service.StartPublisherPinnedDownloadPlanAsync(request, grant, requestLifetime.Token));
        var failed = await WaitForTerminalAsync(service, job.Id).WaitAsync(timeout.Token);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("permanent", failed.FailureClass);
        Assert.True(failed.RequiresGgufPlanReview);
        Assert.True(internet.GetEnabled());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateDownloadAsync(new() { ResumeFromDownloadId = job.Id }, timeout.Token));
        Assert.False(File.Exists(Path.Combine(library.Root, model)));
        Assert.Equal(1, handler.TransferCount(model));
    }

    [Fact]
    public async Task Concurrent_plan_starts_reuse_in_flight_jobs_and_completed_restart_adds_no_jobs()
    {
        using var library = new IsolatedLibrary();
        byte[] first = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] second = Enumerable.Repeat((byte)2, 96).ToArray();
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["split-Q4_K_M-00001-of-00002.gguf"] = first,
            ["split-Q4_K_M-00002-of-00002.gguf"] = second
        };
        string listing = Listing(new (string Path, byte[] Body)[]
        {
            ("Q4_K_M/split-Q4_K_M-00001-of-00002.gguf", first),
            ("Q4_K_M/split-Q4_K_M-00002-of-00002.gguf", second)
        });
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PlanTransferHandler(listing, bodies, releaseTransfers.Task);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        IReadOnlyList<ModelDownloadStatus>[]? starts = null;
        try
        {
            starts = await Task.WhenAll(
                service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision),
                service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision))
                .WaitAsync(TimeSpan.FromSeconds(10));

            string[] firstIds = starts[0].Select(status => status.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            string[] secondIds = starts[1].Select(status => status.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, firstIds.Length);
            Assert.Equal(firstIds, secondIds);

            await handler.FirstTransferPerPartStarted.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00001-of-00002.gguf"));
            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00002-of-00002.gguf"));

            releaseTransfers.TrySetResult();
            foreach (string id in firstIds)
                Assert.Equal("completed", (await WaitForTerminalAsync(service, id)).Status);

            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00001-of-00002.gguf"));
            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00002-of-00002.gguf"));

            int existingJobs = service.List().Count;
            IReadOnlyList<ModelDownloadStatus> alreadyVerified = await service.StartModelDownloadPlanAsync(
                "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision);
            Assert.Empty(alreadyVerified);
            Assert.Equal(existingJobs, service.List().Count);
            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00001-of-00002.gguf"));
            Assert.Equal(1, handler.TransferCount("split-Q4_K_M-00002-of-00002.gguf"));
        }
        finally
        {
            releaseTransfers.TrySetResult();
            if (starts != null)
            {
                string[] ids = starts.SelectMany(result => result).Select(status => status.Id)
                    .Distinct(StringComparer.Ordinal).ToArray();
                foreach (string id in ids)
                    await WaitForTerminalAsync(service, id);
            }
        }
    }

    [Fact]
    public async Task Removing_a_cancelled_part_does_not_requeue_its_live_sibling()
    {
        using var library = new IsolatedLibrary();
        byte[] first = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] second = Enumerable.Repeat((byte)2, 96).ToArray();
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["split-Q4_K_M-00001-of-00002.gguf"] = first,
            ["split-Q4_K_M-00002-of-00002.gguf"] = second
        };
        string listing = Listing(new (string Path, byte[] Body)[]
        {
            ("Q4_K_M/split-Q4_K_M-00001-of-00002.gguf", first),
            ("Q4_K_M/split-Q4_K_M-00002-of-00002.gguf", second)
        });
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PlanTransferHandler(listing, bodies, releaseTransfers.Task, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        try
        {
            IReadOnlyList<ModelDownloadStatus> started = await service.StartModelDownloadPlanAsync(
                "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision).WaitAsync(TimeSpan.FromSeconds(10));
            await handler.FirstTransferPerPartStarted.WaitAsync(TimeSpan.FromSeconds(10));

            ModelDownloadStatus cancelledPart = Assert.Single(started, status => status.FileName == "split-Q4_K_M-00001-of-00002.gguf");
            ModelDownloadStatus livePart = Assert.Single(started, status => status.FileName == "split-Q4_K_M-00002-of-00002.gguf");
            Assert.True(service.Cancel(cancelledPart.Id));
            Assert.Equal("cancelled", (await WaitForTerminalAsync(service, cancelledPart.Id)).Status);
            Assert.True(service.Remove(cancelledPart.Id));

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartModelDownloadPlanAsync(
                "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(livePart.Id, Assert.Single(service.List()).Id);
        }
        finally
        {
            releaseTransfers.TrySetResult();
            foreach (ModelDownloadStatus status in service.List())
                await WaitForTerminalAsync(service, status.Id);
        }
    }

    [Fact]
    public async Task Plan_start_gate_is_removed_once_the_last_start_leaves()
    {
        using var library = new IsolatedLibrary();
        byte[] first = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] second = Enumerable.Repeat((byte)2, 96).ToArray();
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["split-Q4_K_M-00001-of-00002.gguf"] = first,
            ["split-Q4_K_M-00002-of-00002.gguf"] = second
        };
        string listing = Listing(new (string Path, byte[] Body)[]
        {
            ("Q4_K_M/split-Q4_K_M-00001-of-00002.gguf", first),
            ("Q4_K_M/split-Q4_K_M-00002-of-00002.gguf", second)
        });
        var releaseTransfers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PlanTransferHandler(listing, bodies, releaseTransfers.Task);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        try
        {
            Assert.Equal(0, service.PlanStartSlotCountForTests);
            IReadOnlyList<ModelDownloadStatus>[] starts = await Task.WhenAll(
                service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision),
                service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision))
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, starts[0].Count);
            Assert.Equal(0, service.PlanStartSlotCountForTests);

            IReadOnlyList<ModelDownloadStatus> repeated = await service.StartModelDownloadPlanAsync(
                "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, repeated.Count);
            Assert.Equal(0, service.PlanStartSlotCountForTests);
        }
        finally
        {
            releaseTransfers.TrySetResult();
            foreach (ModelDownloadStatus status in service.List())
                await WaitForTerminalAsync(service, status.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verified_plan_rejects_unpinned_member_or_projector_before_any_transfer(bool unpinnedProjector)
    {
        using var library = new IsolatedLibrary();
        byte[] body = Enumerable.Repeat((byte)1, 64).ToArray();
        const string model = "Qwen3-VL-8B-Instruct-Q4_K_M.gguf";
        const string projector = "mmproj-Qwen3-VL-8B-F16.gguf";
        string listing = JsonSerializer.Serialize(new
        {
            id = "acme/split", sha = Revision,
            siblings = new[]
            {
                new { rfilename = model, size = body.Length, lfs = new { size = body.Length,
                    oid = unpinnedProjector ? Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant() : null } },
                new { rfilename = projector, size = body.Length, lfs = new { size = body.Length,
                    oid = (string?)null } }
            }
        });
        var handler = new PlanTransferHandler(listing, new Dictionary<string, byte[]>
        { [model] = body, [projector] = body }, Task.CompletedTask, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        ModelDownloadPlan observed = await service.PlanModelDownloadAsync("acme/split", "Q4_K_M", CancellationToken.None);
        Assert.Equal(projector, observed.Projector?.FileName);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision));
        Assert.Empty(service.List());
        Assert.Equal(0, handler.TransferCount(model));
        Assert.Equal(0, handler.TransferCount(projector));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("changed-terms", false)]
    [InlineData("extra-projector", false)]
    [InlineData("changed-pin", false)]
    [InlineData("gated", false)]
    [InlineData("incomplete-tree", false)]
    public async Task Guided_text_review_replans_only_exact_weights_without_attempting_a_companion_transfer(string scenario, bool allowed)
    {
        using var library = new IsolatedLibrary();
        const string model = "Qwen3-VL-8B-Instruct-Q4_K_M.gguf";
        const string projector = "mmproj-Qwen3-VL-8B-F16.gguf";
        byte[] weightBytes = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] projectorBytes = Enumerable.Repeat((byte)2, 64).ToArray();
        File.WriteAllBytes(Path.Combine(library.Root, model), weightBytes);
        var bodies = new Dictionary<string, byte[]> { [model] = weightBytes, [projector] = projectorBytes };
        var rows = bodies.Select(portion => (portion.Key, portion.Value)).ToArray();
        string listing = JsonSerializer.Serialize(new
        {
            id = "acme/split", sha = Revision, @private = false, gated = scenario == "gated",
            cardData = new { license = scenario == "changed-terms" ? "mit" : "apache-2.0" },
            siblings = rows.Select(row => new { rfilename = row.Key, size = row.Value.Length,
                lfs = new { size = row.Value.Length, oid = PublisherPin(row.Key, row.Value).Sha256 } })
        });
        using var handler = new PlanTransferHandler(listing, bodies, Task.CompletedTask, expectedListings: 1)
        { TreeJson = scenario == "incomplete-tree" ? Tree(new[] { (projector, projectorBytes) }) : Tree(rows) };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        const string set = "Qwen3-VL-8B-Instruct-Q4_K_M";
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Revision = Revision, Quantization = "Q4_K_M",
            SetName = set, Directory = string.Empty, PartCount = 1,
            ExpectedPublisherFiles = [PublisherPin(model, scenario == "changed-pin" ? projectorBytes : weightBytes)],
            LicenseEvidence = new() { MetadataStatus = ModelLicenseMetadataStatus.Declared,
                PublisherDeclaredLicense = "apache-2.0", MetadataObservedUtc = DateTime.UtcNow }
        };
        if (scenario == "extra-projector") request.ExpectedPublisherFiles!.Add(PublisherPin(projector, projectorBytes));
        if (allowed)
        {
            var review = await service.PlanGuidedTextWeightsAsync(request.RepoId, request.Quantization,
                CancellationToken.None, set, string.Empty, 1, grant);
            Assert.True(review.TextWeightsOnly);
            Assert.Equal("apache-2.0", review.TextWeightsPublisherDeclaredLicense);
            Assert.Null(review.Projector);
            Assert.Equal(model, Assert.Single(review.Parts).FileName);
            Assert.Empty(await service.StartPublisherPinnedDownloadPlanAsync(request, grant, CancellationToken.None, textWeightsOnly: true));
            Assert.Equal(1, handler.TreeCount);
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.StartPublisherPinnedDownloadPlanAsync(request, grant, CancellationToken.None, textWeightsOnly: true));

        Assert.Equal(0, handler.HeadCount);
        Assert.Equal(0, handler.TransferCount(model));
        Assert.Equal(0, handler.TransferCount(projector));
        Assert.False(File.Exists(Path.Combine(library.Root, projector)));
        Assert.Empty(service.List());
    }

    [Fact]
    public async Task Guided_text_transfer_does_not_consult_configured_token_or_adopt_legacy_job_or_partial()
    {
        using var library = new IsolatedLibrary();
        const string model = "text-Q4_K_M.gguf";
        byte[] body = [1, 2, 3];
        var rows = new[] { (model, body) };
        string listing = JsonSerializer.Serialize(new
        {
            id = "acme/split", sha = Revision, @private = false, gated = false,
            cardData = new { license = "apache-2.0" },
            siblings = rows.Select(row => new { rfilename = row.model, size = row.body.Length,
                lfs = new { size = row.body.Length, oid = PublisherPin(row.model, row.body).Sha256 } })
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PlanTransferHandler(listing, new Dictionary<string, byte[]> { [model] = body },
            release.Task, expectedListings: 1) { TreeJson = Tree(rows) };
        using var client = new HttpClient(handler);
        int reads = 0;
        var service = new ModelDownloadService(client, client, hubTokenProvider: () =>
        {
            Interlocked.Increment(ref reads);
            return "fixture-configured-model-token";
        });
        int initialReads = Volatile.Read(ref reads);
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        var request = new ModelDownloadPlanRequest
        {
            RepoId = "acme/split", Revision = Revision, Quantization = "Q4_K_M", SetName = "text-Q4_K_M",
            Directory = string.Empty, PartCount = 1, ExpectedPublisherFiles = [PublisherPin(model, body)],
            LicenseEvidence = new() { MetadataStatus = ModelLicenseMetadataStatus.Declared,
                PublisherDeclaredLicense = "apache-2.0", MetadataObservedUtc = DateTime.UtcNow }
        };
        string oldPartial = Path.Combine(library.Root, model + ".guided-part");
        byte[] oldBytes = [91, 92];
        File.WriteAllBytes(oldPartial, oldBytes);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ModelDownloadStatus? guided = null;
        ModelDownloadStatus? legacy = null;
        try
        {
            guided = Assert.Single(await service.StartPublisherPinnedDownloadPlanAsync(request, grant, timeout.Token, textWeightsOnly: true));
            await handler.FirstTransferPerPartStarted.WaitAsync(timeout.Token);
            Assert.Equal(0, handler.AuthorizedRequestCount);
            Assert.Equal(initialReads, Volatile.Read(ref reads));
            Assert.Equal(oldBytes, File.ReadAllBytes(oldPartial));

            legacy = Assert.Single(await service.StartPublisherPinnedDownloadPlanAsync(request, grant, timeout.Token));
            Assert.NotEqual(guided.Id, legacy.Id);
            Assert.True(handler.AuthorizedRequestCount > 0);
            release.TrySetResult();
            Assert.Equal("completed", (await WaitForTerminalAsync(service, guided.Id).WaitAsync(timeout.Token)).Status);
            Assert.Equal("failed", (await WaitForTerminalAsync(service, legacy.Id).WaitAsync(timeout.Token)).Status);
            Assert.Equal(1, handler.TransferCount(model));
            Assert.Equal(oldBytes, File.ReadAllBytes(oldPartial));
        }
        finally
        {
            release.TrySetResult();
            if (guided is not null) service.Cancel(guided.Id);
            if (legacy is not null) service.Cancel(legacy.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verified_plan_reuses_only_exact_existing_bytes(bool matching)
    {
        using var library = new IsolatedLibrary();
        byte[] body = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] existing = matching ? body : Enumerable.Repeat((byte)2, 64).ToArray();
        const string model = "text-Q4_K_M.gguf";
        string destination = Path.Combine(library.Root, model);
        File.WriteAllBytes(destination, existing);
        var handler = new PlanTransferHandler(Listing(new[] { (model, body) }),
            new Dictionary<string, byte[]> { [model] = body }, Task.CompletedTask, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        Task<IReadOnlyList<ModelDownloadStatus>> start =
            service.StartModelDownloadPlanAsync("acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision);
        if (matching) Assert.Empty(await start);
        else await Assert.ThrowsAsync<IOException>(() => start);
        Assert.Equal(existing, File.ReadAllBytes(destination));
        Assert.Equal(0, handler.TransferCount(model));
        Assert.Empty(service.List());
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("same-size-mismatch")]
    [InlineData("destination-race")]
    public async Task Verified_transfer_checks_publisher_digest_and_never_replaces_existing_bytes(string scenario)
    {
        using var library = new IsolatedLibrary();
        byte[] expected = Enumerable.Repeat((byte)1, 64).ToArray();
        byte[] different = Enumerable.Repeat((byte)2, 64).ToArray();
        const string model = "text-Q4_K_M.gguf";
        string destination = Path.Combine(library.Root, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PlanTransferHandler(Listing(new[] { (model, expected) }),
            new Dictionary<string, byte[]> { [model] = scenario == "same-size-mismatch" ? different : expected },
            release.Task, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        ModelDownloadStatus? started = null;
        try
        {
            started = Assert.Single(await service.StartModelDownloadPlanAsync(
                "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision));
            await handler.FirstTransferPerPartStarted.WaitAsync(TimeSpan.FromSeconds(10));
            if (scenario == "destination-race") File.WriteAllBytes(destination, different);
            release.TrySetResult();
            ModelDownloadStatus terminal = await WaitForTerminalAsync(service, started.Id);
            Assert.Equal(scenario == "intact" ? "completed" : "failed", terminal.Status);
            if (scenario == "intact")
            {
                Assert.Equal("verified", terminal.VerificationStatus);
                Assert.Equal(expected, File.ReadAllBytes(destination));
            }
            else if (scenario == "destination-race") Assert.Equal(different, File.ReadAllBytes(destination));
            else Assert.False(File.Exists(destination));
        }
        finally
        {
            release.TrySetResult();
            if (started is not null) await WaitForTerminalAsync(service, started.Id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_contradiction_on_the_last_shard_blocks_every_transfer(bool mismatchedHash)
    {
        using var library = new IsolatedLibrary();
        const string firstName = "split-Q4_K_M-00001-of-00002.gguf";
        const string secondName = "split-Q4_K_M-00002-of-00002.gguf";
        byte[] first = { 1, 2, 3 };
        byte[] second = { 4, 5, 6 };
        var handler = new PlanTransferHandler(Listing(new[] { (firstName, first), (secondName, second) }),
            new Dictionary<string, byte[]> { [firstName] = first, [secondName] = second },
            Task.CompletedTask, expectedListings: 1)
        {
            HeadMismatchFile = secondName,
            MismatchHash = mismatchedHash
        };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision));
        Assert.Equal(0, handler.TransferCount(firstName));
        Assert.Equal(0, handler.TransferCount(secondName));
        Assert.Empty(service.List());
    }

    [Fact]
    public async Task Cancellation_before_all_head_preflight_finishes_queues_no_weights()
    {
        using var library = new IsolatedLibrary();
        byte[] first = { 1, 2, 3 };
        byte[] second = { 4, 5, 6 };
        const string firstName = "split-Q4_K_M-00001-of-00002.gguf";
        const string secondName = "split-Q4_K_M-00002-of-00002.gguf";
        var handler = new PlanTransferHandler(Listing(new[] { (firstName, first), (secondName, second) }),
            new Dictionary<string, byte[]> { [firstName] = first, [secondName] = second },
            Task.CompletedTask, expectedListings: 1) { HeadBlockedFile = secondName };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        using var stop = new CancellationTokenSource();
        Task<IReadOnlyList<ModelDownloadStatus>> work = service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, stop.Token, expectedRevision: Revision);
        await handler.BlockedHeadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(service.List());
        Assert.Equal(0, handler.TransferCount(firstName));
        Assert.Equal(0, handler.TransferCount(secondName));
    }

    [Theory]
    [InlineData("changed_hash")]
    [InlineData("changed_size")]
    [InlineData("changed_path_case")]
    [InlineData("extra_part")]
    [InlineData("unexpected_projector")]
    public async Task Publisher_pinned_start_refuses_a_same_revision_inventory_change_before_preflight(string change)
    {
        using var library = new IsolatedLibrary();
        const string firstName = "Qwen3-VL-8B-Q4_K_M-00001-of-00002.gguf";
        const string secondName = "Qwen3-VL-8B-Q4_K_M-00002-of-00002.gguf";
        const string projector = "mmproj-Qwen3-VL-8B-F16.gguf";
        var firstPath = "Q4_K_M/" + firstName;
        var secondPath = "Q4_K_M/" + secondName;
        byte[] first = [1, 2, 3];
        byte[] second = [4, 5, 6];
        var listed = new List<(string Path, byte[] Body)> { (firstPath, first), (secondPath, second) };
        var expected = new List<RecommendedModelPublisherFile> { PublisherPin(firstPath, first), PublisherPin(secondPath, second) };
        switch (change)
        {
            case "changed_hash": expected[1].Sha256 = new string('a', 64); break;
            case "changed_size": expected[1].SizeBytes++; break;
            case "changed_path_case": expected[1].Path = secondPath.ToLowerInvariant(); break;
            case "extra_part": expected.RemoveAt(1); break;
            case "unexpected_projector": listed.Add((projector, [7, 8, 9])); break;
        }
        var handler = new PlanTransferHandler(Listing(listed),
            listed.ToDictionary(item => Path.GetFileName(item.Path), item => item.Body, StringComparer.Ordinal),
            Task.CompletedTask, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision, expectedPublisherFiles: expected));

        Assert.Contains("publisher file set changed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, handler.ListingCount);
        Assert.Equal(0, handler.HeadCount);
        Assert.Equal(0, service.PlanStartSlotCountForTests);
        Assert.Empty(service.List());
        Assert.Empty(Directory.GetFiles(library.Root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publisher_pinned_start_requires_complete_tree_before_any_preflight(bool completeTree)
    {
        using var library = new IsolatedLibrary();
        const string firstName = "split-Q4_K_M-00001-of-00002.gguf";
        const string secondName = "split-Q4_K_M-00002-of-00002.gguf";
        var firstPath = "Q4_K_M/" + firstName;
        var secondPath = "Q4_K_M/" + secondName;
        byte[] first = [1, 2, 3];
        byte[] second = [4, 5, 6];
        var handler = new PlanTransferHandler(Listing(new[] { (firstPath, first), (secondPath, second) }),
            new Dictionary<string, byte[]> { [firstName] = first, [secondName] = second },
            Task.CompletedTask, expectedListings: 1)
        {
            TreeJson = completeTree ? Tree([(firstPath, first), (secondPath, second)]) : Tree([(firstPath, first)])
        };
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);

        Task<IReadOnlyList<ModelDownloadStatus>> start = service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision,
            expectedPublisherFiles: [PublisherPin(secondPath, second), PublisherPin(firstPath, first)]);
        if (!completeTree)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => start);
            Assert.Equal(0, handler.HeadCount);
            Assert.Equal(0, handler.TransferCount(firstName));
            Assert.Equal(0, handler.TransferCount(secondName));
            Assert.Equal(0, service.PlanStartSlotCountForTests);
            Assert.Empty(service.List());
            Assert.Empty(Directory.GetFiles(library.Root));
            Assert.Equal(1, handler.TreeCount);
            return;
        }
        IReadOnlyList<ModelDownloadStatus> jobs = await start;

        Assert.Equal(2, jobs.Count);
        foreach (ModelDownloadStatus job in jobs)
            Assert.Equal("completed", (await WaitForTerminalAsync(service, job.Id)).Status);
        Assert.Equal(1, handler.ListingCount);
        Assert.Equal(1, handler.TreeCount);
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(library.Root, firstName)));
        Assert.Equal(second, File.ReadAllBytes(Path.Combine(library.Root, secondName)));
    }

    [Fact]
    public async Task An_empty_or_duplicate_publisher_inventory_is_refused_before_network()
    {
        using var library = new IsolatedLibrary();
        var handler = new PlanTransferHandler(Listing(Array.Empty<(string Path, byte[] Body)>()),
            new Dictionary<string, byte[]>(), Task.CompletedTask, expectedListings: 1);
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client, client);
        var first = PublisherPin("Q4_K_M/model.gguf", [1, 2, 3]);
        var duplicate = PublisherPin("q4_k_m/MODEL.gguf", [1, 2, 3]);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision, expectedPublisherFiles: []));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartModelDownloadPlanAsync(
            "acme/split", "Q4_K_M", null, CancellationToken.None, expectedRevision: Revision, expectedPublisherFiles: [first, duplicate]));

        Assert.Equal(0, handler.ListingCount);
        Assert.Equal(0, service.PlanStartSlotCountForTests);
        Assert.Empty(service.List());
    }

    private static RecommendedModelPublisherFile PublisherPin(string path, byte[] bytes) => new()
    {
        Path = path,
        SizeBytes = bytes.Length,
        Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
    };

    [Theory]
    [InlineData("resume")]
    [InlineData("still-mismatched")]
    [InlineData("manifest-mismatch")]
    [InlineData("concurrent")]
    [InlineData("proof-paused")]
    [InlineData("retired")]
    [InlineData("initial-success")]
    [InlineData("typed-success")]
    [InlineData("typed-concurrent")]
    [InlineData("typed-stale-attempt")]
    [InlineData("typed-failed-retry")]
    [InlineData("typed-revision-changed")]
    [InlineData("typed-filename-changed")]
    [InlineData("typed-job-changed")]
    [InlineData("typed-already-completed")]
    [InlineData("typed-retired")]
    [InlineData("typed-gaming")]
    public async Task Landed_guided_split_verification_does_not_restart_the_transfer(string scenario)
    {
        using var library = new IsolatedLibrary();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const string firstName = "fixture-Q4_K_M-00001-of-00002.gguf";
        const string lastName = "fixture-Q4_K_M-00002-of-00002.gguf";
        byte[] firstBytes = [1, 2, 3];
        byte[] lastBytes = [4, 5, 6, 7];
        var files = new[] { (firstName, firstBytes), (lastName, lastBytes) };
        string firstPath = Path.Combine(library.Root, firstName);
        File.WriteAllBytes(firstPath, firstBytes);
        DateTime firstStamp = File.GetLastWriteTimeUtc(firstPath);
        DateTime deposited = DateTime.UtcNow;
        ModelDownloadProvenance FirstRecord(string license) => new()
        {
            RepoId = "acme/split", Revision = Revision, RepoFilePath = firstName,
            ModelCardUrl = $"https://huggingface.co/acme/split/tree/{Revision}",
            PinnedSourceUrl = $"https://huggingface.co/acme/split/resolve/{Revision}/{firstName}",
            SizeBytes = firstBytes.Length, FileLastWriteUtc = firstStamp,
            CompletedUtc = deposited, MetadataObservedUtc = deposited,
            LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = license,
            IntegrityStatus = "verified", ExpectedSha256 = PublisherPin(firstName, firstBytes).Sha256,
            ComputedSha256 = PublisherPin(firstName, firstBytes).Sha256
        };
        ModelDownloadProvenanceManifestStore.Upsert(library.Root, firstName, FirstRecord("mit"));
        string listing = JsonSerializer.Serialize(new
        {
            id = "acme/split", sha = Revision, @private = false, gated = false,
            cardData = new { license = "mit" }, pipeline_tag = "text-generation",
            siblings = files.Select(file => new
            {
                rfilename = file.Item1, size = file.Item2.Length,
                lfs = new { size = file.Item2.Length, oid = PublisherPin(file.Item1, file.Item2).Sha256 }
            })
        });
        using var handler = new PlanTransferHandler(listing, new Dictionary<string, byte[]> { [lastName] = lastBytes },
            Task.CompletedTask, expectedListings: 1) { TreeJson = Tree(files) };
        using var client = new HttpClient(handler);
        var completion = new SplitCallbacks();
        int proofs = 0;
        var rechecking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRecheck = new ManualResetEventSlim();
        bool gaming = false;
        var service = new ModelDownloadService(client, client, completionHandler: completion)
        {
            GamingActive = () => gaming,
            BeforeLandedSplitVerificationForTests = () =>
            {
                int proof = Interlocked.Increment(ref proofs);
                if (proof == 1 && scenario is not ("initial-success" or "typed-already-completed"))
                {
                    File.WriteAllBytes(firstPath, [8, 8, 8]);
                    File.SetLastWriteTimeUtc(firstPath, firstStamp);
                }
                else if (proof == 2 && scenario is "concurrent" or "proof-paused" or "typed-concurrent")
                {
                    rechecking.TrySetResult();
                    releaseRecheck.Wait(timeout.Token);
                }
            }
        };
        var internet = new InternetSettingsService(Path.Combine(library.Root, "internet"));
        internet.SetEnabled(true);
        var grant = RuntimeDependencyInternetAdmission.Capture(internet)!;
        var job = Assert.Single(await service.StartPublisherPinnedDownloadPlanAsync(new()
        {
            RepoId = "acme/split", Revision = Revision, SetName = "fixture-Q4_K_M",
            Quantization = "Q4_K_M", Directory = string.Empty, PartCount = 2,
            ExpectedPublisherFiles = [PublisherPin(firstName, firstBytes), PublisherPin(lastName, lastBytes)],
            LicenseEvidence = new() { MetadataStatus = ModelLicenseMetadataStatus.Declared,
                PublisherDeclaredLicense = "mit", MetadataObservedUtc = DateTime.UtcNow }
        }, grant, timeout.Token, textWeightsOnly: true));
        await WaitForProofAsync(scenario is ("initial-success" or "typed-already-completed") ? "completed" : "paused");
        if (scenario is "initial-success" or "typed-already-completed")
        {
            Assert.Equal(1, completion.Completed);
            if (scenario == "typed-already-completed")
            {
                Assert.Null(LandedSplitVerificationRequest.Observe(service.Get(job.Id)!));
                Assert.Null(await service.RequestLandedSplitVerificationAsync(new(job.Id, job.FileName, Revision, 0), timeout.Token));
                Assert.Equal(1, proofs);
            }
            return;
        }

        Assert.Equal(0, await service.ResumeGamingPausedAsync(timeout.Token));
        Assert.Equal("paused", service.Get(job.Id)!.Status);
        if (scenario != "still-mismatched")
        {
            File.WriteAllBytes(firstPath, firstBytes);
            File.SetLastWriteTimeUtc(firstPath, firstStamp);
        }
        if (scenario == "manifest-mismatch")
            ModelDownloadProvenanceManifestStore.Upsert(library.Root, firstName, FirstRecord("apache-2.0"));

        int priorHeads = handler.HeadCount;
        int priorTrees = handler.TreeCount;
        int priorListings = handler.ListingCount;
        if (scenario.StartsWith("typed-", StringComparison.Ordinal))
        {
            var intent = LandedSplitVerificationRequest.Observe(service.Get(job.Id)!)!;
            Assert.Equal(0, intent.ObservedAttempt);
            Assert.False(service.Get(job.Id)!.SplitVerificationChecking);
            if (scenario is "typed-stale-attempt" or "typed-revision-changed" or "typed-filename-changed" or "typed-job-changed" or "typed-gaming")
            {
                gaming = scenario == "typed-gaming";
                LandedSplitVerificationRequest wrong = scenario switch
                {
                    "typed-stale-attempt" => intent with { ObservedAttempt = 1 },
                    "typed-revision-changed" => intent with { Revision = new string('b', 40) },
                    "typed-filename-changed" => intent with { FileName = firstName },
                    "typed-job-changed" => intent with { DownloadId = Guid.NewGuid().ToString("N") },
                    _ => intent
                };
                Assert.Null(await VerifyAsync(wrong));
                Assert.Equal("paused", service.Get(job.Id)!.Status);
                Assert.Equal(1, proofs);
            }
            else if (scenario == "typed-retired")
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
                await Assert.ThrowsAsync<InvalidOperationException>(() => VerifyAsync(intent));
                Assert.Equal(1, proofs);
            }
            else
            {
                if (scenario == "typed-failed-retry")
                    File.WriteAllBytes(firstPath, [8, 8, 8]);
                var receipt = await VerifyAsync(intent);
                Assert.True(receipt!.Confirms(intent));
                if (scenario == "typed-concurrent")
                {
                    try
                    {
                        await rechecking.Task.WaitAsync(timeout.Token);
                        Assert.True(service.Get(job.Id)!.SplitVerificationChecking);
                        Assert.Null(await VerifyAsync(intent));
                    }
                    finally { releaseRecheck.Set(); }
                }
                await WaitForProofAsync(scenario == "typed-failed-retry" ? "paused" : ModelDownloadStatus.VerifiedExisting);
                Assert.Null(await VerifyAsync(intent));
                Assert.False(service.Get(job.Id)!.SplitVerificationChecking);
                if (scenario == "typed-failed-retry")
                {
                    var second = LandedSplitVerificationRequest.Observe(service.Get(job.Id)!)!;
                    Assert.Equal(1, second.ObservedAttempt);
                    File.WriteAllBytes(firstPath, firstBytes);
                    File.SetLastWriteTimeUtc(firstPath, firstStamp);
                    Assert.True((await VerifyAsync(second))!.Confirms(second));
                    await WaitForProofAsync(ModelDownloadStatus.VerifiedExisting);
                    Assert.Equal(3, proofs);
                }
                else Assert.Equal(2, proofs);
            }
        }
        else if (scenario == "retired")
        {
            internet.SetEnabled(false);
            internet.SetEnabled(true);
            await Assert.ThrowsAsync<InvalidOperationException>(ResumeAsync);
        }
        else
        {
            ModelDownloadStatus resumed = await ResumeAsync();
            Assert.Equal(job.Id, resumed.Id);
            if (scenario is "concurrent" or "proof-paused" or "typed-concurrent")
            {
                try
                {
                    await rechecking.Task.WaitAsync(timeout.Token);
                    if (scenario == "concurrent") await Assert.ThrowsAsync<InvalidOperationException>(ResumeAsync);
                    else Assert.True(service.Pause(job.Id));
                }
                finally { releaseRecheck.Set(); }
            }
            await WaitForProofAsync(scenario is "resume" or "concurrent" ? ModelDownloadStatus.VerifiedExisting : "paused");
            Assert.True(service.Get(job.Id)!.VerificationOnly);
            Assert.Equal(2, proofs);
        }
        Assert.Equal(0, completion.Completed);
        Assert.Equal(1, handler.TransferCount(lastName));
        Assert.Equal(0, handler.TransferCount(firstName));
        Assert.Equal(priorHeads, handler.HeadCount);
        Assert.Equal(priorTrees, handler.TreeCount);
        Assert.Equal(priorListings, handler.ListingCount);
        Assert.Equal(lastBytes, File.ReadAllBytes(Path.Combine(library.Root, lastName)));

        Task<LandedSplitVerificationAccepted?> VerifyAsync(LandedSplitVerificationRequest review) =>
            service.RequestLandedSplitVerificationAsync(review, timeout.Token);

        Task<ModelDownloadStatus> ResumeAsync() =>
            service.CreateDownloadAsync(new() { ResumeFromDownloadId = job.Id }, timeout.Token);

        async Task WaitForProofAsync(string expected)
        {
            while (service.Get(job.Id)?.Status is "queued" or "downloading" or "retrying")
                await Task.Delay(10, timeout.Token);
            Assert.Equal(expected, service.Get(job.Id)!.Status);
        }
    }

    private sealed class SplitCallbacks : IModelDownloadCompletionHandler
    {
        public int Completed;
        public void OnGgufDownloaded(string localPath, string label) => Interlocked.Increment(ref Completed);
    }

    private static async Task<ModelDownloadStatus> WaitForTerminalAsync(ModelDownloadService service, string id)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ModelDownloadStatus? status = service.Get(id);
            if (status != null && status.Status is "completed" or "failed" or "cancelled") return status;
            await Task.Delay(20);
        }
        throw new TimeoutException("A split-plan download did not reach a terminal state.");
    }

    private static string Listing(IEnumerable<(string Path, byte[] Body)> files) =>
        JsonSerializer.Serialize(new
        {
            id = "acme/split",
            sha = Revision,
            siblings = files.Select(file => new
            {
                rfilename = file.Path,
                size = file.Body.Length,
                lfs = new { size = file.Body.Length, oid = Convert.ToHexString(SHA256.HashData(file.Body)).ToLowerInvariant() }
            })
        });

    private static string Tree(IEnumerable<(string Path, byte[] Body)> files) =>
        JsonSerializer.Serialize(files.Select(file => new
        {
            type = "file", path = file.Path, size = file.Body.Length,
            lfs = new { size = file.Body.Length, oid = Convert.ToHexString(SHA256.HashData(file.Body)).ToLowerInvariant() }
        }));

    private sealed class PlanTransferHandler(
        string listing,
        IReadOnlyDictionary<string, byte[]> bodies,
        Task releaseTransfers,
        int expectedListings = 2) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _bothListings = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstTransferPerPart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, int> _transferCounts = new(StringComparer.Ordinal);
        private readonly int _expectedListings = expectedListings;
        private int _listingCount;
        private int _headCount;
        private int _treeCount;
        private int _authorizedRequestCount;

        public int ListingCount => Volatile.Read(ref _listingCount);
        public int HeadCount => Volatile.Read(ref _headCount);
        public int TreeCount => Volatile.Read(ref _treeCount);
        public int AuthorizedRequestCount => Volatile.Read(ref _authorizedRequestCount);
        public string? TreeJson { get; set; }

        public Task FirstTransferPerPartStarted => _firstTransferPerPart.Task;
        public string? HeadMismatchFile { get; set; }
        public bool MismatchHash { get; set; }
        public string? HeadBlockedFile { get; set; }
        public TaskCompletionSource BlockedHeadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int TransferCount(string fileName) => _transferCounts.TryGetValue(fileName, out int count) ? count : 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is not null) Interlocked.Increment(ref _authorizedRequestCount);
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models/acme/split/tree/" + Revision)
            {
                Interlocked.Increment(ref _treeCount);
                return TreeJson is { } tree
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent(tree, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.StartsWith("/api/models/", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _listingCount) >= _expectedListings) _bothListings.TrySetResult();
                await _bothListings.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listing, Encoding.UTF8, "application/json")
                };
            }

            string fileName = Path.GetFileName(path);
            if (!bodies.TryGetValue(fileName, out byte[]? body))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (request.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref _headCount);
                if (fileName == HeadBlockedFile)
                {
                    BlockedHeadStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
                bool contradicts = fileName == HeadMismatchFile;
                head.Content.Headers.ContentLength = contradicts && !MismatchHash ? body.Length + 1 : body.Length;
                if (contradicts && MismatchHash) head.Headers.TryAddWithoutValidation("X-Linked-ETag", new string('f', 64));
                return head;
            }

            if (request.Method != HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            _transferCounts.AddOrUpdate(fileName, 1, static (_, count) => count + 1);
            if (bodies.Keys.All(name => TransferCount(name) > 0)) _firstTransferPerPart.TrySetResult();
            await releaseTransfers.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }

    private sealed class IsolatedLibrary : IDisposable
    {
        private readonly IDisposable _scope;

        public IsolatedLibrary()
        {
            Root = Path.Combine(Path.GetTempPath(), "parux-plan-dedupe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _scope = ModelDownloadService.UseModelsDirectoryForTests(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            _scope.Dispose();
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
