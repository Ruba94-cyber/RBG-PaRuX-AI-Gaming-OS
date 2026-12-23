using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupQueueAndCalibrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-c-tests-" + Guid.NewGuid().ToString("N"));

    public MediaSetupQueueAndCalibrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---- C1: MediaSetupService FIFO queue & shared ComfyUI -----------------------------------------------------

    [Theory]
    [InlineData("offline")]
    [InlineData("retired-listing")]
    [InlineData("retired-child")]
    [InlineData("interrupted")]
    [InlineData("cancelled")]
    [InlineData("wrong-child")]
    [InlineData("already-installed")]
    [InlineData("gaming")]
    [InlineData("gaming-after-listing")]
    [InlineData("no-compatible-asset")]
    [InlineData("completed")]
    public async Task Guided_comfy_stage_never_rebinds_permission_or_cancels_when_ownership_is_unconfirmed(string scenario)
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(_dir);
        internet.SetEnabled(scenario != "offline");
        CancellationToken original = internet.SwitchOffToken;
        void EnterGaming() => File.WriteAllText(LocalAiPaths.GameMarkerFile, "{}");
        if (scenario == "gaming") EnterGaming();
        int listings = 0, admissions = 0, delays = 0;
        bool installed = scenario == "already-installed";
        RuntimeDependencyInternetAdmission? listedAdmission = null;
        var cancels = new List<string>();
        var childDelayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
            internet: internet)
        {
            PlanOverride = (_, _) => FakeComfyPlan(installed),
            ComfyInstallOverride = new(
                (admission, _) =>
                {
                    listings++;
                    listedAdmission = admission;
                    Assert.Equal(original, admission.Epoch);
                    if (scenario == "gaming-after-listing") EnterGaming();
                    if (scenario == "retired-listing")
                    {
                        internet.SetEnabled(false);
                        internet.SetEnabled(true);
                    }
                    return Task.FromResult(new List<RuntimeBuildOption>
                    {
                        new() { Backend = "media-comfyui", Tag = "v1", Variant = scenario == "no-compatible-asset" ? "amd" : "nvidia",
                            AssetSizeBytes = 1, Recommended = scenario != "no-compatible-asset" }
                    });
                },
                (request, admission) =>
                {
                    admissions++;
                    Assert.Same(listedAdmission, admission);
                    Assert.Equal("v1", request.Tag);
                    return new RuntimeInstallStatus { Id = "owned-child" };
                },
                id =>
                {
                    Assert.Equal("owned-child", id);
                    if (scenario == "completed") installed = true;
                    return new RuntimeInstallStatus
                    {
                        Id = scenario == "wrong-child" ? "another-child" : id,
                        Stage = scenario switch
                        {
                            "interrupted" => "interrupted",
                            "completed" => "completed",
                            _ => "downloading"
                        }
                    };
                },
                id => { cancels.Add(id); return true; },
                async token =>
                {
                    delays++;
                    childDelayed.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                })
        };
        service.Start("image"); // Exercise the non-discovery legacy start, too.
        if (scenario is "retired-child" or "cancelled")
        {
            await childDelayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario == "cancelled") service.Cancel("image");
            else
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
            }
        }
        await WaitForSetupDrainAsync(service);

        Assert.Equal(scenario is "offline" or "already-installed" or "gaming" ? 0 : 1, listings);
        Assert.Equal(scenario is "offline" or "retired-listing" or "already-installed" or "gaming" or "gaming-after-listing" or "no-compatible-asset" ? 0 : 1, admissions);
        Assert.Equal(scenario is "retired-child" or "cancelled" ? 1 : 0, delays);
        Assert.Equal(scenario == "cancelled" ? new[] { "owned-child" } : Array.Empty<string>(), cancels);
        MediaSetupStatus status = service.GetStatus("image");
        Assert.Equal(scenario switch { "completed" or "already-installed" => "completed", "cancelled" => "cancelled", _ => "failed" }, status.State);
        if (scenario is "gaming" or "gaming-after-listing") Assert.Contains("Gaming Mode", status.Message);
        if (scenario == "no-compatible-asset") Assert.Contains("Runtime Manager", status.Message);
        if (scenario == "interrupted") Assert.Contains("resume it explicitly", status.Message);
        if (scenario is "offline" or "retired-listing" or "retired-child")
            Assert.Contains("Internet permission changed", status.Message);
    }

    [Fact]
    public async Task Queued_comfy_stage_cannot_borrow_reenabled_permission()
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(_dir);
        internet.SetEnabled(true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int listings = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
            internet: internet)
        {
            PlanOverride = (type, _) => type == "music" ? ReadyMusicPlan("fixture") : FakeComfyPlan(false),
            MusicVerifyOverride = async (stamp, token) => { await release.Task.WaitAsync(token); return stamp; },
            ComfyInstallOverride = new(
                (_, _) => { listings++; return Task.FromResult(new List<RuntimeBuildOption>()); },
                (_, _) => throw new InvalidOperationException("No child should be admitted."),
                _ => null, _ => false, _ => Task.CompletedTask)
        };
        service.Start("music", discover: true, verifyOnly: true);
        try
        {
            Assert.Equal("queued", service.Start("image").State);
            internet.SetEnabled(false);
            internet.SetEnabled(true);
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);
        Assert.Equal(0, listings);
        Assert.Equal("failed", service.GetStatus("image").State);
        Assert.Contains("Internet permission changed", service.GetStatus("image").Message);
    }

    private static MediaSetupPlan FakeComfyPlan(bool installed) => new(
        [new MediaSetupStep(MediaSetupPlanner.ComfyStepId, "ComfyUI fixture",
            installed ? MediaSetupStepState.Done : MediaSetupStepState.Pending, 0, "Inert fixture")]);

    [Theory]
    [InlineData("stable")]
    [InlineData("changed")]
    [InlineData("cancelled")]
    public async Task Explicit_music_verification_is_offline_and_receipt_depends_on_its_inventory(string outcome)
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string stamp = "present";
        int checks = 0;
        var internet = new InternetSettingsService(_dir);
        internet.SetEnabled(false);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (_, _) => ReadyMusicPlan(Volatile.Read(ref stamp)),
            MusicVerifyOverride = async (expected, ct) =>
            {
                Interlocked.Increment(ref checks);
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return expected;
            }
        };

        Assert.True(service.GetStatus("music", discover: true).InventoryReady);
        Assert.False(service.GetStatus("music", discover: true).Ready);
        Assert.Equal(0, Volatile.Read(ref checks));
        service.Start("music", discover: true); // Install/setup route does not verify an existing model.
        await WaitForSetupDrainAsync(service);
        Assert.Equal(0, Volatile.Read(ref checks));
        Assert.False(service.GetStatus("music", discover: true).Ready);

        service.Start("music", discover: true, verifyOnly: true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.GetStatus("music", discover: true).Ready);
            if (outcome == "changed") Volatile.Write(ref stamp, "replacement");
            if (outcome == "cancelled") service.Cancel("music");
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);

        Assert.Equal(1, Volatile.Read(ref checks));
        MediaSetupStatus status = service.GetStatus("music", discover: true);
        Assert.Equal(outcome switch { "stable" => "completed", "changed" => "failed", _ => "cancelled" }, status.State);
        Assert.Equal(outcome == "stable", status.Ready);
        Assert.Equal(outcome == "stable", service.GetStatus("music").Ready);
        if (outcome == "stable")
        {
            Volatile.Write(ref stamp, "later replacement");
            Assert.False(service.GetStatus("music", discover: true).Ready);
            Volatile.Write(ref stamp, "present");
            Assert.False(service.GetStatus("music", discover: true).Ready);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_music_checkpoint_can_be_verified_offline_before_the_runtime_is_installed(bool sameAfterInstall)
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        bool installed = false, checkpointPresent = true;
        int verificationCalls = 0, setupCalls = 0;
        string? stamp = "original";
        var internet = new InternetSettingsService(_dir);
        internet.SetEnabled(false);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
            internet: internet)
        {
            PlanOverride = (_, _) =>
            {
                MusicCheckpointInventory checkpoint = checkpointPresent
                    ? MusicCheckpointInventory.ExpectedSize : MusicCheckpointInventory.Missing;
                return MediaSetupPlanner.WithMusicVerification(MediaSetupPlanner.PlanMusic(installed, checkpoint), checkpoint, stamp);
            },
            MusicVerifyOverride = (expected, _) =>
            {
                Interlocked.Increment(ref verificationCalls);
                Assert.Equal("original", expected);
                return Task.FromResult(expected);
            },
            StepOverride = (step, _, _) =>
            {
                Assert.Equal(MediaSetupPlanner.ComfyStepId, step.Id);
                Interlocked.Increment(ref setupCalls);
                if (!sameAfterInstall) stamp = "replacement";
                installed = true; // Fixture observation; no installer is run.
                return Task.CompletedTask;
            }
        };

        MediaSetupStatus before = service.GetStatus("music", discover: true);
        Assert.Null(before.LocalMusicCheckpointVerifiedUtc);
        Assert.False(before.InventoryReady);
        Assert.False(before.Ready);

        service.Start("music", discover: true, verifyOnly: true);
        await WaitForSetupDrainAsync(service);
        Assert.Equal(1, verificationCalls);
        Assert.True(before.LocalMusicCheckpointVerificationAvailable);
        Assert.Equal(0, setupCalls);
        MediaSetupStatus checkedFile = service.GetStatus("music");
        Assert.NotNull(checkedFile.LocalMusicCheckpointVerifiedUtc);
        Assert.False(checkedFile.InventoryReady);
        Assert.False(checkedFile.Ready);

        service.Start("music"); // Fixture simulates explicitly installing only ComfyUI afterwards.
        await WaitForSetupDrainAsync(service);
        MediaSetupStatus afterInstall = service.GetStatus("music");
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, verificationCalls);
        Assert.True(afterInstall.InventoryReady);
        Assert.Equal(sameAfterInstall, afterInstall.Ready);
        Assert.Equal(sameAfterInstall ? checkedFile.LocalMusicCheckpointVerifiedUtc : null,
            afterInstall.LocalMusicCheckpointVerifiedUtc);
        if (sameAfterInstall)
        {
            checkpointPresent = false;
            Assert.Null(service.GetStatus("music").LocalMusicCheckpointVerifiedUtc);
            checkpointPresent = true;
            Assert.Null(service.GetStatus("music").LocalMusicCheckpointVerifiedUtc);
            Assert.False(service.GetStatus("music").Ready);
        }
    }

    [Fact]
    public async Task Music_receipt_from_after_the_inventory_observation_is_not_exposed()
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        DateTime? observed = null;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (_, _) => ReadyMusicPlan("same-inventory"),
            MusicVerifyOverride = (expected, _) => Task.FromResult(expected),
            MusicStatusObservationClock = () => observed ?? DateTime.UtcNow
        };

        service.Start("music", discover: true, verifyOnly: true);
        await WaitForSetupDrainAsync(service);
        MediaSetupStatus checkedFile = service.GetStatus("music", discover: true);
        DateTime receipt = Assert.IsType<DateTime>(checkedFile.LocalMusicCheckpointVerifiedUtc);
        Assert.True(checkedFile.Ready);

        // A slow poll started before the receipt, or wall clock moved back.
        // The same inventory alone cannot reveal evidence from its future.
        observed = receipt.AddTicks(-1);
        MediaSetupStatus earlier = service.GetStatus("music", discover: true);
        Assert.False(earlier.Ready);
        Assert.True(earlier.InventoryReady);
        Assert.Null(earlier.LocalMusicCheckpointVerifiedUtc);
        observed = DateTime.SpecifyKind(receipt, DateTimeKind.Unspecified);
        Assert.Null(service.GetStatus("music", discover: true).LocalMusicCheckpointVerifiedUtc);

        observed = receipt;
        Assert.Equal(receipt, service.GetStatus("music", discover: true).LocalMusicCheckpointVerifiedUtc);
        Assert.True(service.GetStatus("music", discover: true).Ready);
    }

    [Fact]
    public async Task Queued_music_verify_refuses_replaced_inventory_without_hashing_another_file()
    {
        using IDisposable localState = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string stamp = "original";
        int musicChecks = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => type == "music" ? ReadyMusicPlan(Volatile.Read(ref stamp))
                : GuidedCheckpointFixture(type),
            StepOverride = (_, _, ct) => release.Task.WaitAsync(ct),
            MusicVerifyOverride = (expected, _) =>
            {
                Interlocked.Increment(ref musicChecks);
                return Task.FromResult(expected);
            }
        };

        service.Start("image");
        try
        {
            Assert.Equal("queued", service.Start("music", discover: true, verifyOnly: true).State);
            Volatile.Write(ref stamp, "replacement");
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);
        Assert.Equal("failed", service.GetStatus("music", discover: true).State);
        Assert.False(service.GetStatus("music", discover: true).Ready);
        Assert.Equal(0, Volatile.Read(ref musicChecks));
    }

    private static MediaSetupPlan ReadyMusicPlan(string stamp) => MediaSetupPlanner.WithMusicVerification(
        MediaSetupPlanner.PlanMusic(true, MusicCheckpointInventory.ExpectedSize), MusicCheckpointInventory.ExpectedSize, stamp);

    [Fact]
    public void Polling_installed_speech_packages_does_not_claim_model_verification()
    {
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (_, _) => MediaSetupPlanner.PlanSpeech(sttInstalled: true, ttsInstalled: true)
        };
        MediaSetupStatus status = service.GetStatus("speech");
        Assert.Equal("completed", status.State);
        Assert.True(status.Ready);
        Assert.Contains("packages are installed", status.Message);
        Assert.Contains("not verified", status.Message);
        Assert.Contains("does not download", Assert.Single(status.Steps).Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Threed_poll_never_hashes_and_an_explicit_check_requires_unchanged_inventory(bool changeDuringCheck)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string stamp = new('a', 64);
        int verified = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            ThreedInventoryOverride = _ => Task.FromResult(new ThreedEngineStatus
            {
                Installed = true, DepthCacheDetected = true, DepthInventoryStamp = Volatile.Read(ref stamp)
            }),
            ThreedVerifyOverride = async ct =>
            {
                Interlocked.Increment(ref verified);
                entered.TrySetResult();
                await permit.Task.WaitAsync(ct);
                if (changeDuringCheck) Volatile.Write(ref stamp, new string('b', 64));
                return true;
            }
        };

        MediaSetupStatus status = service.GetStatus("3d", discover: true);
        Assert.True(status.InventoryReady);
        Assert.False(status.Ready);
        Assert.False(service.GetStatus("3d").Ready);
        Assert.Equal(0, Volatile.Read(ref verified));

        service.Start("3d", discover: true); // A setup/download route may not hash existing files.
        for (int i = 0; i < 100 && service.IsBusy; i++) await Task.Delay(20);
        Assert.False(service.IsBusy);
        Assert.False(service.GetStatus("3d").Ready);
        Assert.Equal(0, Volatile.Read(ref verified));

        try
        {
            service.Start("3d", discover: true, verifyOnly: true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.GetStatus("3d").Ready);
            Assert.Equal(1, Volatile.Read(ref verified));
        }
        finally { permit.TrySetResult(); }
        for (int i = 0; i < 100 && service.IsBusy; i++) await Task.Delay(20);

        Assert.False(service.IsBusy);
        status = service.GetStatus("3d", discover: true);
        Assert.Equal(changeDuringCheck ? "failed" : "completed", status.State);
        Assert.Equal(!changeDuringCheck, status.Ready);
        Assert.Equal(!changeDuringCheck, service.GetStatus("3d").Ready);
        Assert.Equal(1, Volatile.Read(ref verified));
        Assert.Null(status.CompanionsVerifiedUtc); // This is not a ComfyUI receipt.
    }

    [Fact]
    public async Task Guided_setup_rejects_a_checkpoint_changed_while_queued_before_doing_any_work_for_it()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string digest = new('a', 64);
        int videoSteps = 0;
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(MediaSetupPlanner.CheckpointStepIdFor(type), "Model", MediaSetupStepState.Pending,
                    100, "Download", FileName: "test.safetensors", Sha256: Volatile.Read(ref digest), IsDiscovered: true)
            }),
            StepOverride = async (_, type, ct) =>
            {
                if (type == "image") await gate.Task.WaitAsync(ct);
                else Interlocked.Increment(ref videoSteps);
            }
        };

        string? offer = service.GetStatus("video", discover: true).CheckpointOffer;
        Assert.NotNull(offer);
        Assert.Equal("failed", service.Start("video", discover: true).State);
        service.Start("image"); // Existing explicitly invoked seed path.
        try
        {
            Assert.Equal("queued", service.Start("video", discover: true, checkpointOffer: offer).State);
            Volatile.Write(ref digest, new string('b', 64));
        }
        finally { gate.TrySetResult(); }
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);

        Assert.False(service.IsBusy);
        Assert.Equal(0, videoSteps);
        var status = service.GetStatus("video", discover: true);
        Assert.Equal("failed", status.State);
        Assert.Contains("offer changed", status.Message);
        Assert.NotEqual(offer, status.CheckpointOffer);
    }

    [Fact]
    public async Task Guided_queue_does_not_readmit_an_unchanged_offer_after_Internet_is_reenabled()
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var holdImage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int videoSteps = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => GuidedCheckpointFixture(type),
            StepOverride = async (_, type, ct) =>
            {
                if (type == "image") await holdImage.Task.WaitAsync(ct);
                else Interlocked.Increment(ref videoSteps);
            }
        };

        string? offer = service.GetStatus("video", discover: true).CheckpointOffer;
        Assert.NotNull(offer);
        service.Start("image"); // Explicit legacy path occupies the queue; no public transfer.
        try
        {
            Assert.Equal("queued", service.Start("video", discover: true, checkpointOffer: offer).State);
            internet.SetEnabled(false);
            internet.SetEnabled(true);
        }
        finally { holdImage.TrySetResult(); }
        await WaitForSetupDrainAsync(service);

        Assert.Equal(0, Volatile.Read(ref videoSteps));
        MediaSetupStatus status = service.GetStatus("video", discover: true);
        Assert.Equal("failed", status.State);
        Assert.Contains("Internet permission changed", status.Message);
        Assert.Equal(offer, status.CheckpointOffer);
    }

    [Theory]
    [InlineData("speech", true, true)]
    [InlineData("3d", true, true)]
    [InlineData("speech", true, false)]
    [InlineData("3d", true, false)]
    [InlineData("speech", false, true)]
    [InlineData("3d", false, true)]
    public async Task Queued_package_setup_keeps_its_original_guided_Internet_epoch(
        string target, bool guided, bool revokeWhileQueued)
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var holdImage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int installs = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => type == "image" ? GuidedCheckpointFixture(type)
                : PackagePlan(type, installed: Volatile.Read(ref installs) != 0),
            StepOverride = async (step, type, ct) =>
            {
                if (type == "image")
                {
                    await holdImage.Task.WaitAsync(ct);
                    return;
                }
                Assert.Equal(PackageStep(target), step.Id);
                Assert.False(ct.IsCancellationRequested);
                Interlocked.Increment(ref installs);
            }
        };

        service.Start("image");
        try
        {
            Assert.Null(service.GetStatus(target, discover: true).CheckpointOffer);
            Assert.Equal("queued", service.Start(target, discover: guided).State);
            if (revokeWhileQueued)
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
            }
        }
        finally { holdImage.TrySetResult(); }
        await WaitForSetupDrainAsync(service);

        bool refused = guided && revokeWhileQueued;
        Assert.Equal(refused ? 0 : 1, Volatile.Read(ref installs));
        MediaSetupStatus status = service.GetStatus(target, discover: guided);
        if (refused)
        {
            Assert.Equal("failed", status.State);
            Assert.Contains("Internet permission changed", status.Message);
        }
        else Assert.Equal(target == "speech" ? "completed" : "idle", status.State);
    }

    [Theory]
    [InlineData("speech")]
    [InlineData("3d")]
    public async Task Revoking_Internet_cancels_the_exact_guided_package_step_token(string target)
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => PackagePlan(type, installed: false),
            StepOverride = async (step, _, ct) =>
            {
                Assert.Equal(PackageStep(target), step.Id);
                entered.TrySetResult(ct);
                await release.Task.WaitAsync(ct);
            }
        };

        service.Start(target, discover: true);
        try
        {
            CancellationToken actual = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            internet.SetEnabled(false);
            internet.SetEnabled(true);
            Assert.True(actual.IsCancellationRequested);
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);
        var status = service.GetStatus(target, discover: true);
        Assert.Equal("failed", status.State);
        Assert.Contains("Internet permission changed", status.Message);
    }

    [Fact]
    public async Task Queued_local_depth_verification_is_independent_of_the_Internet_epoch()
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int verified = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => type == "image" ? GuidedCheckpointFixture(type) : PackagePlan(type, installed: true),
            StepOverride = async (step, type, ct) =>
            {
                if (type == "image") await release.Task.WaitAsync(ct);
                else
                {
                    Assert.Equal(MediaSetupPlanner.ThreedDepthStepId, step.Id);
                    Assert.False(internet.GetEnabled());
                    Assert.False(ct.IsCancellationRequested);
                    Interlocked.Increment(ref verified);
                }
            }
        };

        service.Start("image");
        try
        {
            Assert.Equal("queued", service.Start("3d", discover: true, verifyOnly: true).State);
            internet.SetEnabled(false);
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);
        Assert.Equal(1, Volatile.Read(ref verified));
        Assert.True(service.GetStatus("3d", discover: true).Ready);
    }

    private static MediaSetupPlan PackagePlan(string type, bool installed) => type == "speech"
        ? MediaSetupPlanner.PlanSpeech(installed, installed)
        : MediaSetupPlanner.PlanThreed(installed, new string('a', 64));

    private static string PackageStep(string type) => type == "speech"
        ? MediaSetupPlanner.SpeechStepId : MediaSetupPlanner.ThreedStepId;

    [Theory]
    [InlineData("image", false)]
    [InlineData("edit", false)]
    [InlineData("video", false)]
    [InlineData("music", false)]
    [InlineData("cutout", false)]
    [InlineData("video", true)]
    public async Task Guided_acquisition_stops_on_Internet_revocation_before_the_next_step(string type, bool ignoreCancellation)
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(true);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (planType, _) => GuidedCheckpointFixture(planType, includeNextStep: true),
            StepOverride = async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) != 1) return;
                entered.TrySetResult(ct);
                await release.Task.WaitAsync(ignoreCancellation ? CancellationToken.None : ct);
            }
        };

        string? offer = service.GetStatus(type, discover: true).CheckpointOffer;
        Assert.NotNull(offer);
        service.Start(type, discover: true, checkpointOffer: offer);
        try
        {
            CancellationToken stepToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            internet.SetEnabled(false);
            internet.SetEnabled(true);
            Assert.True(stepToken.IsCancellationRequested);
        }
        finally { release.TrySetResult(); }
        await WaitForSetupDrainAsync(service);

        Assert.Equal(1, Volatile.Read(ref calls));
        MediaSetupStatus status = service.GetStatus(type, discover: true);
        Assert.Equal("failed", status.State);
        Assert.Contains("Internet permission changed", status.Message);
    }

    [Fact]
    public async Task Explicit_local_companion_verification_does_not_require_Internet()
    {
        InternetSettingsService internet = new(_dir);
        internet.SetEnabled(false);
        int checks = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(MediaSetupPlanner.CompanionsStepIdFor(type), "Companions", MediaSetupStepState.Done, 0, "Files present")
            }),
            StepOverride = (step, _, ct) =>
            {
                Assert.Equal(MediaSetupStepState.Done, step.State);
                Assert.False(ct.IsCancellationRequested);
                Interlocked.Increment(ref checks);
                return Task.CompletedTask;
            }
        };

        service.Start("image", discover: true, verifyOnly: true);
        await WaitForSetupDrainAsync(service);
        Assert.Equal(1, Volatile.Read(ref checks));
        Assert.True(service.GetStatus("image", discover: true).Ready);
    }

    private static MediaSetupPlan GuidedCheckpointFixture(string type, bool includeNextStep = false)
    {
        var steps = new List<MediaSetupStep>();
        if (includeNextStep && type is ("music" or "cutout"))
            steps.Add(new(type == "music" ? MediaSetupPlanner.ComfyStepId : MediaSetupPlanner.CutoutRuntimeStepId,
                "Prerequisite", MediaSetupStepState.Pending, 100, "Acquire prerequisite"));
        steps.Add(new(MediaSetupPlanner.GuidedCheckpointStepId(type), "Model", MediaSetupStepState.Pending,
            100, "Download", FileName: "test.safetensors", Sha256: new string('a', 64), IsDiscovered: true));
        // A discovered music offer exists only for the exact reviewed publisher file.
        if (includeNextStep && type == "music") steps[^1] = ReviewedMusicStep();
        if (includeNextStep)
            steps.Add(new MediaSetupStep(MediaSetupPlanner.CompanionsStepIdFor(type), "Companions",
                MediaSetupStepState.Pending, 100, "Download companions"));
        return new MediaSetupPlan(steps);
    }

    private static MediaSetupStep ReviewedMusicStep()
    {
        string revision = new('b', 40);
        const string path = "checkpoints/" + MusicWorkflow.CheckpointFileName;
        return new(MediaSetupPlanner.MusicStepId, "Model", MediaSetupStepState.Pending,
            MusicWorkflow.CheckpointBytes, "Download", FileName: MusicWorkflow.CheckpointFileName, RepoId: MusicDiscoveryOffer.PublisherRepository,
            DownloadUrl: ModelDiscoveryIdentity.PinnedUrl(MusicDiscoveryOffer.PublisherRepository, revision, path),
            Revision: revision, Sha256: MusicWorkflow.CheckpointSha256,
            License: MusicWorkflow.License, IsDiscovered: true, FamilyId: MusicDiscoveryOffer.Family)
        { PublisherFilePath = path };
    }

    private static async Task WaitForSetupDrainAsync(MediaSetupService service)
    {
        for (int attempt = 0; attempt < 250 && service.IsBusy; attempt++) await Task.Delay(20);
        Assert.False(service.IsBusy);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    public async Task Explicit_setup_verifies_present_companions_but_inventory_poll_does_not(string type)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string companion = MediaSetupPlanner.CompanionsStepIdFor(type);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (_, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(companion, "Companions", MediaSetupStepState.Done, 0, "Files present")
            }),
            StepOverride = async (step, _, ct) =>
            {
                Assert.Equal(companion, step.Id);
                entered.TrySetResult();
                await permit.Task.WaitAsync(ct);
                throw new IOException("Fixture checksum mismatch");
            }
        };

        Assert.True(service.GetStatus(type).InventoryReady);
        Assert.False(service.GetStatus(type).Ready);
        Assert.Null(service.GetStatus(type).CompanionsVerifiedUtc);
        Assert.False(entered.Task.IsCompleted);

        service.Start(type, verifyOnly: true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.GetStatus(type).Ready);
        }
        finally { permit.TrySetResult(); }
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);

        Assert.False(service.IsBusy);
        var status = service.GetStatus(type);
        Assert.Equal("failed", status.State);
        Assert.False(status.Ready);
        Assert.Contains("Fixture checksum mismatch", status.Message);
    }

    [Fact]
    public async Task Companion_readiness_and_failure_are_per_type_and_never_restored_from_inventory_on_restart()
    {
        static MediaSetupService Create() => new(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(MediaSetupPlanner.CheckpointStepIdFor(type), "Model", MediaSetupStepState.Done,
                    0, "Files present", FileName: type + ".safetensors"),
                new MediaSetupStep(MediaSetupPlanner.CompanionsStepIdFor(type), "Companions", MediaSetupStepState.Done, 0, "Files present")
            }),
            StepOverride = (_, type, _) => type == "image"
                ? Task.FromException(new IOException("Fixture checksum mismatch")) : Task.CompletedTask
        };

        static async Task VerifyAsync(MediaSetupService service, string type)
        {
            service.Start(type, verifyOnly: true);
            for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);
            Assert.False(service.IsBusy);
        }

        MediaSetupService service = Create();
        Assert.True(service.GetStatus("edit").InventoryReady);
        Assert.False(service.GetStatus("edit").Ready);
        await VerifyAsync(service, "image");
        await VerifyAsync(service, "edit");
        var verified = service.GetStatus("edit");
        Assert.True(verified.Ready);
        Assert.NotNull(verified.CompanionsVerifiedUtc);
        Assert.Equal("failed", service.GetStatus("image").State);
        Assert.Null(service.GetStatus("image").CompanionsVerifiedUtc);
        Assert.False(service.GetStatus("image").Ready);
        await VerifyAsync(service, "video");
        Assert.Equal(verified.CompanionsVerifiedUtc, service.GetStatus("edit").CompanionsVerifiedUtc);

        var restarted = Create().GetStatus("edit");
        Assert.True(restarted.InventoryReady);
        Assert.False(restarted.Ready);
        Assert.Null(restarted.CompanionsVerifiedUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Observed_companion_inventory_drift_revokes_receipt_even_if_the_original_inventory_returns(bool disappeared)
    {
        bool ready = true;
        string stamp = "original";
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(MediaSetupPlanner.CompanionsStepIdFor(type), "Companions",
                    ready ? MediaSetupStepState.Done : MediaSetupStepState.Pending, 0, "Fixtures")
            }) { CompanionInventoryStamp = stamp },
            StepOverride = (_, _, _) => Task.CompletedTask
        };

        service.Start("image", verifyOnly: true);
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);
        Assert.True(service.GetStatus("image").Ready);
        if (disappeared) ready = false;
        else stamp = "changed";
        Assert.Null(service.GetStatus("image").CompanionsVerifiedUtc);

        ready = true;
        stamp = "original";
        var restored = service.GetStatus("image");
        Assert.True(restored.InventoryReady);
        Assert.False(restored.Ready);
        Assert.Null(restored.CompanionsVerifiedUtc);
    }

    [Fact]
    public async Task Queued_verify_only_does_not_download_if_the_completed_inventory_changes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ready = 1;
        int videoSteps = 0;
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep(MediaSetupPlanner.CompanionsStepIdFor(type), "Companions",
                    type == "video" && Volatile.Read(ref ready) != 0 ? MediaSetupStepState.Done : MediaSetupStepState.Pending,
                    0, "Synthetic")
            }),
            StepOverride = async (_, type, ct) =>
            {
                if (type == "image") await gate.Task.WaitAsync(ct);
                else Interlocked.Increment(ref videoSteps);
            }
        };
        service.Start("image");
        try
        {
            Assert.Equal("queued", service.Start("video", discover: true, verifyOnly: true).State);
            Volatile.Write(ref ready, 0);
        }
        finally { gate.TrySetResult(); }
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);
        Assert.False(service.IsBusy);
        Assert.Equal(0, videoSteps);
        Assert.Contains("no download", service.GetStatus("video").Message);
    }

    [Fact]
    public async Task MediaSetupService_queues_multiple_engines_FIFO_and_skips_shared_comfy_steps()
    {
        var executed = new List<(string Type, string StepId)>();
        bool comfyInstalled = false;
        var imageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installedTypes = new HashSet<string>(StringComparer.Ordinal);

        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) =>
            {
                bool ready = installedTypes.Contains(type);
                var steps = new List<MediaSetupStep>
                {
                    comfyInstalled
                        ? new(MediaSetupPlanner.ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Done, 0, "Installed.")
                        : new(MediaSetupPlanner.ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Pending, 100, "Install ComfyUI"),
                    ready
                        ? new(MediaSetupPlanner.CheckpointStepIdFor(type), type + " model", MediaSetupStepState.Done, 0, "Installed.")
                        : new(MediaSetupPlanner.CheckpointStepIdFor(type), type + " model", MediaSetupStepState.Pending, 100, "Download model")
                };
                return new MediaSetupPlan(steps);
            },
            StepOverride = async (step, type, ct) =>
            {
                executed.Add((type, step.Id));
                if (type == "image" && step.Id == MediaSetupPlanner.ComfyStepId)
                {
                    await imageGate.Task.WaitAsync(ct);
                    comfyInstalled = true;
                }
                else if (type == "image" && step.Id == MediaSetupPlanner.CheckpointStepIdFor("image"))
                {
                    installedTypes.Add("image");
                }
                else if (type == "video")
                {
                    await videoGate.Task.WaitAsync(ct);
                    installedTypes.Add("video");
                }
                else if (type == "edit")
                {
                    installedTypes.Add("edit");
                    allDone.TrySetResult();
                }
            }
        };

        Assert.False(service.IsBusy);

        MediaSetupStatus imageStart = service.Start("image");
        Assert.Equal("running", imageStart.State);
        Assert.True(service.IsBusy);

        MediaSetupStatus videoStart = service.Start("video");
        Assert.Equal("queued", videoStart.State);
        Assert.Contains("Queued — starts automatically after image finishes.", videoStart.Message);

        // Duplicate Start("video") while queued does not re-enqueue.
        MediaSetupStatus videoAgain = service.Start("video");
        Assert.Equal("queued", videoAgain.State);

        MediaSetupStatus editStart = service.Start("edit");
        Assert.Equal("queued", editStart.State);

        // Start("image") while image is active returns current running status.
        MediaSetupStatus imageAgain = service.Start("image");
        Assert.Equal("running", imageAgain.State);

        // GetStatus reports queued with shared ComfyUI note for video, and leaves unqueued speech as idle.
        MediaSetupStatus videoStatus = service.GetStatus("video");
        Assert.Equal("queued", videoStatus.State);
        Assert.Contains("ComfyUI", videoStatus.Message);
        Assert.NotEqual("queued", service.GetStatus("speech").State);
        Assert.NotEqual("waiting", service.GetStatus("speech").State);

        // Release image -> video runs next (skipping ComfyUI because image installed it) -> edit runs next.
        imageGate.SetResult();
        await Task.Delay(50);
        videoGate.SetResult();
        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait briefly for RunAsync finally block to finish clearing IsBusy.
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);
        Assert.False(service.IsBusy);

        Assert.Equal(new[]
        {
            ("image", MediaSetupPlanner.ComfyStepId),
            ("image", MediaSetupPlanner.CheckpointStepIdFor("image")),
            ("video", MediaSetupPlanner.CheckpointStepIdFor("video")),
            ("edit", MediaSetupPlanner.CheckpointStepIdFor("edit"))
        }, executed);
    }

    [Fact]
    public async Task MediaSetupService_cancel_removes_queued_item_without_stopping_active_run()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new List<string>();
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                executed.Contains(type)
                    ? new MediaSetupStep("s-" + type, type, MediaSetupStepState.Done, 0, "Done")
                    : new MediaSetupStep("s-" + type, type, MediaSetupStepState.Pending, 100, "Pending")
            }),
            StepOverride = async (_, type, ct) =>
            {
                if (type == "image") await gate.Task.WaitAsync(ct);
                executed.Add(type);
            }
        };

        service.Start("image");
        Assert.Equal("queued", service.Start("video").State);
        service.Cancel("video");

        Assert.NotEqual("queued", service.GetStatus("video").State);
        Assert.Equal("running", service.GetStatus("image").State);

        gate.SetResult();
        for (int i = 0; i < 50 && service.IsBusy; i++) await Task.Delay(20);
        Assert.False(service.IsBusy);
        Assert.Equal(new[] { "image" }, executed);
    }

    [Fact]
    public async Task MediaSetupService_start_issued_while_active_run_finishes_is_not_stranded_in_queue()
    {
        // Regression: the drain used to leave the queue empty while the run task was still incomplete, so a Start that
        // observed "running" enqueued its type after the last drain and nothing ever started it.
        var imageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new List<string>();
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService())
        {
            PlanOverride = (type, _) => new MediaSetupPlan(new[]
            {
                new MediaSetupStep("s-" + type, type, MediaSetupStepState.Pending, 100, "Pending")
            }),
            StepOverride = async (_, type, ct) =>
            {
                if (type == "image") await imageGate.Task.WaitAsync(ct);
                lock (executed) executed.Add(type);
                if (type == "video") videoRan.TrySetResult();
            }
        };

        Assert.Equal("running", service.Start("image").State);

        // Release the active run and immediately issue Start for another type, racing the run's completion and drain.
        imageGate.SetResult();
        string racing = service.Start("video").State;
        Assert.Contains(racing, new[] { "queued", "running" });

        await videoRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 100 && service.IsBusy; i++) await Task.Delay(20);
        Assert.False(service.IsBusy);
        lock (executed) Assert.Equal(new[] { "image", "video" }, executed);
    }

    [Fact]
    public void StartPresenter_and_MediaEngineHubPresenter_handle_queued_and_unqueued_cards()
    {
        var model = new StartModelInput(true, null, "Model", 1000, "fits", true, false, 0, false);
        var queuedEn = ModelHubStartPresenter.Build(new[]
        {
            new StartCapabilityInput("video", new StartEngineInput("Video engine", true, false, "queued", 1000, 0, false, null), model),
            new StartCapabilityInput("edit", new StartEngineInput("Edit engine", true, false, "idle", 1000, 0, false, null), model)
        }, italian: false);

        Assert.Equal(StartReadiness.Installing, queuedEn[0].Readiness);
        Assert.Equal(StartStepState.Queued, queuedEn[0].Steps[0].State);
        Assert.Equal("Queued…", queuedEn[0].StatusText);
        Assert.False(queuedEn[0].Primary.Enabled);

        Assert.Equal(StartReadiness.NeedsSetup, queuedEn[1].Readiness);
        Assert.Equal(StartStepState.Todo, queuedEn[1].Steps[0].State);
        Assert.True(queuedEn[1].Primary.Enabled);
        Assert.Equal(StartActionKind.InstallEngine, queuedEn[1].Primary.Kind);

        var queuedIt = ModelHubStartPresenter.Build(new[]
        {
            new StartCapabilityInput("video", new StartEngineInput("Motore video", true, false, "waiting", 1000, 0, false, null), model)
        }, italian: true).Single();
        Assert.Equal(StartReadiness.Installing, queuedIt.Readiness);
        Assert.Equal("In coda…", queuedIt.StatusText);
        Assert.False(queuedIt.Primary.Enabled);

        MediaEngineDefinition videoDef = MediaEngineHubPresenter.Engines.First(e => e.Type == "video");
        MediaEngineHubCard hubQueued = MediaEngineHubPresenter.Present(videoDef, new MediaSetupStatus
        {
            State = "queued",
            Ready = false,
            Message = "Queued — starts automatically after image finishes."
        });
        Assert.Equal("Queued", hubQueued.StatusLine);
        Assert.Equal("Queued", hubQueued.ButtonLabel);
        Assert.False(hubQueued.ButtonEnabled);
        Assert.Contains("after image finishes", hubQueued.Detail);

        MediaEngineHubCard hubIdle = MediaEngineHubPresenter.Present(videoDef, new MediaSetupStatus { State = "idle", Ready = false });
        Assert.Equal("Install", hubIdle.ButtonLabel);
        Assert.True(hubIdle.ButtonEnabled);
    }

    // ---- C2: ComfyMediaOptimizer setup-busy & missing-model guards ---------------------------------------------

    private sealed class FakeComfyHarness : IComfyCalibrationHarness
    {
        public bool Gaming, Busy;
        public ComfyEngineSnapshot Snapshot = null!;
        public int RunCalls;

        public bool IsGamingActive() => Gaming;
        public bool IsBusy() => Busy;
        public Task<ComfyEngineSnapshot> InspectAsync(CancellationToken ct) => Task.FromResult(Snapshot);
        public Task<ComfyCandidateRun> RunAsync(IReadOnlyList<string> tuningArguments, int warmRuns, CancellationToken ct,
            ComfyEngineSnapshot? expected = null)
        {
            RunCalls++;
            ComfyRunSample[] samples = Enumerable.Range(0, warmRuns + 1)
                .Select(i => new ComfyRunSample(ComfyMediaOptimizer.SeedFor(i), i == 0 ? 10.0 : 5.0, i + ".png"))
                .ToArray();
            return Task.FromResult(new ComfyCandidateRun(samples, 4L << 30, 2.0));
        }
        public Task<ComfyImageComparison> CompareAsync(string referenceImage, string candidateImage, CancellationToken ct) =>
            Task.FromResult(new ComfyImageComparison(true, 1.0));
    }

    private static ComfyCapabilities AllCaps => ComfyHelpParser.Parse("--enable-dynamic-vram --reserve-vram X --cuda-malloc");

    private static ComfyEngineSnapshot SnapshotWithModel(long diffusionBytes, bool hasCompleteModel) =>
        new("hw1", "0.44.0", "2.14.1+cu130", diffusionBytes > 0 ? "m1" : "unknown", diffusionBytes > 0 ? "model" : "unknown",
            new ComfyGpuFacts("NVIDIA GeForce RTX 5080", 16L << 30, 15L << 30, 12.0, "617.14", true, true),
            new ComfyModelFootprint(diffusionBytes, 4L << 30, 335_000_000, 1024, 1024),
            new ComfyEnvironmentFacts(true, false, false, false),
            AllCaps,
            hasCompleteModel);

    [Fact]
    public async Task ComfyMediaOptimizer_skips_while_setup_is_busy_and_when_no_complete_model_without_24h_backoff()
    {
        DateTime now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var harness = new FakeComfyHarness { Snapshot = SnapshotWithModel(0, hasCompleteModel: false) };
        var store = new ComfyOptimizationStore(_dir);
        var hist = new LocalBenchmarkHistoryStore(_dir);
        var tuning = new ModelTuningTracker(() => now);
        bool setupBusy = true;
        var opt = new ComfyMediaOptimizer(harness, store, hist, () => now)
        {
            Tuning = tuning,
            IsSetupBusy = () => setupBusy
        };

        opt.QueueCheckpoint("C:/models/z.safetensors", "z");
        now = now.AddSeconds(5);
        // Inside CheckpointGrace: updates Tuning waiting message with countdown.
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Contains("Waiting: media engine setup is in progress", tuning.Snapshot().Items.Single().Reason);

        // RunAsync while setup busy defers cleanly without calling harness.
        ComfyOptimizationRecord deferred = await opt.RunAsync(true, default);
        Assert.Equal("deferred", deferred.Outcome);
        Assert.Equal(0, harness.RunCalls);

        setupBusy = false;
        now = now.AddSeconds(30);
        // No complete model on disk -> skips cleanly, no failure, no 24h backoff.
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Equal(0, harness.RunCalls);
        ComfyOptimizationRecord notApplicable = await opt.RunAsync(false, default);
        Assert.Equal("not_applicable", notApplicable.Outcome);
        Assert.Equal(0, harness.RunCalls);

        // Now a complete model is installed -> runs on the very next tick (proving _lastFailureUtc was NOT set!).
        harness.Snapshot = SnapshotWithModel(4L << 30, hasCompleteModel: true);
        ComfyOptimizationRecord? ran = await opt.TickAsync(true, default);
        Assert.NotNull(ran);
        Assert.True(harness.RunCalls > 0);
    }

    // ---- C2: Non-Z-Image model calibration selection in ComfyCalibrationHarness -------------------------------

    private void WriteDummyFile(string relativePath, int sizeBytes = 1024)
    {
        string path = Path.Combine(_dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[sizeBytes]);
    }

    private static void WriteSafetensorsHeader(string path, params string[] tensorNames)
    {
        var entries = tensorNames.Select((name, i) =>
            "\"" + name + "\":{\"dtype\":\"U8\",\"shape\":[1],\"data_offsets\":[" + i + "," + (i + 1) + "]}");
        byte[] header = Encoding.UTF8.GetBytes("{" + string.Join(",", entries) + "}");
        byte[] file = new byte[sizeof(ulong) + header.Length + tensorNames.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0, sizeof(ulong)), (ulong)header.Length);
        header.CopyTo(file, sizeof(ulong));
        File.WriteAllBytes(path, file);
    }

    private ComfyCalibrationHarness NewHarness() => new(new ComfyHarnessOptions
    {
        PythonExe = Path.Combine(_dir, "python.exe"),
        MainPy = Path.Combine(_dir, "main.py"),
        WorkingDirectory = _dir,
        DataRoot = Path.Combine(_dir, "cal-data")
    });

    [Fact]
    public void Harness_returns_null_when_no_complete_model_and_selects_non_zimage_families_with_exact_filenames()
    {
        ComfyCalibrationHarness harness = NewHarness();

        // Empty models folder -> null target (never hardcodes missing z_image_turbo_nvfp4.safetensors).
        Assert.Null(harness.ResolveCalibrationTarget());

        // Z-Image without companions -> still null.
        WriteDummyFile("models/diffusion_models/z_image_turbo_bf16.safetensors");
        Assert.Null(harness.ResolveCalibrationTarget());

        // Add SDXL checkpoint (requires no external companions) -> selects sdxl-checkpoint-api.json with exact filename.
        WriteDummyFile("models/checkpoints/sd_xl_base_1.0.safetensors");
        var sdxl = harness.ResolveCalibrationTarget();
        Assert.NotNull(sdxl);
        Assert.Equal("sdxl", sdxl!.FamilyId);
        Assert.Equal("sdxl-checkpoint-api.json", sdxl.TemplateFile);
        Assert.Equal("sd_xl_base_1.0.safetensors", sdxl.Workflow["prompt"]!["1"]!["inputs"]!["ckpt_name"]!.GetValue<string>());

        // Remove SDXL, add Flux2-Klein + companions -> builds lightweight t2i workflow without LoadImage.
        File.Delete(Path.Combine(_dir, "models/checkpoints/sd_xl_base_1.0.safetensors"));
        WriteDummyFile("models/diffusion_models/flux-2-klein-4b.safetensors");
        WriteDummyFile("models/text_encoders/qwen_3_4b.safetensors");
        WriteDummyFile("models/vae/flux2-vae.safetensors");
        var klein = harness.ResolveCalibrationTarget();
        Assert.NotNull(klein);
        Assert.Equal("flux2-klein", klein!.FamilyId);
        Assert.Null(klein.Workflow["prompt"]!["4"]); // LoadImage removed for lightweight calibration
        string saveNode = ComfyCalibrationHarness.PatchWorkflowForRun((JsonObject)klein.Workflow["prompt"]!, 42, "run-test", Path.Combine(_dir, "cal-data"));
        Assert.Equal("19", saveNode);
        Assert.Equal("calibration/run-test", klein.Workflow["prompt"]!["19"]!["inputs"]!["filename_prefix"]!.GetValue<string>());
        Assert.Equal(42L, klein.Workflow["prompt"]!["13"]!["inputs"]!["noise_seed"]!.GetValue<long>());

        // Add ae.safetensors so Z-Image is now complete -> Z-Image wins with exact bf16 filename.
        WriteDummyFile("models/vae/ae.safetensors");
        var zImage = harness.ResolveCalibrationTarget();
        Assert.NotNull(zImage);
        Assert.Equal("z-image", zImage!.FamilyId);
        Assert.Equal("z-image-smoke-api.json", zImage.TemplateFile);
        Assert.Equal("z_image_turbo_bf16.safetensors", zImage.Workflow["prompt"]!["1"]!["inputs"]!["unet_name"]!.GetValue<string>());
    }

    [Fact]
    public void Harness_prefers_active_sdxl_override_over_available_zimage_but_defaults_to_zimage()
    {
        string previousDataRoot = PaRuXDataRoot.Path;
        string isolatedDataRoot = Path.Combine(_dir, "override-data");
        PaRuXDataRoot.UseForTests(isolatedDataRoot);
        using IDisposable rootScope = LocalAiPaths.UseRootForTests(Path.Combine(_dir, "override-root"));
        try
        {
            Directory.CreateDirectory(LocalAiPaths.CheckpointsPath);
            Directory.CreateDirectory(LocalAiPaths.DiffusionModelsPath);
            string modelsRoot = Path.Combine(LocalAiPaths.ComfyApp, "models");
            Directory.CreateDirectory(Path.Combine(modelsRoot, "text_encoders"));
            Directory.CreateDirectory(Path.Combine(modelsRoot, "vae"));
            WriteSafetensorsHeader(Path.Combine(LocalAiPaths.CheckpointsPath, "sd_xl_base_1.0.safetensors"),
                "model.diffusion_model.input_blocks.0.0.weight",
                "conditioner.embedders.0.transformer.text_model.embeddings.position_embedding.weight",
                "conditioner.embedders.1.model.ln_final.bias",
                "first_stage_model.encoder.conv_in.weight");
            WriteSafetensorsHeader(Path.Combine(LocalAiPaths.DiffusionModelsPath, "z_image_turbo_bf16.safetensors"),
                "noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w");
            File.WriteAllBytes(Path.Combine(modelsRoot, "text_encoders", "qwen_3_4b.safetensors"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(modelsRoot, "vae", "ae.safetensors"), new byte[1024]);

            var harness = new ComfyCalibrationHarness(new ComfyHarnessOptions
            {
                PythonExe = Path.Combine(_dir, "python.exe"),
                MainPy = Path.Combine(_dir, "main.py"),
                WorkingDirectory = _dir,
                DataRoot = Path.Combine(_dir, "cal-data"),
                ModelRoots = new[] { modelsRoot }
            });

            // An active override must identify the measured workload even when the default family is installed.
            LocalAiPaths.SetMediaCheckpointOverride("image", "sd_xl_base_1.0.safetensors");
            ComfyCalibrationHarness.CalibrationWorkflowTarget? overridden = harness.ResolveCalibrationTarget();
            Assert.NotNull(overridden);
            Assert.Equal("sdxl", overridden!.FamilyId);
            Assert.Equal("sdxl-checkpoint-api.json", overridden.TemplateFile);

            LocalAiPaths.ClearMediaCheckpointOverride("image");
            ComfyCalibrationHarness.CalibrationWorkflowTarget? defaultTarget = harness.ResolveCalibrationTarget();
            Assert.NotNull(defaultTarget);
            Assert.Equal("z-image", defaultTarget!.FamilyId);
            Assert.Equal("z-image-smoke-api.json", defaultTarget.TemplateFile);
        }
        finally
        {
            PaRuXDataRoot.UseForTests(previousDataRoot);
        }
    }

    // ---- C3: ModelTuningPresenter EN+IT & IdleCalibrationService 120s threshold / RunNowAsync ------------------

    [Fact]
    public void ModelTuningPresenter_localizes_EN_and_IT_and_explains_queued_state_clearly()
    {
        DateTime now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var queued = new ModelTuningStatusDto
        {
            Items = new List<ModelTuningItemDto>
            {
                new()
                {
                    Id = "media|z|w",
                    Kind = "media",
                    ModelLabel = "z_image_turbo",
                    State = ModelTuningStates.Queued,
                    Reason = "Starts shortly if the PC is idle",
                    UpdatedUtc = now
                }
            }
        };

        ModelTuningViewModel en = ModelTuningPresenter.Present(queued, now, italian: false);
        Assert.True(en.Visible);
        Assert.True(en.CanRunNow);
        Assert.Equal("media", en.Kind);
        Assert.Contains("no download", en.Detail);
        Assert.Contains("~20s idle", en.Detail);

        ModelTuningViewModel it = ModelTuningPresenter.Present(queued, now, italian: true);
        Assert.True(it.Visible);
        Assert.True(it.CanRunNow);
        Assert.StartsWith("Ottimizzazione per il tuo PC:", it.Title);
        Assert.Contains("In coda", it.Title);
        Assert.Contains("nessun download", it.Detail);
        Assert.Contains("Parte automaticamente dopo ~20s di inattività", it.Detail);
        Assert.Contains("non scarica", ModelTuningPresenter.GetSettingsExplanation(italian: true).ToLowerInvariant());
    }

    [Fact]
    public async Task IdleCalibrationService_enforces_120s_fresh_threshold_and_supports_RunNowAsync()
    {
        DateTime now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        string modelPath = Path.Combine(_dir, "model.gguf");
        File.WriteAllBytes(modelPath, new byte[4096]);
        var activity = new GenerationActivityTracker(() => now);
        var registry = new IdleCalibrationRegistry(Path.Combine(_dir, "reg"));
        var started = new List<RuntimeOptimizationRequest>();

        var deps = new IdleCalibrationDependencies
        {
            UtcNow = () => now,
            Settings = () => new AutoMaintenanceSettings { Enabled = true, CalibrateWhenIdle = true, IntervalHours = 24 },
            IsGamingActive = () => false,
            IsOnBattery = () => false,
            GpuUtilizationPercent = _ => Task.FromResult<int?>(0),
            Targets = () => new[] { new CalibrationTarget(modelPath, "chat") },
            HasFreshModel = () => true,
            IsFreshModel = _ => true,
            Environment = _ => Task.FromResult<CalibrationEnvironment?>(new CalibrationEnvironment("text-cuda", "b1", "gpu1")),
            Start = req => { started.Add(req); return new RuntimeOptimizationRun { Id = "r1", Status = "running", Trigger = req.Trigger, Workload = req.Workload, ModelPath = req.ModelPath }; },
            Get = _ => null,
            Cancel = _ => true
        };
        var svc = new IdleCalibrationService(deps, activity, registry, TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.FromSeconds(120), IdleCalibrationService.FreshModelIdleThreshold);

        // At 30s uptime/idle it must NOT start yet (120s protection).
        now = now.AddSeconds(30);
        Assert.Equal("not_idle", await svc.TickAsync(default));
        Assert.Empty(started);

        // Manual RunNowAsync bypasses the 120s wait and starts immediately.
        string runNow = await svc.RunNowAsync(default);
        Assert.StartsWith("started:", runNow);
        Assert.Single(started);
        Assert.Equal("manual", started[0].Trigger);
    }
}
