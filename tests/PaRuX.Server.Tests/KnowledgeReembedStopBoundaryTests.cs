using System.Collections;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeReembedStopBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-reembed-stop-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "knowledge.db");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_in_second_batch_keeps_only_the_first_commit_and_preserves_original_vectors(bool insideTransaction)
    {
        string folder = Path.Combine(_root, "documents");
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 6; i++)
            File.WriteAllText(Path.Combine(folder, $"note-{i}.txt"), $"Synthetic project note number {i} for the re-embed fixture.");

        var original = new FixtureEmbedder("original", firstAxis: true);
        using (var seed = Open(original)) await seed.IndexFolderAsync("source", folder, null, null, default);
        List<Chunk> before = ReadChunks();
        Assert.Equal(6, before.Count);
        Assert.All(before, row => Assert.Equal(original.Identity.StableKey, row.Key));

        using var stopped = new CancellationTokenSource();
        var replacement = new FixtureEmbedder("replacement", firstAxis: false, stopped, insideTransaction);
        using var index = Open(replacement);
        var progress = new ProgressCapture();
        KnowledgeReembedResult result = await index.ReembedAsync(progress, maxChunks: 6, ct: stopped.Token);

        Assert.True(result.Cancelled);
        Assert.False(result.HitLimit);
        Assert.Equal(2, replacement.Batches);
        Assert.Equal(2, result.Processed);
        Assert.Equal(2, result.Updated);
        Assert.Equal(0, result.Failed);
        Assert.Equal(4, result.Remaining);
        Assert.Equal(new[] { 0, 2 }, progress.Reports.Select(item => item.Processed));
        if (insideTransaction) Assert.Equal(2, replacement.StoppedBatchVectorReads);

        List<Chunk> after = ReadChunks();
        Assert.Equal(before.Select(row => row.Id), after.Select(row => row.Id));
        Assert.Equal(before.Select(row => row.Text), after.Select(row => row.Text));
        for (int i = 0; i < after.Count; i++)
        {
            Assert.Equal(i < 2 ? replacement.Identity.StableKey : original.Identity.StableKey, after[i].Key);
            if (i < 2) Assert.NotEqual(before[i].Blob, after[i].Blob);
            else Assert.Equal(before[i].Blob, after[i].Blob);
        }
        Assert.Equal((2, 4), (index.EmbeddingState().Current, index.EmbeddingState().Stale));

        KnowledgeReembedResult resumed = await index.ReembedAsync();
        Assert.False(resumed.Cancelled);
        Assert.Equal(4, resumed.Updated);
        Assert.Equal(0, resumed.Remaining);
        Assert.All(ReadChunks(), row => Assert.Equal(replacement.Identity.StableKey, row.Key));
    }

    private KnowledgeIndex Open(IRetrievalEmbeddingProvider provider) => new(Database,
        new KnowledgeIndexOptions { EmbedBatchSize = 2, ThrottleMilliseconds = 0 }, provider);

    private List<Chunk> ReadChunks()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString);
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = "SELECT id,text,embed_key,embedding FROM kn_chunks WHERE COALESCE(heading,'')<>'file name' ORDER BY id;";
        using var row = command.ExecuteReader();
        var result = new List<Chunk>();
        while (row.Read())
            result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetFieldValue<byte[]>(3)));
        return result;
    }

    private sealed record Chunk(long Id, string Text, string Key, byte[] Blob);

    private sealed class ProgressCapture : IProgress<KnowledgeReembedProgress>
    {
        internal List<KnowledgeReembedProgress> Reports { get; } = [];
        public void Report(KnowledgeReembedProgress value) => Reports.Add(value);
    }

    private sealed class FixtureEmbedder(string name, bool firstAxis, CancellationTokenSource? stopped = null,
        bool insideTransaction = false) : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", name, "1", 4, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.05f;
        internal int Batches { get; private set; }
        internal int StoppedBatchVectorReads { get; private set; }

        public float[]? TryEmbed(string text) => firstAxis ? [1, 0, 0, 0] : [0, 1, 0, 0];

        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            float[]?[] vectors = texts.Select(TryEmbed).ToArray();
            if (++Batches != 2 || stopped is null) return vectors;
            if (!insideTransaction)
            {
                stopped.Cancel(); // benign non-cooperative provider finishes successfully after triggering Stop
                return vectors;
            }

            return new ReadDuringTransaction(vectors, index =>
            {
                StoppedBatchVectorReads++;
                if (index != 1) return;
                vectors[index] = null; // a failed vector in the stopped batch must not count as a committed failure
                stopped.Cancel();
            });
        }
    }

    private sealed class ReadDuringTransaction(float[]?[] vectors, Action<int> onRead) : IReadOnlyList<float[]?>
    {
        public int Count => vectors.Length;
        public float[]? this[int index] { get { onRead(index); return vectors[index]; } }
        public IEnumerator<float[]?> GetEnumerator() => ((IEnumerable<float[]?>)vectors).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Database);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
