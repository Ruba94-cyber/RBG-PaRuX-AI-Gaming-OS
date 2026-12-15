using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InstalledDecodeReviewTests
{
    private static readonly DateTime WriteUtc = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Recorded = WriteUtc.AddHours(2);
    private static readonly DateTime NowUtc = WriteUtc.AddDays(1);

    private static ManagedModelInfo FileRow() => new()
    {
        FileName = "fixture.gguf", FilePath = "fixture.gguf", SizeBytes = 37, LastWriteTimeUtc = WriteUtc,
        LastBenchmarkTokensPerSecond = 12.5, LastBenchmarkUtc = Recorded
    };

    private static ModelBenchmarkSummary History() => new()
    {
        ModelPath = "fixture.gguf", SizeBytes = 37, ObservedModelWriteUtc = WriteUtc,
        AverageTokensPerSecond = 12.5, LastMeasuredUtc = Recorded,
        Backend = "Vulkan", HardwareKey = "Vulkan | Fixture GPU",
        MeasuredGeneratedTokens = 128, MeasuredRepetitions = 3, CompletedRunCount = 2
    };

    [Fact]
    public void Details_survive_transport_and_keep_reported_history_separate_from_actual_current_performance()
    {
        var row = FileRow();
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.DoesNotContain("savedDecodeEvidence", JsonSerializer.Serialize(row, wire));
        row.SavedDecodeEvidence = ModelBenchmarkService.DescribeInstalledDecodeEvidence(row, History(), NowUtc);
        Assert.NotNull(row.SavedDecodeEvidence);
        var roundTrip = JsonSerializer.Deserialize<ManagedModelInfo>(JsonSerializer.Serialize(row, wire), wire)!;
        Assert.Equal(row.SavedDecodeEvidence, roundTrip.SavedDecodeEvidence);

        var en = ModelHubRowPresentation.InstalledSavedDecode(roundTrip, NowUtc, false);
        var it = ModelHubRowPresentation.InstalledSavedDecode(roundTrip, NowUtc, true);
        Assert.Equal("12.5 tok/s saved", ModelHubRowPresentation.InstalledSavedDecodeBadge(roundTrip, false));
        Assert.Equal("12,5 tok/s salvati", ModelHubRowPresentation.InstalledSavedDecodeBadge(roundTrip, true));
        Assert.Contains("not a current Chat test", en.Detail);
        Assert.Contains("non è un test Chat attuale", it.Detail);
        Assert.Contains("2026-12-01 02:00:00 UTC", en.Scope);
        Assert.Contains("Reported backend: Vulkan", en.Scope);
        Assert.Contains("Reported device: Fixture GPU", en.Scope);
        Assert.Contains("128 synthetic decode tokens, 3 repetitions, 2 saved samples", en.Scope);
        Assert.Contains("Does not verify current physical GPU", en.Scope);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("file")]
    [InlineData("write")]
    [InlineData("device-prefixed-as-path")]
    [InlineData("foreign-backend-prefix")]
    [InlineData("bidi-label")]
    [InlineData("unknown")]
    [InlineData("future")]
    [InlineData("no-measurements")]
    [InlineData("infinite")]
    [InlineData("split")]
    public void Contradictory_or_unbound_history_does_not_create_detailed_installed_evidence(string boundary)
    {
        var model = FileRow();
        var summary = History();
        switch (boundary)
        {
            case "size": summary.SizeBytes++; break;
            case "file": summary.ModelPath += ".copy"; break;
            case "write": summary.ObservedModelWriteUtc = WriteUtc.AddTicks(1); break;
            case "device-prefixed-as-path": summary.HardwareKey = "Vulkan | private/device"; break;
            case "foreign-backend-prefix": summary.HardwareKey = "CUDA | Fixture GPU"; break;
            case "bidi-label": summary.HardwareKey = "Vulkan | Fixture\u202EGPU"; break;
            case "unknown": summary.HardwareKey = "Vulkan | unknown"; break;
            case "future": summary.LastMeasuredUtc = NowUtc.AddHours(1); break;
            case "no-measurements": summary.CompletedRunCount = 0; break;
            case "infinite": summary.AverageTokensPerSecond = double.PositiveInfinity; break;
            case "split": model.SplitSet = new ManagedModelSplitInfo { Complete = true }; break;
        }
        Assert.Null(ModelBenchmarkService.DescribeInstalledDecodeEvidence(model, summary, NowUtc));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("mismatched-date")]
    [InlineData("date-with-no-utc")]
    [InlineData("path-shaped-label")]
    public void Legacy_and_inconsistent_scope_keep_only_a_historical_rate(string boundary)
    {
        var row = FileRow();
        row.SavedDecodeEvidence = new(Recorded, "Vulkan", "Fixture GPU", 128, 3, 2);
        switch (boundary)
        {
            case "legacy": row.SavedDecodeEvidence = null; break;
            case "mismatched-date": row.LastBenchmarkUtc = Recorded.AddTicks(1); break;
            case "date-with-no-utc": row.LastBenchmarkUtc = DateTime.SpecifyKind(Recorded, DateTimeKind.Unspecified); break;
            case "path-shaped-label": row.SavedDecodeEvidence = row.SavedDecodeEvidence with { ReportedDevice = "device/path" }; break;
        }
        var result = ModelHubRowPresentation.InstalledSavedDecode(row, NowUtc, false);
        Assert.Null(result.Scope);
        Assert.Contains("historical measurement; workload details unavailable", result.Detail);
        Assert.DoesNotContain("Fixture GPU", result.Detail);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    public void Nonpositive_or_nonfinite_speed_is_not_shown(double rate)
    {
        var row = FileRow();
        row.LastBenchmarkTokensPerSecond = rate;
        Assert.Null(ModelHubRowPresentation.InstalledSavedDecodeBadge(row, false));
        Assert.Null(ModelHubRowPresentation.InstalledSavedDecode(row, NowUtc, false).Scope);
    }

    [Fact]
    public void Detail_uses_the_mounted_inventory_row_and_only_owner_inventory_emits_scope()
    {
        string root = FindRoot();
        string program = File.ReadAllText(Path.Combine(root, "src/PaRuX.Server/Program.cs"));
        int first = program.IndexOf("app.MapGet(\"/api/v1/models/library\"", StringComparison.Ordinal);
        int last = program.IndexOf("return Results.Ok(library);", first, StringComparison.Ordinal);
        string endpoint = program[first..last];
        Assert.Contains("bool owner = DesktopOwnerRouteExtensions.IsDesktopOwner(context);", endpoint);
        Assert.Matches(@"if \(owner\)\s+model\.SavedDecodeEvidence = ModelBenchmarkService\.DescribeInstalledDecodeEvidence", endpoint);

        string view = File.ReadAllText(Path.Combine(root, "src/PaRuX.App/Views/ModelHubView.cs"));
        int section = view.IndexOf("private void RenderInstalled(", StringComparison.Ordinal);
        Assert.True(section >= 0);
        string installed = view[section..];
        Assert.Contains("_managedModels.Any(row => ReferenceEquals(row, model))", installed);
        Assert.Contains("ReferenceEquals(border.Child, card)", installed);
        Assert.Contains("reviewedDecode.Scope", installed);
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? path = new(Directory.GetCurrentDirectory()); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln"))) return path.FullName;
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }
}
