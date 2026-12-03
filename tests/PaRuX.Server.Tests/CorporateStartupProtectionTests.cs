using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateStartupProtectionTests
{
    [Fact]
    public void Corporate_protection_checks_before_creation_and_protects_only_the_existing_two_directories()
    {
        var calls = new List<string>();
        ServerState.ProtectCorporateDirectories("owned data", "owned server",
            () => { calls.Add("check"); return false; },
            path => calls.Add("create " + path),
            path => { calls.Add("protect " + path); return true; });

        Assert.Equal(new[] { "check", "create owned server", "check", "protect owned data", "protect owned server" }, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Corporate_protection_refuses_a_failed_path_check_without_changing_permissions(bool firstCheck)
    {
        var calls = new List<string>();
        int checks = 0;
        Assert.Throws<UnauthorizedAccessException>(() => ServerState.ProtectCorporateDirectories(
            "owned data", "owned server",
            () => { calls.Add("check"); return ++checks == (firstCheck ? 1 : 2); },
            _ => calls.Add("create"),
            _ => { calls.Add("protect"); return true; }));

        Assert.Equal(firstCheck ? new[] { "check" } : new[] { "check", "create", "check" }, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Corporate_protection_stops_when_either_directory_cannot_be_protected(bool dataProtected)
    {
        var scope = new List<string>();
        var failure = Assert.Throws<UnauthorizedAccessException>(() => ServerState.ProtectCorporateDirectories(
            "owned data", "owned server", () => false, _ => { },
            path => { scope.Add(path); return path == "owned data" && dataProtected; }));

        Assert.Equal(dataProtected ? new[] { "owned data", "owned server" } : new[] { "owned data" }, scope);
        Assert.Equal(ServerState.CorporateStorageFailureMessage, failure.Message);
    }

    [Fact]
    public void Corporate_bootstrap_guard_runs_after_admission_and_before_storage_with_a_publication_recheck()
    {
        string core = Path.Combine(FindRepoRoot(), "src", "PaRuX.Server");
        string program = File.ReadAllText(Path.Combine(core, "Program.cs"));
        int testingGate = program.IndexOf("if (!builder.Environment.IsEnvironment(\"Testing\"))", StringComparison.Ordinal);
        int admission = program.IndexOf("SingleInstanceGuard.TryAcquire(", StringComparison.Ordinal);
        int early = program.IndexOf("ServerState.ProtectCorporateStorageBeforeUse();", StringComparison.Ordinal);
        int baseline = program.IndexOf("BundledBaselineRuntimeBootstrap.Initialize();", StringComparison.Ordinal);
        int gateway = program.IndexOf("GatewaySettings.Load(ServerState.StateDirectory)", StringComparison.Ordinal);
        int watchers = program.IndexOf("KnowledgeWebWatchEndpoints.RestoreWatchers(", StringComparison.Ordinal);
        Assert.True(testingGate >= 0 && testingGate < admission && admission < early && early < baseline
                    && baseline < gateway && gateway < watchers);
        string admissionBlock = program[testingGate..baseline];
        Assert.Contains("ServerState.TryWriteStartFailure(ServerState.CorporateStorageFailureMessage)", admissionBlock);
        Assert.Contains("Environment.Exit(1);", admissionBlock[admissionBlock.IndexOf(
            "ServerState.ProtectCorporateStorageBeforeUse();", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("ex.Message", program[early..baseline]);

        string state = File.ReadAllText(Path.Combine(core, "ServerState.cs"));
        Assert.Contains("if (!CorporateMode.IsActive || !OperatingSystem.IsWindows()) return;", state);
        int publish = state.IndexOf("public void Publish()", StringComparison.Ordinal);
        int recheck = state.IndexOf("ProtectCorporateStorageBeforeUse();", publish, StringComparison.Ordinal);
        int token = state.IndexOf("PublishAtomically(BootstrapPath, bootstrap);", publish, StringComparison.Ordinal);
        Assert.True(publish >= 0 && publish < recheck && recheck < token);
        Assert.Contains("!LocalFileProtection.RestrictToCurrentUser(BootstrapPath)", state[token..]);
    }

    private static string FindRepoRoot()
    {
        for (string? path = AppContext.BaseDirectory; path is not null; path = Path.GetDirectoryName(path))
            if (File.Exists(Path.Combine(path, "PaRuX.sln"))) return path;
        throw new DirectoryNotFoundException("PaRuX checkout was not found.");
    }
}
