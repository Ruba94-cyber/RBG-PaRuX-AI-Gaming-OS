using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateRuntimeSelectionIdentityTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "fixture-selection-root");
    private static string DirectoryFor(string leaf, string parent = "runtime") => Path.Combine(Root, parent, leaf);
    private static string ExecutableFor(string directory) => Path.Combine(directory, LocalAiPaths.LlamaServerExecutable);
    private static readonly EvaluationHardwareAttestation Hardware = new("hw2-sha256:" + new string('a', 64), true, []);
    private static readonly string Manifest = "rtv2-sha256:" + new string('b', 64);

    [Theory]
    [InlineData("text-cuda", "llama.cpp-b7777-cuda13.0", "b7777")]
    [InlineData("text-vulkan", "llama.cpp-b8888-vulkan", "b8888")]
    public async Task The_observed_runtime_folder_supplies_exact_manifest_path_and_build_tag(string backend, string folder, string tag)
    {
        string directory = DirectoryFor(folder);
        var host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync(backend, ExecutableFor(directory),
            () => directory, () => Hardware, (observed, executable, _) =>
            {
                Assert.Equal(directory, observed);
                Assert.Equal(ExecutableFor(directory), executable);
                return Task.FromResult(Manifest);
            }, default);
        Assert.NotNull(host);
        Assert.Equal(backend + ":" + tag, host.RuntimeFingerprint);
        Assert.Equal(Manifest, host.BinaryFingerprint);
        Assert.Equal(Hardware.Fingerprint, host.HardwareFingerprint);
    }

    [Theory]
    [InlineData("another-build")]
    [InlineData("same-leaf-other-root")]
    [InlineData("same-build-other-toolkit")]
    public async Task A_runtime_selector_change_while_reading_the_manifest_cannot_publish(string change)
    {
        string start = DirectoryFor("llama.cpp-b1234-cuda12.4");
        string selected = start;
        int reads = 0;
        CandidateLaunchHost? host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync("text-cuda",
            ExecutableFor(start), () => selected, () => Hardware, async (observed, executable, _) =>
            {
                reads++;
                Assert.Equal(start, observed);
                Assert.Equal(ExecutableFor(start), executable);
                await Task.Yield();
                selected = change switch
                {
                    "another-build" => DirectoryFor("llama.cpp-b2345-cuda12.4"),
                    "same-leaf-other-root" => DirectoryFor("llama.cpp-b1234-cuda12.4", "other"),
                    _ => DirectoryFor("llama.cpp-b1234-cuda13.0")
                };
                return Manifest;
            }, default);
        Assert.Equal(1, reads);
        Assert.Null(host);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unavailable")]
    [InlineData("unchanged")]
    public async Task Hardware_must_still_match_when_the_manifest_read_completes(string change)
    {
        string selected = DirectoryFor("llama.cpp-b7000-cuda12.4");
        EvaluationHardwareAttestation current = Hardware;
        var host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync("text-cuda",
            ExecutableFor(selected), () => selected, () => current, async (_, _, _) =>
            {
                await Task.Yield();
                current = change switch
                {
                    "changed" => Hardware with { Fingerprint = "hw2-sha256:" + new string('c', 64) },
                    "unavailable" => Hardware with { Complete = false },
                    _ => Hardware with { Unavailable = new List<string>() }
                };
                return Manifest;
            }, default);
        if (change == "unchanged") Assert.Equal(Hardware.Fingerprint, Assert.IsType<CandidateLaunchHost>(host).HardwareFingerprint);
        else Assert.Null(host);
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("replaced-nvidia", false)]
    [InlineData("replaced-amd", true)]
    [InlineData("missing", false)]
    [InlineData("zero", false)]
    [InlineData("duplicate-luid", false)]
    [InlineData("duplicate-index", false)]
    [InlineData("reordered-transport", true)]
    [InlineData("dxgi-unavailable", false)]
    public async Task Shortlist_requires_the_same_positively_observed_adapter_during_runtime_attestation(
        string change, bool eligible)
    {
        const string backend = "text-cuda";
        var facts = new HostEvaluationFacts("fixture", 8, "fixture");
        GpuInventoryStatus before = Inventory(11, 42);
        GpuInventoryStatus after = change switch
        {
            "replaced-nvidia" => Inventory(12, 42),
            "replaced-amd" => Inventory(11, 43),
            "missing" => Inventory(null, 42),
            "zero" => Inventory(0, 42),
            "duplicate-luid" => Inventory(11, 42, secondLuid: 11),
            "duplicate-index" => Inventory(11, 42, secondIndex: 0),
            "reordered-transport" => Inventory(11, 42, reverse: true),
            "dxgi-unavailable" => Inventory(11, 42, source: "other-source"),
            _ => Inventory(11, 42)
        };
        var durable = EvaluationHardwareFingerprint.Build(before, facts, backend);
        Assert.Equal(durable.Fingerprint, EvaluationHardwareFingerprint.Build(after, facts, backend).Fingerprint);
        var observed = EvaluationHardwareFingerprint.BuildForShortlist(after, facts, backend, requireDxgi: true);
        if (!observed.Complete) Assert.Contains("gpu-adapter-observation", observed.Unavailable);
        int reads = 0;
        string selected = DirectoryFor("llama.cpp-b7000-cuda12.4");
        var host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync(backend, ExecutableFor(selected),
            () => selected, () => EvaluationHardwareFingerprint.BuildForShortlist(++reads == 1 ? before : after, facts,
                backend, requireDxgi: true), (_, _, _) => Task.FromResult(Manifest), default);
        Assert.Equal(2, reads);
        Assert.Equal(eligible, host is not null);
        if (host is not null)
        {
            Assert.Equal(durable.Fingerprint, host.HardwareFingerprint);
            Assert.NotNull(host.AdapterObservation);
            Assert.DoesNotContain("AdapterObservation", System.Text.Json.JsonSerializer.Serialize(host));
        }
    }

    [Fact]
    public void Shortlist_non_dxgi_fallback_is_unchanged_when_windows_continuity_is_not_required()
    {
        const string backend = "text-vulkan";
        var facts = new HostEvaluationFacts("fixture", 8, "fixture");
        var inventory = Inventory(11, 42, source: "other-source");
        var durable = EvaluationHardwareFingerprint.Build(inventory, facts, backend);
        Assert.True(durable.Complete);
        var fallback = EvaluationHardwareFingerprint.BuildForShortlist(inventory, facts, backend, requireDxgi: false);
        Assert.Equal(durable.Fingerprint, fallback.Fingerprint);
        Assert.True(fallback.Complete);
        Assert.Empty(fallback.Unavailable);
        Assert.Null(fallback.AdapterObservation);
        var missing = EvaluationHardwareFingerprint.BuildForShortlist(inventory, facts, backend, requireDxgi: true);
        Assert.False(missing.Complete);
        Assert.Equal(new[] { "gpu-adapter-observation" }, missing.Unavailable);
        inventory.Available = false;
        Assert.Equal(new[] { "gpu-inventory" },
            EvaluationHardwareFingerprint.BuildForShortlist(inventory, facts, backend, requireDxgi: true).Unavailable);
    }

    private static GpuInventoryStatus Inventory(long? firstLuid, long amdLuid, long secondLuid = 22,
        int secondIndex = 1, bool reverse = false, string source = "dxgi")
    {
        static GpuAdapterStatus Adapter(int index, uint vendor, long? luid) => new()
        {
            Index = index, VendorId = vendor, DeviceId = 3, DedicatedVideoMemoryBytes = 1024,
            DriverVersion = "1.2.3.4", DxgiLuid = luid
        };
        var adapters = new List<GpuAdapterStatus>
        {
            Adapter(0, 0x10de, firstLuid), Adapter(secondIndex, 0x10de, secondLuid), Adapter(2, 0x1002, amdLuid)
        };
        if (reverse) adapters.Reverse();
        return new() { Available = true, Source = source, Adapters = adapters };
    }

    [Fact]
    public async Task Runtime_selection_is_checked_after_the_second_hardware_sample()
    {
        string selected = DirectoryFor("llama.cpp-b7000-cuda12.4");
        string expected = ExecutableFor(selected);
        int reads = 0;
        var host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync("text-cuda", expected,
            () => selected, () =>
            {
                if (++reads == 2) selected = DirectoryFor("llama.cpp-b7001-cuda12.4");
                return Hardware;
            }, (_, _, _) => Task.FromResult(Manifest), default);
        Assert.Null(host);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("other-root")]
    [InlineData("other-launcher")]
    [InlineData("unrecognized-folder")]
    [InlineData("wrong-backend-folder")]
    public async Task A_wrong_or_ambiguous_prior_executable_never_starts_an_observation(string change)
    {
        string selected = DirectoryFor("llama.cpp-b7000-cuda12.4");
        string expected = change switch
        {
            "other-root" => ExecutableFor(DirectoryFor("llama.cpp-b7000-cuda12.4", "other")),
            "other-launcher" => Path.Combine(selected, "other.exe"),
            _ => ExecutableFor(selected)
        };
        if (change == "unrecognized-folder") selected = DirectoryFor("llama.cpp-unknown");
        if (change == "wrong-backend-folder") selected = DirectoryFor("llama.cpp-b7000-vulkan");
        var host = await CandidateLaunchHostAttestation.CaptureForSelectionAsync("text-cuda", expected,
            () => selected, () => throw new InvalidOperationException("Hardware must not be sampled."),
            (_, _, _) => throw new InvalidOperationException("The binary must not be read."), default);
        Assert.Null(host);
    }

    [Fact]
    public async Task Cancellation_before_the_final_selector_observation_is_not_published_or_downgraded()
    {
        string selected = DirectoryFor("llama.cpp-b7000-cuda12.4");
        using var cts = new CancellationTokenSource();
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CandidateLaunchHostAttestation.CaptureForSelectionAsync("text-cuda", ExecutableFor(selected),
                () => { reads++; return selected; }, () => Hardware,
                (_, _, _) => { cts.Cancel(); return Task.FromResult(Manifest); }, cts.Token));
        Assert.Equal(1, reads);
    }
}
