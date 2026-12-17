using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelBenchmarkStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-benchmark-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { } }

    [Fact]
    public void Completed_measurements_persist_across_store_instances()
    {
        var first = new ModelBenchmarkStore(_directory);
        ModelBenchmarkRun run = first.Create(@"C:\models\one.gguf", "One", false);
        first.MarkRunning(run.Id, "Running");
        first.Complete(run.Id, 42.25, 128, 3, "CUDA", "CUDA | RTX 5080");

        ModelBenchmarkRun restored = new ModelBenchmarkStore(_directory).Get(run.Id)!;
        Assert.Equal("completed", restored.Status);
        Assert.Equal(42.25, restored.TokensPerSecond);
        Assert.Equal("CUDA | RTX 5080", restored.HardwareKey);
    }

    [Fact]
    public void Average_never_mixes_different_hardware_profiles_or_failed_runs()
    {
        var store = new ModelBenchmarkStore(_directory);
        const string path = @"C:\models\one.gguf";
        ModelBenchmarkRun cudaA = store.Create(path, "One", false);
        store.Complete(cudaA.Id, 30, 128, 3, "CUDA", "CUDA | RTX 5080");
        ModelBenchmarkRun failed = store.Create(path, "One", false);
        store.Fail(failed.Id, "bad output");
        ModelBenchmarkRun vulkan = store.Create(path, "One", false);
        store.Complete(vulkan.Id, 4, 128, 3, "Vulkan", "Vulkan | Radeon 780M");

        (int count, double? average, _) = store.GetSummary(path);
        Assert.Equal(1, count);
        Assert.Equal(4, average);
    }

    [Fact]
    public void Reopened_history_averages_only_the_latest_reported_settings_cohort()
    {
        const string model = "configuration-fixture.gguf";
        const string build = "llama-bench-v1:01234567:1234";
        const string current = build + ":settings-v1:8,2048,512,99,0,1,0";
        var store = new ModelBenchmarkStore(_directory);
        Save(build, 100);
        Save(build + ":settings-v1:4,2048,512,99,0,1,0", 70);
        Save(current, 30);
        Save(current, 50);

        var reopened = new ModelBenchmarkStore(_directory);
        (int count, double? average, _) = reopened.GetSummary(model);
        Assert.Equal(2, count);
        Assert.Equal(40, average);

        void Save(string key, double rate)
        {
            ModelBenchmarkRun run = store.Create(model, "Fixture", false);
            store.Complete(run.Id, rate, 128, 3, "CUDA", "CUDA | fixture", null, key);
        }
    }

    [Fact]
    public void Old_sqlite_receipts_migrate_without_backfilling_file_identity()
    {
        const string id = "fixture-id";
        const string timestamp = "2026-12-01T10:00:00.0000000Z";
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "model-benchmarks.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path))
        {
            connection.Open();
            using var old = connection.CreateCommand();
            old.CommandText = """
                CREATE TABLE benchmark_runs (
                    id TEXT PRIMARY KEY, model_path TEXT NOT NULL, label TEXT NOT NULL,
                    status TEXT NOT NULL, stage TEXT NOT NULL, automatic INTEGER NOT NULL,
                    tokens_per_second REAL NULL, generated_tokens INTEGER NOT NULL DEFAULT 0,
                    repetitions INTEGER NOT NULL DEFAULT 0, backend TEXT NULL, hardware_key TEXT NULL,
                    error TEXT NULL, started_utc TEXT NOT NULL, completed_utc TEXT NULL
                );
                INSERT INTO benchmark_runs VALUES ($id, $model, 'fixture', 'completed', 'Completed', 0,
                    30, 128, 3, 'CUDA', 'CUDA | fixture', NULL, $stamp, $stamp);
                """;
            old.Parameters.AddWithValue("$id", id);
            old.Parameters.AddWithValue("$model", Path.GetFullPath("legacy-fixture.gguf"));
            old.Parameters.AddWithValue("$stamp", timestamp);
            old.ExecuteNonQuery();
        }

        var first = new ModelBenchmarkStore(_directory);
        var legacy = Assert.IsType<ModelBenchmarkRun>(first.Get(id));
        Assert.Equal(30, legacy.TokensPerSecond);
        Assert.Null(legacy.InputFileObservation);
        Assert.Equal("completed", legacy.Status);
        Assert.Null(legacy.ReportedBenchBuild);
        var next = first.Create("fresh-fixture.gguf", "New", false);
        DateTime utc = DateTime.Parse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind);
        string observation = ModelBenchmarkInput.SingleFileObservation(16, utc, utc)!;
        first.Complete(next.Id, 41, 128, 3, "CUDA", "CUDA | fixture", observation,
            "llama-bench-v1:01234567:1234");

        var reopened = new ModelBenchmarkStore(_directory);
        Assert.Equal(observation, reopened.Get(next.Id)?.InputFileObservation);
        Assert.Null(reopened.Get(id)?.InputFileObservation);
        var newRow = Assert.IsType<ModelBenchmarkRun>(reopened.Get(next.Id));
        Assert.Equal("llama-bench-v1:01234567:1234", newRow.ReportedBenchBuild);
        Assert.Null(reopened.Get(id)?.ReportedBenchBuild);
        Assert.DoesNotContain("llama-bench-v1", System.Text.Json.JsonSerializer.Serialize(newRow));
        Assert.DoesNotContain("file-meta-v1", System.Text.Json.JsonSerializer.Serialize(reopened.Get(next.Id)));
    }

    [Fact]
    public void A_run_left_in_progress_is_recovered_as_failed_after_restart()
    {
        var first = new ModelBenchmarkStore(_directory);
        ModelBenchmarkRun run = first.Create(@"C:\models\one.gguf", "One", true);
        first.MarkRunning(run.Id, "Running");

        ModelBenchmarkRun recovered = new ModelBenchmarkStore(_directory).Get(run.Id)!;
        Assert.Equal("failed", recovered.Status);
        Assert.Equal("Interrupted", recovered.Stage);
        Assert.NotNull(recovered.CompletedUtc);
    }
}
