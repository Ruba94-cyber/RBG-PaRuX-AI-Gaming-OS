using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateCpuBundleAdmissionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-corporate-cpu-").FullName;
    private string Runtime => Path.Combine(_root, "LocalAI", "runtime");
    private const string Executable = "llama-server.exe";

    [Fact]
    public void Ordinary_missing_executable_cannot_hide_the_existing_bundle()
    {
        string older = CreateBundle("b9000", 4096);
        _ = CreateBundle("b10000", null);
        Assert.Equal(older, Readiness(CorporateCpuBundleState.Present).Directory);
    }

    [Fact]
    public void Exact_incomplete_selection_cannot_change_to_an_older_complete_build()
    {
        _ = CreateBundle("b9000", 4096);
        string newer = CreateBundle("b10000", 4095);
        Assert.Null(Readiness(CorporateCpuBundleState.Incomplete).Directory);
        // Standard Portable retains its existing directory selection behavior.
        Assert.Equal(newer, BundledCpuRuntimeSelection.FindDirectory(Runtime, Executable));
        var modelHub = CorporateOfflineReadiness.Inspect(_root);
        Assert.Contains("CPU engine INCOMPLETE", modelHub.ToStatusText(false), StringComparison.Ordinal);
        Assert.Contains("motore CPU INCOMPLETO", modelHub.ToStatusText(true), StringComparison.Ordinal);
        Assert.DoesNotContain(_root, modelHub.ToStatusText(false), StringComparison.Ordinal);
    }

    [Fact]
    public void Final_cpu_admission_requires_the_unchanged_exact_package_observation()
    {
        string older = CreateBundle("b9000", 4096);
        var initial = Readiness(CorporateCpuBundleState.Present);
        Assert.True(initial.MatchesRunnableBundle(Readiness(CorporateCpuBundleState.Present)));
        File.WriteAllBytes(Path.Combine(older, Executable), new byte[4097]);
        Assert.False(initial.MatchesRunnableBundle(Readiness(CorporateCpuBundleState.Present)));
        var current = Readiness(CorporateCpuBundleState.Present);
        _ = CreateBundle("b10000", 4097);
        Assert.False(current.MatchesRunnableBundle(Readiness(CorporateCpuBundleState.Present)));
        File.Delete(Path.Combine(Runtime, "llama.cpp-b10000-cpu", Executable));
        File.Delete(Path.Combine(older, Executable));
        Assert.False(current.MatchesRunnableBundle(Readiness(CorporateCpuBundleState.Missing)));
    }

    [UnixFixtureFact]
    public void Windows_equivalent_runtime_candidates_do_not_select_duplicate_or_fall_back()
    {
        _ = CreateBundle("b9000", 4096);
        string first = CreateBundle("b10000", 4096);
        string alias = CreateBundle("B10000", 4097);
        if (Directory.GetFileSystemEntries(Runtime).Length != 3) return; // Fixture requires case-sensitive storage.

        var probed = new List<string>();
        var observation = BundledCpuRuntimeSelection.ObserveCorporate(Runtime, Executable, path =>
        {
            probed.Add(path);
            return File.GetAttributes(path);
        });
        Assert.Equal(CorporateCpuBundleState.Unconfirmed, observation.State);
        Assert.DoesNotContain(first, probed);
        Assert.DoesNotContain(alias, probed);
        Assert.Null(Readiness(CorporateCpuBundleState.Unconfirmed).Directory);
    }

    [UnixFixtureFact]
    public void A_higher_unambiguous_runtime_does_not_depend_on_older_case_aliases()
    {
        _ = CreateBundle("b9000", 4096);
        _ = CreateBundle("B9000", 4097);
        string current = CreateBundle("b10000", 4096);
        Assert.Equal(current, Readiness(CorporateCpuBundleState.Present).Directory);
    }

    [UnixFixtureFact]
    public void Redirected_selected_executable_does_not_open_foreign_bytes_or_select_an_older_build()
    {
        _ = CreateBundle("b9000", 4096);
        string candidate = CreateBundle("b10000", null);
        string outside = Path.Combine(_root, "fixture-outside.bin");
        File.WriteAllBytes(outside, new byte[4096]);
        File.CreateSymbolicLink(Path.Combine(candidate, Executable), outside);
        Assert.Null(Readiness(CorporateCpuBundleState.Unconfirmed).Directory);
    }

    [UnixFixtureFact]
    public void Redirected_runtime_ancestor_refuses_the_entire_package_observation()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside", "runtime", "llama.cpp-b9000-cpu")).FullName;
        File.WriteAllBytes(Path.Combine(outside, Executable), new byte[4096]);
        Directory.CreateSymbolicLink(Path.Combine(_root, "LocalAI"), Path.Combine(_root, "outside"));
        Assert.Null(Readiness(CorporateCpuBundleState.Unconfirmed).Directory);
    }

    [Theory]
    [InlineData(CorporateCpuBundleObservation.MissingRecovery)]
    [InlineData(CorporateCpuBundleObservation.IncompleteRecovery)]
    [InlineData(CorporateCpuBundleObservation.UnconfirmedRecovery)]
    [InlineData(CorporateCpuBundleObservation.ChangedRecovery)]
    public void Diagnostics_offer_authorized_offline_package_repair_not_component_download(string message)
    {
        Assert.Equal(RuntimeRecoveryGuidance.Reason.CorporatePackageRuntime, RuntimeRecoveryGuidance.Classify(message));
        Assert.Contains("approved package", RuntimeRecoveryGuidance.Describe(message, false), StringComparison.Ordinal);
        Assert.Contains("pacchetto autorizzato", RuntimeRecoveryGuidance.Describe(message, true), StringComparison.Ordinal);
        Assert.DoesNotContain("download", RuntimeRecoveryGuidance.Describe(message, false), StringComparison.OrdinalIgnoreCase);
    }

    private CorporateCpuBundleObservation Readiness(CorporateCpuBundleState expected)
    {
        var core = BundledCpuRuntimeSelection.ObserveCorporate(Runtime, Executable);
        var modelHub = CorporateOfflineReadiness.Inspect(_root);
        Assert.Equal(expected, core.State);
        Assert.Equal(core.State, modelHub.CpuBundleState);
        Assert.Equal(core.Directory != null, modelHub.CpuRuntimePresent);
        return core;
    }

    private string CreateBundle(string tag, int? bytes)
    {
        string candidate = Directory.CreateDirectory(Path.Combine(Runtime, $"llama.cpp-{tag}-cpu")).FullName;
        if (bytes is int count) File.WriteAllBytes(Path.Combine(candidate, Executable), new byte[count]);
        return candidate;
    }

    private sealed class UnixFixtureFactAttribute : FactAttribute
    {
        public UnixFixtureFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Native Windows reparse acceptance requires a separately authorized fixture.";
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
