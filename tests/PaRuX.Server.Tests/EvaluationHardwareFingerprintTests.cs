using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EvaluationHardwareFingerprintTests
{
    private static HostEvaluationFacts Host(string? cpu = "AMD64 Family 25 Model 116 Stepping 1, AuthenticAMD|X64",
        int threads = 16, string? os = "10.0.26220.1") => new(cpu, threads, os);

    private static GpuAdapterStatus Gpu(uint vendor = 0x10de, uint device = 0x2c02, long dedicated = 16L << 30,
        long shared = 32L << 30, string? driver = "32.0.15.6094", string name = "GPU", bool software = false) => new()
    {
        Name = name, VendorId = vendor, DeviceId = device, DedicatedVideoMemoryBytes = dedicated,
        SharedSystemMemoryBytes = shared, DriverVersion = driver, IsSoftware = software
    };

    private static GpuInventoryStatus Inv(params GpuAdapterStatus[] adapters) =>
        GpuInventoryService.BuildStatus(adapters, "dxgi");

    private static string Fp(GpuInventoryStatus inv, HostEvaluationFacts? facts = null) =>
        EvaluationHardwareFingerprint.Build(inv, facts ?? Host()).Fingerprint;

    [Fact]
    public void Fingerprint_is_versioned_deterministic_and_order_independent()
    {
        GpuAdapterStatus a = Gpu(), b = Gpu(0x1002, 0x15bf, 512L << 20, 16L << 30, "31.0.21001.0");
        string one = Fp(Inv(a, b));
        string two = Fp(Inv(b, a));
        Assert.Equal(one, two);
        Assert.StartsWith("hw2-sha256:", one);
        Assert.Equal("hw2-sha256:".Length + 64, one.Length);
        Assert.True(EvaluationHardwareFingerprint.IsCurrentVersion(one));
    }

    [Theory]
    [InlineData("vendor")]
    [InlineData("device")]
    [InlineData("dedicated")]
    [InlineData("driver")]
    [InlineData("cpu")]
    [InlineData("threads")]
    [InlineData("os")]
    public void Fingerprint_changes_on_every_dimension(string dimension)
    {
        string baseline = Fp(Inv(Gpu()));
        GpuAdapterStatus gpu = dimension switch
        {
            "vendor" => Gpu(vendor: 0x1002),
            "device" => Gpu(device: 0x2c03),
            "dedicated" => Gpu(dedicated: 12L << 30),
            "driver" => Gpu(driver: "32.0.15.6095"),
            _ => Gpu()
        };
        HostEvaluationFacts host = dimension switch
        {
            "cpu" => Host(cpu: "AMD64 Family 25 Model 117 Stepping 2, AuthenticAMD|X64"),
            "threads" => Host(threads: 8),
            "os" => Host(os: "10.0.26220.2"),
            _ => Host()
        };
        Assert.NotEqual(baseline, Fp(Inv(gpu), host));
    }

    [Fact]
    public void Volatile_uma_and_ram_dependent_sizes_do_not_change_the_fingerprint()
    {
        string baseline = Fp(Inv(Gpu()));
        Assert.Equal(baseline, Fp(Inv(Gpu(shared: 8L << 30))));
        GpuAdapterStatus withSystemMem = Gpu();
        withSystemMem.DedicatedSystemMemoryBytes = 4L << 30;
        Assert.Equal(baseline, Fp(Inv(withSystemMem)));
    }

    [Fact]
    public void Cuda_scope_ignores_a_hybrid_igpu_but_vulkan_scope_does_not()
    {
        GpuAdapterStatus igpu = Gpu(0x1002, 0x1900, 6L << 30, 13L << 30, "32.0.31041.1004");
        string cudaAlone = EvaluationHardwareFingerprint.Build(Inv(Gpu()), Host(), "text-cuda").Fingerprint;
        string cudaHybrid = EvaluationHardwareFingerprint.Build(Inv(Gpu(), igpu), Host(), "text-cuda").Fingerprint;
        Assert.Equal(cudaAlone, cudaHybrid);
        Assert.NotEqual(cudaAlone, Fp(Inv(Gpu()))); // scope itself is part of identity
        Assert.NotEqual(
            EvaluationHardwareFingerprint.Build(Inv(Gpu()), Host(), "text-vulkan").Fingerprint,
            EvaluationHardwareFingerprint.Build(Inv(Gpu(), igpu), Host(), "text-vulkan").Fingerprint);
        Assert.False(EvaluationHardwareFingerprint.Build(Inv(igpu), Host(), "text-cuda").Complete); // no NVIDIA adapter
    }

    [Fact]
    public void Adapter_name_and_index_are_not_identity_and_software_adapters_are_ignored()
    {
        string baseline = Fp(Inv(Gpu(name: "RTX A")));
        Assert.Equal(baseline, Fp(Inv(Gpu(name: "RTX B"))));
        Assert.Equal(baseline, Fp(Inv(Gpu(name: "x"), Gpu(0x1414, 0x8c, 0, 0, null, "Microsoft Basic Render Driver", true))));
    }

    [Fact]
    public void Unavailable_attestation_is_explicit_and_incomplete()
    {
        EvaluationHardwareAttestation noDriver = EvaluationHardwareFingerprint.Build(Inv(Gpu(driver: null)), Host());
        Assert.False(noDriver.Complete);
        Assert.Contains(noDriver.Unavailable, u => u.StartsWith("gpu-driver:", StringComparison.Ordinal));

        EvaluationHardwareAttestation noCpuOs = EvaluationHardwareFingerprint.Build(Inv(Gpu()), Host(cpu: null, os: " "));
        Assert.False(noCpuOs.Complete);
        Assert.Contains("cpu", noCpuOs.Unavailable);
        Assert.Contains("os-build", noCpuOs.Unavailable);

        Assert.False(EvaluationHardwareFingerprint.Build(null, Host()).Complete);
        Assert.False(EvaluationHardwareFingerprint.Build(
            new GpuInventoryStatus { Available = false }, Host()).Complete);
        Assert.False(EvaluationHardwareFingerprint.Build(Inv(), Host()).Complete);
        Assert.True(EvaluationHardwareFingerprint.Build(Inv(Gpu()), Host()).Complete);
    }

    [Fact]
    public void Unattested_fingerprint_differs_from_attested_one()
    {
        Assert.NotEqual(Fp(Inv(Gpu(driver: null))), Fp(Inv(Gpu(driver: "unavailable-x"))));
        Assert.NotEqual(Fp(Inv(Gpu(driver: null))), Fp(Inv(Gpu())));
    }

    [Fact]
    public void Legacy_fingerprint_is_recognized_and_never_equals_a_current_one()
    {
        string legacy = "dxgi-sha256:" + new string('a', 64);
        string current = Fp(Inv(Gpu()));
        Assert.True(EvaluationHardwareFingerprint.IsLegacyVersion(legacy));
        Assert.False(EvaluationHardwareFingerprint.IsCurrentVersion(legacy));
        Assert.False(EvaluationHardwareFingerprint.IsLegacyVersion(current));
        Assert.False(EvaluationHardwareFingerprint.IsCurrentVersion(null));
        Assert.False(EvaluationHardwareFingerprint.IsCurrentVersion(string.Empty));
        Assert.NotEqual(legacy, current);
    }

    [Fact]
    public void Fingerprint_contains_no_raw_identifiers()
    {
        string fp = Fp(Inv(Gpu(name: "Secret Name")), Host(cpu: "SerialABC123|X64", os: "10.0.1.1"));
        Assert.DoesNotContain("SerialABC123", fp);
        Assert.DoesNotContain("Secret", fp);
        Assert.Matches("^hw2-sha256:[0-9a-f]{64}$", fp);
    }

    [Fact]
    public void Real_host_facts_are_populated_without_throwing()
    {
        HostEvaluationFacts facts = HostEvaluationFacts.Current();
        Assert.True(facts.LogicalProcessors > 0);
        if (OperatingSystem.IsWindows()) Assert.False(string.IsNullOrWhiteSpace(facts.OsBuild));
    }

    [Theory]
    [InlineData(0x0020_0000_000F_17BEL, "32.0.15.6078")]
    [InlineData(0L, null)]
    [InlineData(-1L, null)]
    public void Dxgi_driver_version_formats_as_dotted_quad(long umd, string? expected) =>
        Assert.Equal(expected, DxgiGpuAdapterEnumerator.FormatDriverVersion(umd));

    [Fact]
    public void Driver_version_survives_inventory_copy() =>
        Assert.Equal("1.2.3.4", Inv(Gpu(driver: "1.2.3.4")).Adapters[0].DriverVersion);

    [Fact]
    public async Task Runtime_dependency_fingerprint_changes_when_a_sibling_dll_changes()
    {
        string dir = Directory.CreateTempSubdirectory("parux-rtdep-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "llama-server.exe"), new byte[] { 1, 2, 3 });
            string dll = Path.Combine(dir, "ggml-vulkan.dll");
            File.WriteAllBytes(dll, new byte[] { 9, 9, 9 });
            File.WriteAllText(Path.Combine(dir, "readme.txt"), "ignored");

            string a = await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None);
            Assert.StartsWith("rtv2-sha256:", a);
            Assert.Equal(a, await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None));

            File.WriteAllText(Path.Combine(dir, "readme.txt"), "still ignored");
            Assert.Equal(a, await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None));

            File.WriteAllBytes(dll, new byte[] { 9, 9, 8 }); // same size, different content
            string b = await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None);
            Assert.NotEqual(a, b);
            Assert.NotEqual(b, await RuntimeDependencyFingerprint.ComputeAsync(dir, "bb", CancellationToken.None));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Large_same_size_dll_swap_changes_the_fingerprint_even_with_identical_timestamps()
    {
        string dir = Directory.CreateTempSubdirectory("parux-rtdep-big-").FullName;
        try
        {
            string dll = Path.Combine(dir, "ggml-cuda.dll");
            byte[] one = new byte[9 * 1024 * 1024]; // above any size-only threshold
            byte[] two = (byte[])one.Clone();
            two[one.Length / 2] = 1;
            File.WriteAllBytes(dll, one);
            DateTime stamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(dll, stamp);
            string a = await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None);

            File.WriteAllBytes(dll, two);
            File.SetLastWriteTimeUtc(dll, stamp); // robocopy/zip-style preserved timestamp
            string b = await RuntimeDependencyFingerprint.ComputeAsync(dir, "aa", CancellationToken.None);
            Assert.NotEqual(a, b);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
    [Fact]
    public async Task Runtime_manifest_hash_is_unchanged_for_the_same_complete_ordinary_inventory()
    {
        string directory = Directory.CreateTempSubdirectory("parux-rtdep-v2-format-").FullName;
        try
        {
            string exe = Path.Combine(directory, "llama-server.exe");
            await File.WriteAllBytesAsync(exe, [1]);
            await File.WriteAllBytesAsync(Path.Combine(directory, "GGML-CUDA.DLL"), [2]);
            await File.WriteAllBytesAsync(Path.Combine(directory, "notes.txt"), [3]);
            // Reproduce the existing v2 format independently, including the duplicate executable
            // digest in its role as a sibling entry; the production read need not hash it twice.
            string exeHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new byte[] { 1 }));
            string dllHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new byte[] { 2 }));
            string previousManifest = $"exe={exeHash}|ggml-cuda.dll:1:{dllHash};llama-server.exe:1:{exeHash}";
            string expected = "rtv2-sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(previousManifest)));

            Assert.Equal(expected, await RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, exe, default));
            Assert.Equal(expected, await RuntimeDependencyFingerprint.ComputeAsync(directory, exeHash, default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Exactly_512_dependencies_attest_but_a_513th_is_never_silently_truncated()
    {
        string directory = Directory.CreateTempSubdirectory("parux-rtdep-full-").FullName;
        try
        {
            for (int i = 0; i < 511; i++) File.WriteAllBytes(Path.Combine(directory, $"a-{i:000}.dll"), [1]);
            string exe = Path.Combine(directory, "llama-server.exe");
            File.WriteAllBytes(exe, [2]);
            string within = await RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, exe, default);
            Assert.StartsWith(RuntimeDependencyFingerprint.Prefix, within);
            string overflow = Path.Combine(directory, "z-overflow.spv");
            File.WriteAllBytes(overflow, [3]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, exe, default));
            File.Delete(overflow);
            Assert.Equal(within, await RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, exe, default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Case_colliding_native_dependency_names_are_not_a_windows_identity()
    {
        string directory = Directory.CreateTempSubdirectory("parux-rtdep-case-").FullName;
        try
        {
            string first = Path.Combine(directory, "library.dll");
            string second = Path.Combine(directory, "Library.dll");
            File.WriteAllBytes(first, [1]);
            if (File.Exists(second)) return; // Cannot create this ambiguous inventory on the fixture volume.
            File.WriteAllBytes(second, [2]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, first, default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Linked_manifest_siblings_refuse_instead_of_hashing_their_target()
    {
        string fixture = Directory.CreateTempSubdirectory("parux-rtdep-link-").FullName;
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(fixture, "runtime")).FullName;
            string local = Path.Combine(directory, "llama-server.exe");
            File.WriteAllBytes(local, [1]);
            string outside = Path.Combine(fixture, "same-size.bin");
            File.WriteAllBytes(outside, [2]);
            if (OperatingSystem.IsWindows()) return; // Native reparse acceptance is separate.
            File.CreateSymbolicLink(Path.Combine(directory, "foreign.dll"), outside);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RuntimeDependencyFingerprint.ComputeWithExecutableAsync(directory, local, default));
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    private sealed class UnixRuntimeFixtureTheoryAttribute : TheoryAttribute
    {
        public UnixRuntimeFixtureTheoryAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires a symlink fixture; native Windows junction/reparse acceptance is separate.";
        }
    }

    [UnixRuntimeFixtureTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redirected_runtime_ancestors_cannot_attest_an_ordinary_inventory(bool readExecutable)
    {
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("parux-rtdep-ancestor-");
        try
        {
            string target = Directory.CreateDirectory(Path.Combine(fixture.FullName, "target")).FullName;
            string relativeRuntime = Path.Combine("ordinary", "runtime");
            string ordinaryRuntime = Directory.CreateDirectory(Path.Combine(target, relativeRuntime)).FullName;
            const string executableName = "llama-server.exe";
            File.WriteAllBytes(Path.Combine(ordinaryRuntime, executableName), [1]);
            File.WriteAllBytes(Path.Combine(ordinaryRuntime, "ggml-vulkan.dll"), [2]);
            string link = Path.Combine(fixture.FullName, "selected");
            Directory.CreateSymbolicLink(link, target);
            string redirectedRuntime = Path.Combine(link, relativeRuntime);

            Task<string> Capture(string runtime) => readExecutable
                ? RuntimeDependencyFingerprint.ComputeWithExecutableAsync(runtime, Path.Combine(runtime, executableName), default)
                : RuntimeDependencyFingerprint.ComputeAsync(runtime, "existing-executable-digest", default);

            Assert.StartsWith(RuntimeDependencyFingerprint.Prefix, await Capture(ordinaryRuntime));
            await Assert.ThrowsAsync<InvalidDataException>(() => Capture(redirectedRuntime));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cancellation_prevents_even_an_empty_runtime_manifest_from_attesting()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RuntimeDependencyFingerprint.ComputeAsync("unused", "irrelevant", cts.Token));
    }

}
