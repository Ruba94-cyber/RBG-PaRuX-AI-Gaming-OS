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

    [Theory]
    [InlineData("vcruntime140.dll", false)]
    [InlineData("vcruntime140_1.dll", true)]
    [InlineData("msvcp140.dll", false)]
    [InlineData("msvcp140_1.dll", true)]
    public void Missing_or_empty_required_app_local_file_never_uses_an_older_or_system_copy(string leaf, bool empty)
    {
        _ = CreateBundle("b9000", 4096);
        string current = CreateBundle("b10000", 4096);
        string member = Path.Combine(current, leaf);
        if (empty) File.WriteAllBytes(member, []);
        else File.Delete(member);
        Assert.Null(Readiness(CorporateCpuBundleState.Incomplete).Directory);
        Assert.Equal(current, BundledCpuRuntimeSelection.FindDirectory(Runtime, Executable));
    }

    [Fact]
    public void App_local_metadata_change_retires_the_exact_executable_and_dependency_observation()
    {
        string selected = CreateBundle("b10000", 4096);
        var before = Readiness(CorporateCpuBundleState.Present);
        Assert.True(before.MatchesRunnableBundle(Readiness(CorporateCpuBundleState.Present)));
        File.WriteAllBytes(Path.Combine(selected, "msvcp140_1.dll"), new byte[] { 1, 2, 3, 4 });
        var after = Readiness(CorporateCpuBundleState.Present);
        Assert.Equal(before.Bytes, after.Bytes);
        Assert.Equal(before.LastWriteUtcTicks, after.LastWriteUtcTicks);
        Assert.False(before.MatchesRunnableBundle(after));
    }

    [Theory]
    [InlineData(FileAttributes.Offline)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    [InlineData(FileAttributes.ReparsePoint)]
    public void Deferred_or_redirected_app_local_files_are_not_reported_as_ordinary_missing(FileAttributes unsafeFlag)
    {
        _ = CreateBundle("b9000", 4096);
        string selected = CreateBundle("b10000", 4096);
        string member = Path.Combine(selected, "vcruntime140_1.dll");
        var observed = BundledCpuRuntimeSelection.ObserveCorporate(Runtime, Executable, path =>
            File.GetAttributes(path) | (path == member ? unsafeFlag : 0));
        Assert.Equal(CorporateCpuBundleState.Unconfirmed, observed.State);
        Assert.Null(observed.Directory);
    }

    [UnixFixtureFact]
    public void Case_equivalent_app_local_names_never_supply_package_readiness()
    {
        _ = CreateBundle("b9000", 4096);
        string selected = CreateBundle("b10000", 4096);
        File.WriteAllBytes(Path.Combine(selected, "MSVCP140.dll"), [1]);
        if (Directory.GetFiles(selected).Length != 6) return;
        Assert.Null(Readiness(CorporateCpuBundleState.Unconfirmed).Directory);
    }

    [Fact]
    public void Corporate_packaged_cpu_gate_and_preflight_share_the_existing_builder_member_names()
    {
        string? repository = AppContext.BaseDirectory;
        while (repository is not null && !File.Exists(Path.Combine(repository, "scripts", "build-corporate-lite.ps1")))
            repository = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repository));
        Assert.NotNull(repository);
        string source = File.ReadAllText(Path.Combine(repository, "scripts", "build-corporate-lite.ps1"));
        foreach (string required in new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll" })
        {
            Assert.Contains("\"" + required + "\"", source, StringComparison.Ordinal);
            Assert.Contains(required, BundledCpuRuntimeSelection.CorporateWindowsCpuMembers);
        }
        string runtime = File.ReadAllText(Path.Combine(repository, "src", "PaRuX.Server", "LocalAiProcessManager.cs"));
        int a = runtime.IndexOf("private async Task<RuntimeResult> StartCorporateCpuTextAsync", StringComparison.Ordinal);
        int b = runtime.IndexOf("CorporateCpuMemoryPlanner.ForModel(model, ram", a, StringComparison.Ordinal);
        string entry = runtime[a..b];
        int check = entry.IndexOf("LocalAiPaths.ObserveBundledCorporateCpuRuntime()", StringComparison.Ordinal);
        int refuse = entry.IndexOf("if (runtime == null) return", StringComparison.Ordinal);
        int stop = entry.IndexOf("!StopText()", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < refuse && refuse < stop);
        int final = runtime.IndexOf("!bundle.MatchesRunnableBundle(LocalAiPaths.ObserveBundledCorporateCpuRuntime())", b, StringComparison.Ordinal);
        Assert.True(final > b);
        Assert.Contains("CorporateCpuBundleObservation.ChangedRecovery", runtime[final..]);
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
        CorporateCpuPackageFixture.WriteAppLocalDependencies(candidate);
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
