using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexBenchmarkChurnTests
{
    [Fact]
    public void Same_length_rewrites_have_distinct_observed_epochs_even_if_raw_writes_share_a_timestamp()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-churn-");
        try
        {
            string path = Path.Combine(temp.FullName, "fixture.cs");
            File.WriteAllText(path, "return 1;");
            SemanticIndexBenchmarkChurn.RecordInitialEpoch(path);
            DateTime before = File.GetLastWriteTimeUtc(path);
            long length = new FileInfo(path).Length;

            SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () =>
            {
                File.WriteAllText(path, "return 2;");
                // Model a metadata-equivalent ordinary write on a coarser clock.
                File.SetLastWriteTimeUtc(path, before);
            });

            DateTime after = File.GetLastWriteTimeUtc(path);
            Assert.Equal(SemanticIndexBenchmarkChurn.InitialWriteUtc, before);
            Assert.Equal(SemanticIndexBenchmarkChurn.EditedWriteUtc, after);
            Assert.True(after > before);
            Assert.Equal(length, new FileInfo(path).Length);
            Assert.Equal("return 2;", File.ReadAllText(path));
            Assert.Equal(after, File.GetLastWriteTimeUtc(path)); // Read/no-op never restamps.
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Unprepared_or_size_changing_edits_do_not_enter_the_measured_same_length_lane()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-churn-");
        try
        {
            string path = Path.Combine(temp.FullName, "fixture.py");
            File.WriteAllText(path, "return 1");
            File.SetLastWriteTimeUtc(path, SemanticIndexBenchmarkChurn.EditedWriteUtc);
            int writes = 0;
            Assert.Throws<InvalidDataException>(() =>
                SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () => writes++));
            Assert.Equal(0, writes);

            SemanticIndexBenchmarkChurn.RecordInitialEpoch(path);
            Assert.Throws<InvalidDataException>(() =>
                SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () => File.WriteAllText(path, "return 22")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Prepared_epochs_cover_only_the_existing_churn_indexes_not_the_rest_of_the_corpus()
    {
        const int fileCount = 50_000, edits = 500;
        var expected = Enumerable.Range(1, edits).Select(edit => edit * 7);
        Assert.True(expected.SequenceEqual(Enumerable.Range(0, fileCount)
            .Where(i => SemanticIndexBenchmarkChurn.Includes(i, edits))));
        Assert.True(expected.SequenceEqual(Enumerable.Range(1, edits).Select(SemanticIndexBenchmarkChurn.CorpusIndex)));
    }

    [Fact]
    public void Benchmark_prepares_churn_outside_timing_without_forcing_content_hashes_on_the_no_op_lane()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "tests", "PaRuX.Server.Tests",
            "SemanticIndexV2MultiLanguage50kBenchmark.cs"));
        int initial = source.IndexOf("SemanticRepositorySyncResult initial", StringComparison.Ordinal);
        int edit = source.IndexOf("SemanticIndexBenchmarkChurn.RewritePreservingLength(", StringComparison.Ordinal);
        int stamp = source.IndexOf("SemanticIndexBenchmarkChurn.RecordInitialEpoch(", StringComparison.Ordinal);
        int incrementalTimer = source.IndexOf("clock.Restart();", initial, StringComparison.Ordinal);
        int noop = source.IndexOf("SemanticRepositorySyncResult noop", StringComparison.Ordinal);
        Assert.True(stamp >= 0 && stamp < initial && initial < edit && edit < incrementalTimer && incrementalTimer < noop);
        Assert.True(!source.Contains("VerifyAllHashes = true", StringComparison.Ordinal));
    }
}
