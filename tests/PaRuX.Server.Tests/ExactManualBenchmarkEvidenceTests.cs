using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExactManualBenchmarkEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-manual-benchmark-");

    [Fact]
    public void Exact_choice_reads_only_its_still_matching_saved_workload_in_sqlite()
    {
        string selected = WriteModel("chosen.gguf");
        string different = WriteModel("different.gguf");
        var store = new ModelBenchmarkStore(_root.FullName);
        string? selectedStamp = ModelBenchmarkInput.ReadSingleFileObservation(new FileInfo(selected));
        string? differentStamp = ModelBenchmarkInput.ReadSingleFileObservation(new FileInfo(different));
        Assert.NotNull(selectedStamp);
        DateTime anchor = File.GetLastWriteTimeUtc(selected).AddMinutes(30);
        Complete(store, selected, 34, 128, selectedStamp, anchor.AddMinutes(1));
        Complete(store, selected, 26, 128, selectedStamp, anchor.AddMinutes(2));
        Complete(store, selected, 99, 64, selectedStamp, anchor.AddMinutes(3));
        Complete(store, selected, 36, 128, selectedStamp, anchor.AddMinutes(4));
        // Newer legacy metadata cannot claim this current file.
        Complete(store, selected, 900, 128, stamp: null, anchor.AddMinutes(5));
        Complete(store, different, 110, 128, differentStamp, anchor.AddMinutes(6));

        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_root.FullName), new NoBenchmarkRunner());
        Assert.Equal(32, service.GetCurrentSavedDecodeRate(selected));
        Assert.Equal(110, service.GetCurrentSavedDecodeRate(different));
        File.SetLastWriteTimeUtc(selected, DateTime.UtcNow.AddMinutes(-60));
        Assert.Null(service.GetCurrentSavedDecodeRate(selected));
    }

    [Fact]
    public void Missing_or_split_file_has_no_history_read_and_a_broken_store_has_no_rate()
    {
        string split = WriteModel("split-00001-of-00002.gguf");
        var missing = Path.Combine(_root.FullName, "missing.gguf");
        Assert.Null(ModelBenchmarkService.ReadCurrentSavedDecodeRate(split, ShouldNotRead));
        Assert.Null(ModelBenchmarkService.ReadCurrentSavedDecodeRate(missing, ShouldNotRead));

        string selected = WriteModel("healthy.gguf");
        File.WriteAllText(Path.Combine(_root.FullName, "model-benchmarks.db"), "invalid SQLite fixture");
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_root.FullName), new NoBenchmarkRunner());
        Assert.Null(service.GetCurrentSavedDecodeRate(selected));

        static IReadOnlyList<ModelBenchmarkRun> ShouldNotRead(string _) => throw new InvalidOperationException("No file to inspect.");
    }

    [Fact]
    public void A_same_path_file_changed_while_reading_history_never_gets_the_old_rate()
    {
        string path = WriteModel("changed.gguf");
        var file = new FileInfo(path);
        string? stamp = ModelBenchmarkInput.ReadSingleFileObservation(file);
        Assert.NotNull(stamp);
        var run = new ModelBenchmarkRun
        {
            ModelPath = path, InputFileObservation = stamp, Status = "completed", TokensPerSecond = 42,
            Backend = "CUDA", HardwareKey = "CUDA | fixture", GeneratedTokens = 128, Repetitions = 3,
            StartedUtc = file.LastWriteTimeUtc.AddMinutes(1), CompletedUtc = file.LastWriteTimeUtc.AddMinutes(2)
        };
        bool observed = false;
        Assert.Null(ModelBenchmarkService.ReadCurrentSavedDecodeRate(path, queried =>
        {
            Assert.Equal(path, queried);
            observed = true;
            File.SetLastWriteTimeUtc(path, file.LastWriteTimeUtc.AddMinutes(5));
            return [run];
        }));
        Assert.True(observed);
    }

    private string WriteModel(string name)
    {
        string path = Path.Combine(_root.FullName, name);
        File.WriteAllBytes(path, new byte[32]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        return path;
    }

    private void Complete(ModelBenchmarkStore store, string path, double rate, int tokens, string? stamp, DateTime started)
    {
        var run = store.Create(path, "Fixture", automatic: false);
        store.Complete(run.Id, rate, tokens, 3, "CUDA", "CUDA | fixture", stamp);

        // Fix fixture chronology independently of the clock's resolution.
        var dataSource = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "model-benchmarks.db")
        };
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(dataSource.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE benchmark_runs SET started_utc=$start, completed_utc=$end WHERE id=$id";
        command.Parameters.AddWithValue("$start", started.ToString("O"));
        command.Parameters.AddWithValue("$end", started.AddSeconds(1).ToString("O"));
        command.Parameters.AddWithValue("$id", run.Id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private sealed class NoBenchmarkRunner : IModelBenchmarkRunner
    {
        public Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Reading historical evidence does not start a benchmark.");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }
}
