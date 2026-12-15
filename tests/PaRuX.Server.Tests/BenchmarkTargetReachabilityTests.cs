using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BenchmarkTargetReachabilityTests
{
    [Theory]
    [InlineData("exact", 1, true)]
    [InlineData("unreachable", 1, true)]
    [InlineData("wrong-name", 0, false)]
    [InlineData("changed-endpoint", 0, false)]
    [InlineData("unconfigured", 0, false)]
    [InlineData("changed-during-probe", 1, false)]
    [InlineData("remote-class-changed", 1, false)]
    public async Task Checks_only_the_exact_reviewed_target_and_refuses_retired_results(string scenario, int calls, bool exposes)
    {
        const string endpoint = "http://127.0.0.1:11434";
        var request = new SetExternalTextProviderRequest { ProviderName = "Ollama", Endpoint = endpoint };
        int reads = 0;
        int sent = 0;
        ExternalTextProviderStatus Read()
        {
            reads++;
            return new ExternalTextProviderStatus
            {
                Configured = scenario != "unconfigured",
                ProviderName = scenario == "wrong-name" ? "fixture" : request.ProviderName,
                Endpoint = scenario == "changed-endpoint" || (scenario == "changed-during-probe" && reads > 1)
                    ? "http://127.0.0.1:1234" : endpoint,
                IsRemote = scenario == "remote-class-changed" && reads > 1
            };
        }
        Task<bool> Probe(string target, CancellationToken ct)
        {
            sent++;
            return Task.FromResult(scenario != "unreachable");
        }
        ExternalTextProviderStatus? result = await BenchmarkTargetReachability.CheckAsync(request, Read, Probe, CancellationToken.None);
        Assert.Equal(calls, sent);
        Assert.Equal(exposes, result is not null);
        if (exposes) Assert.Equal(scenario != "unreachable", result!.Reachable);
    }

    [Fact]
    public async Task Cancellation_after_contact_cannot_publish_a_reachability_status()
    {
        using var cancellation = new CancellationTokenSource();
        var request = new SetExternalTextProviderRequest { ProviderName = "Fixture", Endpoint = "http://127.0.0.1:1234" };
        ExternalTextProviderStatus Read() => new() { Configured = true, ProviderName = request.ProviderName, Endpoint = request.Endpoint };
        Task<bool> Probe(string target, CancellationToken ct) { cancellation.Cancel(); return Task.FromResult(true); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BenchmarkTargetReachability.CheckAsync(request, Read, Probe, cancellation.Token));
    }

    [Fact]
    public void Settings_refresh_uses_only_the_saved_target_and_click_runs_the_reviewed_probe()
    {
        string service = Source("src/PaRuX.Server/ExternalTextProviderService.cs");
        string view = Source("src/PaRuX.App/Views/SettingsView.xaml.cs");
        string routes = Source("src/PaRuX.Server/Program.cs");
        int begin = service.IndexOf("internal ExternalTextProviderStatus ReadBenchmarkTargetRegistration()", StringComparison.Ordinal);
        int end = service.IndexOf("internal Task<ExternalTextProviderStatus?> ProbeReviewedBenchmarkTargetAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        Assert.DoesNotContain("ProbeAsync", service[begin..end]);
        int registration = routes.IndexOf("app.MapGet(\"/api/v1/ai/backends/external/registration\"", StringComparison.Ordinal);
        int probe = routes.IndexOf("app.MapPost(\"/api/v1/ai/backends/external/reachability\"", StringComparison.Ordinal);
        Assert.True(registration >= 0 && probe > registration);
        Assert.Contains("context.Items[\"PaRuXOwner\"] as string != \"desktop\"", routes[registration..probe]);
        Assert.Contains("provider.ReadBenchmarkTargetRegistration()", routes[registration..probe]);
        int refresh = view.IndexOf("private async Task RefreshExternalBackendAsync()", StringComparison.Ordinal);
        int clicked = view.IndexOf("private async void CheckBenchmarkTarget_Click", StringComparison.Ordinal);
        Assert.True(refresh >= 0 && clicked > refresh);
        Assert.Contains("GetRegistrationAsync", view[refresh..clicked]);
        Assert.DoesNotContain("ProbeReviewedTargetAsync", view[refresh..clicked]);
        Assert.Contains("ProbeReviewedTargetAsync(name, endpoint, check.Token)", view[clicked..]);
    }

    private static string Source(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
