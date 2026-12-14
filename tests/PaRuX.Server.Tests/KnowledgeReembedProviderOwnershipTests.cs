using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeReembedProviderOwnershipTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-reembed-owner-");
    private string Database => Path.Combine(_root.FullName, "knowledge.db");

    [Theory]
    [InlineData("before-second")]
    [InlineData("during-second")]
    [InlineData("before-second-commit")]
    [InlineData("during-second-returned")]
    [InlineData("keyword-returned")]
    [InlineData("identity-changed")]
    public async Task A_changed_selection_only_retires_the_pending_batch_and_never_relabels_vectors(string boundary)
    {
        var settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        var a = new InertEmbedder("a", [1f, 0f]);
        var b = new InertEmbedder("b", [0f, 1f]);
        string oldKey = a.Identity.StableKey;
        a.OnBatch = ChangeOnceAtBatchBoundary;
        Select(settings, "a");
        var switched = new SwitchableEmbedder(() => settings.Get().EmbedderId == "b" ? b : a,
            () => !settings.Get().EmbeddingNeeded(), () => settings.EmbeddingSelectionStamp);

        using var index = Open(switched);
        Seed("legacy", [0.5f, 0.5f]);
        int batches = 0, admissionChecks = 0;
        var result = await index.ReembedAsync(progress: null, maxChunks: 2, ct: default,
            missingOnly: false, stopAfterEmptyBatches: 0,
            beforeBatch: _ =>
            {
                if (++batches == 2 && boundary == "before-second") Select(settings, "b");
                return Task.FromResult(true);
            }, mayContinueBatch: () =>
            {
                if (++admissionChecks == 6 && boundary == "before-second-commit") Select(settings, "b");
                return true;
            });

        var observed = ReadRows();
        Assert.Equal(oldKey, observed[0].Key);
        Assert.Equal(new[] { 1f, 0f }, observed[0].Vector);
        Assert.Equal("legacy", observed[1].Key);
        Assert.Equal(new[] { 0.5f, 0.5f }, observed[1].Vector);
        Assert.Equal("Second synthetic passage", observed[1].Text);
        Assert.Equal(0, b.Calls);
        Assert.Equal(boundary == "before-second" ? 1 : 2, a.Calls);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Remaining);
        Assert.Equal(0, result.Failed);
        Assert.True(result.ProviderChanged);
        Assert.False(result.Cancelled);
        Assert.False(result.HitLimit);

        void ChangeOnceAtBatchBoundary(int call)
        {
            if (call != 2) return;
            if (boundary == "during-second" || boundary == "during-second-returned")
            {
                Select(settings, "b");
                if (boundary == "during-second-returned") Select(settings, "a");
            }
            if (boundary == "identity-changed")
                a.Identity = a.Identity with { Revision = "new-revision" };
            if (boundary == "keyword-returned")
            {
                var off = settings.Get();
                off.SearchMethod = "keyword";
                settings.Save(off);
                off.SearchMethod = "auto";
                settings.Save(off);
            }
        }
    }

    [Fact]
    public async Task An_unrelated_settings_save_does_not_retire_the_same_provider()
    {
        var settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        var a = new InertEmbedder("a", [1f, 0f]);
        Select(settings, "a");
        using var index = Open(new SwitchableEmbedder(() => a, () => !settings.Get().EmbeddingNeeded(),
            () => settings.EmbeddingSelectionStamp));
        Seed("legacy", [0.5f, 0.5f]);
        int batches = 0;
        var result = await index.ReembedAsync(null, 2, default, missingOnly: false, stopAfterEmptyBatches: 0,
            beforeBatch: _ =>
            {
                if (++batches == 2)
                {
                    var unrelated = settings.Get();
                    unrelated.OcrLanguage = "en";
                    settings.Save(unrelated);
                }
                return Task.FromResult(true);
            });
        Assert.False(result.ProviderChanged);
        Assert.Equal(2, result.Updated);
        Assert.All(ReadRows(), row => Assert.Equal(a.Identity.StableKey, row.Key));
    }

    private KnowledgeIndex Open(IRetrievalEmbeddingProvider provider)
    {
        var index = new KnowledgeIndex(Database, new KnowledgeIndexOptions { EmbedBatchSize = 1 }, provider);
        _ = index.HasFts5;
        return index;
    }

    private static void Select(KnowledgeSettingsStore settings, string id)
    {
        var current = settings.Get();
        current.EmbedderId = id;
        settings.Save(current);
    }

    private void Seed(string oldKey, float[] oldVector)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = @"INSERT INTO kn_files(id,source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES (1,'test','synthetic.txt','synthetic.txt',100,100,'fixture','full','2020-01-01T00:00:00Z');
INSERT INTO kn_chunks(file_id,ord,text,char_offset) VALUES (1,1,'First synthetic passage',0);
INSERT INTO kn_chunks(file_id,ord,text,char_offset,embedding,embed_key)
VALUES (1,2,'Second synthetic passage',0,$vector,$key);";
        cmd.Parameters.AddWithValue("$key", oldKey);
        byte[] raw = new byte[oldVector.Length * sizeof(float)];
        Buffer.BlockCopy(oldVector, 0, raw, 0, raw.Length);
        cmd.Parameters.AddWithValue("$vector", raw);
        cmd.ExecuteNonQuery();
    }

    private List<(string? Key, float[]? Vector, string Text)> ReadRows()
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT embed_key,embedding,text FROM kn_chunks ORDER BY id;";
        using var reader = cmd.ExecuteReader();
        var rows = new List<(string?, float[]?, string)>();
        while (reader.Read())
        {
            byte[]? raw = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
            float[]? vector = raw == null ? null : new float[raw.Length / sizeof(float)];
            if (raw != null) Buffer.BlockCopy(raw, 0, vector!, 0, raw.Length);
            rows.Add((reader.IsDBNull(0) ? null : reader.GetString(0), vector, reader.GetString(2)));
        }
        return rows;
    }

    private SqliteConnection OpenDatabase()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private sealed class InertEmbedder(string id, float[] vector) : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new(id, "synthetic", "revision", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0;
        internal Action<int>? OnBatch { get; set; }
        internal int Calls { get; private set; }

        public float[]? TryEmbed(string text) => throw new InvalidOperationException("The vector repair uses only batch calls.");

        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            OnBatch?.Invoke(++Calls);
            return texts.Select(_ => (float[]?)vector.ToArray()).ToArray();
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
