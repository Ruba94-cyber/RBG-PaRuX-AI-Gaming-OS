using PaRuX.Server;
using Xunit;
using static PaRuX.Server.LocalAiProcessManager;

namespace PaRuX.Server.Tests;

public sealed class PrewarmedMediaAdoptionTests
{
    private static readonly ManagedProcessRecord Original = new(101, 1000, "fixture");

    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    public void Only_the_same_current_owned_listener_retires_unused_expiry(bool current, bool firstExact, bool listener,
        bool crossesProbeUnchanged, bool adopted)
    {
        var scope = new PrewarmedMediaAdoption();
        scope.RecordUnused(Original);
        int captures = 0;
        var replacement = Original with { StartTimeUtcTicks = Original.StartTimeUtcTicks + 1 };
        scope.TryAdopt(() => current, () => ++captures == 1
            ? (firstExact ? Original : replacement)
            : (crossesProbeUnchanged ? Original : replacement),
            pid => pid == Original.ProcessId && listener);
        Assert.Equal(!adopted, scope.AllowsUnusedExpiry(Original));
        Assert.False(scope.AllowsUnusedExpiry(replacement));
    }

    [Fact]
    public void A_late_Gaming_or_cancellation_observation_does_not_consume_the_expiry()
    {
        var scope = new PrewarmedMediaAdoption();
        scope.RecordUnused(Original);
        bool current = true;
        scope.TryAdopt(() => current, () => Original, _ => { current = false; return true; });
        Assert.True(scope.AllowsUnusedExpiry(Original));
    }

    [Fact]
    public void A_new_prewarm_remains_independently_eligible_for_unused_expiry()
    {
        var scope = new PrewarmedMediaAdoption();
        scope.RecordUnused(Original);
        scope.TryAdopt(() => true, () => Original, _ => true);
        var replacement = Original with { ProcessId = Original.ProcessId + 1 };
        scope.RecordUnused(replacement);
        Assert.True(scope.AllowsUnusedExpiry(replacement));
        Assert.False(scope.AllowsUnusedExpiry(Original));
    }

    [Fact]
    public void Explicit_success_only_claims_the_prewarm_and_never_replaces_general_idle_ownership()
    {
        const string relative = "src/PaRuX.Server/LocalAiProcessManager.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("StartMediaAsync(ct, explicitOwnerStart: false)", source);
        Assert.Contains("StartMediaAsync(ct, explicitOwnerStart: true, attestedReplacement)", source);
        Assert.Contains("if (explicitOwnerStart && launched.Success)", source);
        Assert.Contains("_prewarmedMediaAdoption.AllowsUnusedExpiry(expected) && TryStopExactPrewarmedMedia(expected)", source);
        int release = source.IndexOf("internal async Task<bool?> TryReleaseIdleMediaAssistantAsync", StringComparison.Ordinal);
        int stop = source.IndexOf("private bool TryStopObservedAssistant", StringComparison.Ordinal);
        Assert.True(release >= 0 && release < stop);
        Assert.DoesNotContain("_prewarmedMediaAdoption", source[release..stop]);
    }
}
