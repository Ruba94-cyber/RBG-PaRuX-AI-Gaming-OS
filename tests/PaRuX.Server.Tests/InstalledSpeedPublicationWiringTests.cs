using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InstalledSpeedPublicationWiringTests
{
    [Theory]
    [InlineData("Program.cs", "/api/v1/models/library", "/api/v1/models/library/{fileName}", "model, summary, observedUtc")]
    [InlineData("MobileControlEndpoints.cs", "/api/v1/chat/model-routing/models", "/api/v1/mobile/skills", "model, benchmark, observedUtc")]
    public void Lists_require_unique_saved_evidence_and_current_file_before_publishing_a_rate(
        string file, string route, string next, string arguments)
    {
        string source = ReadServerSource(file);
        int start = source.IndexOf("\"" + route + "\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("\"" + next + "\"", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string endpoint = source[start..end];
        Assert.Contains("UniqueInstalledSummariesByPath(benchmarks.ListModels())", endpoint);
        int check = endpoint.IndexOf("MatchesCurrentInstalledSpeedObservation(" + arguments + ")", StringComparison.Ordinal);
        int publish = endpoint.IndexOf(".AverageTokensPerSecond", StringComparison.Ordinal);
        Assert.True(check >= 0 && publish > check);
        Assert.DoesNotContain("ObservedInputFileStamp", endpoint);
    }

    [Fact]
    public void Explicit_inspection_rechecks_the_current_file_not_the_legacy_path_average()
    {
        string source = ReadServerSource("SmartRouterService.cs");
        int start = source.IndexOf("private static double? CurrentHistoricalSpeed", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("private static bool IsPositiveFiniteSpeed", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string inspection = source[start..end];
        Assert.Contains("ObserveHistoricalModelFile(path)", inspection);
        Assert.Contains("MatchesCurrentInstalledSpeedObservation(current, summary, DateTime.UtcNow)", inspection);
        Assert.DoesNotContain("GetAverageTokensPerSecond", inspection);
        Assert.Contains("ReadHistoricalBenchmarksForInspection(includeHistoricalInspection, _benchmarks.ListModels)", source);
    }

    [Fact]
    public void Exact_manual_choice_reports_only_its_own_still_bound_history()
    {
        string source = ReadServerSource("SmartRouterService.cs");
        int start = source.IndexOf("private CandidateEvidenceDto GetExactManagedModelEvidence", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("private static bool PathsEqual", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string receipt = source[start..end];
        Assert.Contains("GetCurrentSavedDecodeRate(path)", receipt);
        Assert.Contains("BenchmarkIsHistorical = history.HasValue", receipt);
        Assert.DoesNotContain("GetAverageTokensPerSecond", receipt);
        Assert.DoesNotContain("ListModels(", receipt);
    }

    private static string ReadServerSource(string file)
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (DirectoryInfo? root = new(start); root != null; root = root.Parent)
            {
                string path = Path.Combine(root.FullName, "src", "PaRuX.Server", file);
                if (File.Exists(Path.Combine(root.FullName, "PaRuX.sln")) && File.Exists(path)) return File.ReadAllText(path);
            }
        }
        throw new FileNotFoundException("Repository source is unavailable.");
    }
}
