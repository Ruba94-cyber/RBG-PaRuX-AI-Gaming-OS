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
