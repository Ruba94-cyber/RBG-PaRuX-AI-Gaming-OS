using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateShortlistGamingEpochWiringTests
{
    [Fact]
    public void Measured_shortlist_observes_one_canonical_gaming_epoch_from_owner_admission_to_publication()
    {
        const string relative = "src/PaRuX.Server/CandidateUtilityEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int mapping = source.IndexOf("app.MapPost(\"/api/v1/models/candidate-utility/measured-shortlist\"", StringComparison.Ordinal);
        int nextMapping = source.IndexOf("app.MapGet(", mapping, StringComparison.Ordinal);
        Assert.Contains("() => runtime.GamingCancellationToken", source[mapping..nextMapping]);

        int start = source.IndexOf("private static async Task<IResult> ReadMeasuredShortlistAsync(", StringComparison.Ordinal);
        int end = source.IndexOf("private static async Task<IResult> ReadMeasuredShortlistCoreAsync(", start, StringComparison.Ordinal);
        string route = source[start..end];
        int owner = route.IndexOf("if (!IsDesktopLoopbackOwner(context))", StringComparison.Ordinal);
        int noStore = route.IndexOf("CacheControl = \"no-store\"", StringComparison.Ordinal);
        int captured = route.IndexOf("CancellationToken gamingEpoch = captureGamingEpoch();", StringComparison.Ordinal);
        int admitted = route.IndexOf("if (!gate.Wait(0, caller))", StringComparison.Ordinal);
        int observed = route.IndexOf("result = await ReadMeasuredShortlistCoreAsync", StringComparison.Ordinal);
        int callerBoundary = route.IndexOf("caller.ThrowIfCancellationRequested();", observed, StringComparison.Ordinal);
        int result = route.IndexOf(": result;", callerBoundary, StringComparison.Ordinal);
        Assert.True(owner >= 0 && noStore > owner && captured > noStore && admitted > captured
            && observed > admitted && callerBoundary > observed && result > callerBoundary);
        Assert.Contains("if (isGamingActive() || gamingEpoch.IsCancellationRequested) return GamingConflict();", route[captured..admitted]);
        Assert.Contains("CreateLinkedTokenSource(work.Token, gaming.Token, gamingEpoch)", route[admitted..observed]);
        Assert.Contains("CancelOnGamingAsync(isGamingActive, gaming, stopMonitoring.Token)", route[admitted..observed]);
        Assert.Contains("work.CancelAfter(TimeSpan.FromSeconds(30));", route[admitted..observed]);
        Assert.Contains("shortlist_time_budget_exceeded", route[callerBoundary..result]);
        Assert.Contains("if (gaming.IsCancellationRequested || isGamingActive() || gamingEpoch.IsCancellationRequested) return GamingConflict();",
            route[callerBoundary..result]);
    }
}
