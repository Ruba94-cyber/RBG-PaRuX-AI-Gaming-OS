using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelBenchmarkDisplayCohortTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string FileStamp = ModelBenchmarkInput.SingleFileObservation(16, Start, Start)!;
    private static readonly string Path = System.IO.Path.GetFullPath("synthetic-cable-label.gguf");

    private static ModelBenchmarkRun Observation(int hour, double rate, int tokens = 128, int repeats = 3,
        string key = "CUDA | fixture", string status = "completed", string? path = null) => new()
    {
        ModelPath = path ?? Path, Id = hour.ToString(), StartedUtc = Start.AddHours(hour),
        CompletedUtc = Start.AddHours(hour).AddMinutes(1), Backend = "CUDA", HardwareKey = key,
        GeneratedTokens = tokens, Repetitions = repeats, Status = status, TokensPerSecond = rate,
        InputFileObservation = FileStamp
    };

    [Fact]
    public void A_reported_emitter_build_is_not_averaged_with_a_different_or_missing_build()
    {
        var old = Observation(1, 200);
        old.ReportedBenchBuild = "llama-bench-v1:11111111:1023";
        var legacy = Observation(2, 300);
        var same = Observation(3, 32);
        var newest = Observation(4, 28);
        same.ReportedBenchBuild = newest.ReportedBenchBuild = "llama-bench-v1:22222222:1024";

        var summary = ModelBenchmarkService.DescribeSavedSpeed(Path, "Fixture", 16, Start, Start.AddHours(5),
            FileStamp, [newest, same, legacy, old]);

        Assert.Equal(newest.ReportedBenchBuild, summary.ReportedBenchBuild);
        Assert.Equal(2, summary.CompletedRunCount);
        Assert.Equal(30, summary.AverageTokensPerSecond);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("workload")]
    [InlineData("build")]
    [InlineData("same-cohort")]
    public void Tied_latest_timestamps_cannot_choose_between_different_speed_cohorts(string difference)
    {
        var older = Observation(1, 21);
        var left = Observation(3, 30);
        var right = Observation(3, 34, tokens: difference == "workload" ? 64 : 128,
            key: difference == "device" ? "CUDA | alternate" : "CUDA | fixture");
        right.Id += "-other";
        if (difference == "build") right.ReportedBenchBuild = "llama-bench-v1:11111111:1023";

        var summary = ModelBenchmarkService.DescribeSavedSpeed(Path, "Fixture", 16, Start, Start.AddHours(5),
            FileStamp, [right, left, older]);

        Assert.Same(right, summary.LastRun);
        if (difference == "same-cohort")
        {
            Assert.Equal(3, summary.CompletedRunCount);
            Assert.Equal((30 + 34 + 21) / 3d, summary.AverageTokensPerSecond!.Value, 10);
        }
        else
        {
            Assert.Equal(0, summary.CompletedRunCount);
            Assert.Null(summary.LastMeasuredUtc);
            Assert.Null(summary.AverageTokensPerSecond);
        }
    }

    [Fact]
    public void Display_uses_latest_completed_comparable_workload_not_latest_attempt()
    {
        var failed = Observation(9, 900, status: "failed");
        var expectedLatest = Observation(6, 32);
        var summary = ModelBenchmarkService.DescribeSavedSpeed(Path, "Synthetic", 16, Start, Start.AddHours(10), FileStamp,
            [failed, expectedLatest, Observation(5, 400, tokens: 64), Observation(4, 800, repeats: 5),
             Observation(3, 300, key: "CUDA | other"), Observation(2, 28), Observation(1, 500, path: Path + ".copy")]);
        Assert.Same(failed, summary.LastRun);
        Assert.Equal(expectedLatest.CompletedUtc, summary.LastMeasuredUtc);
        Assert.Equal(FileStamp, summary.ObservedInputFileStamp);
        Assert.DoesNotContain("file-meta-v1", System.Text.Json.JsonSerializer.Serialize(summary));
        Assert.Equal(30, summary.AverageTokensPerSecond);
        Assert.Equal(2, summary.CompletedRunCount);
        Assert.Equal(128, summary.MeasuredGeneratedTokens);
        Assert.Equal(3, summary.MeasuredRepetitions);
        Assert.Equal("CUDA | fixture", summary.HardwareKey);
    }

    [Theory]
    [InlineData("before-file")]
    [InlineData("equal-observation")]
    [InlineData("future-report")]
    [InlineData("regressed-finish")]
    [InlineData("non-utc")]
    [InlineData("missing-device")]
    [InlineData("empty-device")]
    [InlineData("nonfinite")]
    [InlineData("legacy-without-stamp")]
    [InlineData("malformed-stamp")]
    [InlineData("unobserved-current-file")]
    [InlineData("creation-change")]
    public void Unconfirmed_evidence_remains_visible_as_attempt_but_not_measured_speed(string boundary)
    {
        var run = Observation(1, 30);
        DateTime wrote = Start;
        string? fileObservation = FileStamp;
        switch (boundary)
        {
            case "before-file": wrote = Start.AddHours(1).AddTicks(1); break;
            case "equal-observation": wrote = Start.AddHours(1); break;
            case "future-report": run.CompletedUtc = Start.AddHours(3); break;
            case "regressed-finish": run.CompletedUtc = run.StartedUtc.AddTicks(-1); break;
            case "non-utc": run.StartedUtc = DateTime.SpecifyKind(run.StartedUtc, DateTimeKind.Unspecified); break;
            case "missing-device": run.HardwareKey = "CUDA | unknown"; break;
            case "empty-device": run.HardwareKey = "CUDA | "; break;
            case "nonfinite": run.TokensPerSecond = double.PositiveInfinity; break;
            case "legacy-without-stamp": run.InputFileObservation = null; break;
            case "malformed-stamp": run.InputFileObservation = "invalid"; break;
            case "unobserved-current-file": fileObservation = null; break;
            case "creation-change": fileObservation = ModelBenchmarkInput.SingleFileObservation(16, Start, Start.AddTicks(1)); break;
        }
        var summary = ModelBenchmarkService.DescribeSavedSpeed(Path, "Synthetic", 16, wrote, Start.AddHours(2), fileObservation, [run]);
        Assert.Same(run, summary.LastRun);
        Assert.Null(summary.LastMeasuredUtc);
        Assert.Null(summary.AverageTokensPerSecond);
        Assert.Equal(0, summary.CompletedRunCount);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("at-observation-time", true)]
    [InlineData("old-file-stamp", false)]
    [InlineData("missing-stamp", false)]
    [InlineData("malformed-stamp", false)]
    [InlineData("missing-file", false)]
    [InlineData("split-part", false)]
    [InlineData("unspecified-observation", false)]
    [InlineData("unspecified-record", false)]
    [InlineData("future-record", false)]
    [InlineData("record-before-write", false)]
    [InlineData("infinite-rate", false)]
    [InlineData("no-samples", false)]
    public void Publishing_saved_speed_requires_fresh_ordinary_file_metadata_and_Utc(string variation, bool expected)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("parux-speed-owner-");
        try
        {
            string path = System.IO.Path.Combine(directory.FullName,
                variation == "split-part" ? "candidate-00001-of-00002.gguf" : "candidate.gguf");
            File.WriteAllBytes(path, new byte[16]);
            var file = new FileInfo(path);
            DateTime wrote = file.LastWriteTimeUtc;
            DateTime recorded = wrote.AddMinutes(1), observed = recorded.AddMinutes(1);
            var installed = new ManagedModelInfo { FilePath = path, SizeBytes = 16, LastWriteTimeUtc = wrote };
            var benchmark = new ModelBenchmarkSummary
            {
                ModelPath = path, SizeBytes = 16, ObservedModelWriteUtc = wrote,
                ObservedInputFileStamp = ModelBenchmarkInput.SingleFileObservation(file.Length, wrote, file.CreationTimeUtc),
                LastMeasuredUtc = recorded, AverageTokensPerSecond = 42, CompletedRunCount = 1
            };
            switch (variation)
            {
                case "at-observation-time": observed = recorded; break;
                case "old-file-stamp":
                    benchmark.ObservedInputFileStamp = ModelBenchmarkInput.SingleFileObservation(file.Length,
                        wrote, file.CreationTimeUtc.AddTicks(-1));
                    Assert.True(ModelBenchmarkService.MatchesInstalledSpeedObservation(installed, benchmark));
                    break;
                case "missing-stamp": benchmark.ObservedInputFileStamp = null; break;
                case "malformed-stamp": benchmark.ObservedInputFileStamp = "not-file-metadata"; break;
                case "missing-file": File.Delete(path); break;
                case "unspecified-observation": observed = DateTime.SpecifyKind(observed, DateTimeKind.Unspecified); break;
                case "unspecified-record": benchmark.LastMeasuredUtc = DateTime.SpecifyKind(recorded, DateTimeKind.Unspecified); break;
                case "future-record": benchmark.LastMeasuredUtc = observed.AddTicks(1); break;
                case "record-before-write": benchmark.LastMeasuredUtc = wrote; break;
                case "infinite-rate": benchmark.AverageTokensPerSecond = double.PositiveInfinity; break;
                case "no-samples": benchmark.CompletedRunCount = 0; break;
            }
            Assert.Equal(expected, ModelBenchmarkService.MatchesCurrentInstalledSpeedObservation(installed, benchmark, observed));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Duplicate_case_aliases_never_select_a_saved_speed_row()
    {
        var unique = new ModelBenchmarkSummary { ModelPath = "unique.gguf" };
        var rows = ModelBenchmarkService.UniqueInstalledSummariesByPath(new[]
        {
            unique, new ModelBenchmarkSummary { ModelPath = "duplicate.gguf" },
            new ModelBenchmarkSummary { ModelPath = "DUPLICATE.GGUF" }, new ModelBenchmarkSummary { ModelPath = "" }
        });
        Assert.Same(unique, Assert.Single(rows).Value);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("different-size", false)]
    [InlineData("different-write", false)]
    [InlineData("wrong-file", false)]
    public void Installed_list_reuses_only_an_agreeing_file_observation(string variation, bool expected)
    {
        var summary = ModelBenchmarkService.DescribeSavedSpeed(Path, "Synthetic", 16, Start, Start.AddHours(2), FileStamp, [Observation(1, 25)]);
        var installed = new ManagedModelInfo {
            FilePath = variation == "wrong-file" ? Path + ".copy" : Path,
            SizeBytes = variation == "different-size" ? 17 : 16,
            LastWriteTimeUtc = variation == "different-write" ? Start.AddTicks(1) : Start
        };
        Assert.Equal(expected, ModelBenchmarkService.MatchesInstalledSpeedObservation(installed, summary));
    }
}
