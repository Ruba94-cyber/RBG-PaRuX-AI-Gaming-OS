using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgePdfCheckpointRecipeTests
{
    private static string Recipe(string model = "first", int dimensions = 128, int chunk = 900,
        int overlap = 150, string? ocr = "local", string? language = "en")
    {
        RetrievalEmbeddingIdentity? provider = model.Length == 0 ? null : new("fixture", model, "v1", dimensions);
        return KnowledgeIndex.PdfCheckpointRecipe(chunk, overlap, ocr, language, provider);
    }

    [Fact]
    public void Recipe_distinguishes_same_dimension_models_chunk_settings_and_observed_OCR()
    {
        string original = Recipe();
        Assert.Equal(original, Recipe());
        Assert.NotEqual(original, Recipe(model: "second"));
        Assert.NotEqual(original, Recipe(dimensions: 256));
        Assert.NotEqual(original, Recipe(chunk: 800));
        Assert.NotEqual(original, Recipe(overlap: 100));
        Assert.NotEqual(original, Recipe(language: "it"));
        Assert.NotEqual(original, Recipe(ocr: null));
        Assert.NotEqual(original, Recipe(model: ""));
        Assert.Equal(Recipe(ocr: null), Recipe(ocr: null, language: "it"));
    }

    [Fact]
    public void Pinning_observes_one_concrete_provider_and_honors_keyword_only()
    {
        var first = new InertEmbedder("one");
        var second = new InertEmbedder("two");
        IRetrievalEmbeddingProvider selected = first;
        bool keyword = false;
        int reads = 0;
        var wrapper = new SwitchableEmbedder(() => { reads++; return selected; }, () => keyword);
        var pinned = wrapper.AvailablePinnedProvider();
        Assert.Same(first, pinned);
        Assert.Equal(1, reads);
        selected = second;
        Assert.Same(second, wrapper.AvailablePinnedProvider());
        Assert.Same(first, pinned);
        Assert.NotEqual(first.Identity, second.Identity);
        keyword = true;
        Assert.Null(wrapper.AvailablePinnedProvider());
        Assert.Equal(2, reads);
    }

    private sealed class InertEmbedder(string model) : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("test", model, "v1", 128);
        public bool IsAvailable => true;
        public float RelevanceThreshold => throw new InvalidOperationException();
        public float[]? TryEmbed(string text) => throw new InvalidOperationException();
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) => throw new InvalidOperationException();
    }

    [Fact]
    public void Exact_reopen_keeps_saved_prefix_and_blocks_a_stale_promotion_receipt()
    {
        using var fixture = new Fixture();
        string recipe = Recipe();
        using (var first = fixture.Index())
        {
            _ = first.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
            fixture.StagePrefix();
        }
        using var reopened = fixture.Index();
        var checkpoint = reopened.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(17, 1, 15), checkpoint);
        Assert.Equal(1L, fixture.Count("kn_pdf_staging"));
        using var db = fixture.Open();
        using var tx = db.BeginTransaction();
        Assert.True(KnowledgeIndex.PdfCheckpointIsCurrent(db, tx, "source", "synthetic.pdf", "digest", 30, true, recipe, checkpoint));
        Assert.False(KnowledgeIndex.PdfCheckpointIsCurrent(db, tx, "source", "synthetic.pdf", "digest", 30, true,
            Recipe(model: "second"), checkpoint));
        Assert.False(KnowledgeIndex.PdfCheckpointIsCurrent(db, tx, "source", "synthetic.pdf", "digest", 30, true, recipe,
            checkpoint with { NextPage = 30 }));
    }

    [Fact]
    public void Requested_OCR_remains_exact_when_effective_OCR_is_unavailable()
    {
        using var fixture = new Fixture();
        using var index = fixture.Index();
        string recipe = Recipe(ocr: null);
        var checkpoint = index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
        using var db = fixture.Open();
        using var tx = db.BeginTransaction();
        Assert.True(KnowledgeIndex.PdfCheckpointIsCurrent(db, tx, "source", "synthetic.pdf", "digest", 30,
            true, recipe, checkpoint));
        Assert.False(KnowledgeIndex.PdfCheckpointIsCurrent(db, tx, "source", "synthetic.pdf", "digest", 30,
            false, recipe, checkpoint));
        tx.Commit();
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    [Fact]
    public void Changed_or_legacy_recipe_resets_only_private_staging_without_erasing_searchable_index()
    {
        using var fixture = new Fixture();
        using (var index = fixture.Index())
        {
            _ = index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, Recipe(), default);
            fixture.StagePrefix();
        }
        using var reopened = fixture.Index();
        var changed = Recipe(model: "second");
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(1, 0, 0),
            reopened.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, changed, default));
        Assert.Equal(0L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
        fixture.StagePrefix();
        fixture.Exec("UPDATE kn_pdf_progress SET recipe_key=NULL;");
        var legacy = reopened.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, changed, default);
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(1, 0, 0), legacy);
        Assert.Equal(0L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    [Fact]
    public void Cancellation_before_recipe_replacement_keeps_the_existing_prefix()
    {
        using var fixture = new Fixture();
        using var index = fixture.Index();
        var original = Recipe();
        _ = index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, original, default);
        fixture.StagePrefix();
        Assert.Throws<OperationCanceledException>(() => index.GetOrCreatePdfCheckpoint(
            "source", "synthetic.pdf", "digest", 30, true, Recipe(model: "second"), new CancellationToken(true)));
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(17, 1, 15),
            index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, original, default));
        Assert.Equal(1L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    [Theory]
    [InlineData("DELETE FROM kn_pdf_staging;")]
    [InlineData("UPDATE kn_pdf_staging SET ord=1;")]
    [InlineData("UPDATE kn_pdf_staging SET page=17;")]
    [InlineData("UPDATE kn_pdf_staging SET page=0;")]
    [InlineData("UPDATE kn_pdf_progress SET next_page=18;")]
    [InlineData("UPDATE kn_pdf_progress SET next_page=32;")]
    [InlineData("UPDATE kn_pdf_progress SET empty_pages=0;")]
    [InlineData("UPDATE kn_pdf_progress SET empty_pages=17;")]
    [InlineData("UPDATE kn_pdf_progress SET next_ord=4294967297;")]
    public void Same_recipe_with_an_incomplete_prefix_restarts_only_private_staging(string brokenState)
    {
        using var fixture = new Fixture();
        string recipe = Recipe();
        using (var first = fixture.Index())
        {
            _ = first.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
            fixture.StagePrefix();
            fixture.Exec(brokenState);
        }
        using var index = fixture.Index();
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(1, 0, 0),
            index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default));
        Assert.Equal(0L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    [Fact]
    public void Rewriting_a_staged_page_inside_the_valid_range_cannot_double_count_coverage()
    {
        using var fixture = new Fixture();
        string recipe = Recipe();
        using (var first = fixture.Index())
        {
            _ = first.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
            fixture.StagePrefix();
            fixture.Exec(@"UPDATE kn_pdf_progress SET next_ord=2,empty_pages=14;
INSERT INTO kn_pdf_staging(source_id,path,ord,text,page,char_offset)
VALUES('source','synthetic.pdf',1,'fixture next page',3,0);");
            Assert.Equal(new KnowledgeIndex.PdfCheckpoint(17, 2, 14),
                first.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default));
            fixture.Exec("UPDATE kn_pdf_staging SET page=1 WHERE ord=1;");
        }
        using var index = fixture.Index();
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(1, 0, 0),
            index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default));
        Assert.Equal(0L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    [Fact]
    public void Valid_blank_pages_prefix_resumes_even_without_staged_passages()
    {
        using var fixture = new Fixture();
        string recipe = Recipe();
        using (var first = fixture.Index())
        {
            _ = first.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default);
            fixture.Exec("UPDATE kn_pdf_progress SET next_page=17,empty_pages=16;");
        }
        using var index = fixture.Index();
        Assert.Equal(new KnowledgeIndex.PdfCheckpoint(17, 0, 16),
            index.GetOrCreatePdfCheckpoint("source", "synthetic.pdf", "digest", 30, true, recipe, default));
        Assert.Equal(0L, fixture.Count("kn_pdf_staging"));
        Assert.Equal(1L, fixture.Count("kn_files"));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-checkpoint-recipe-" + Guid.NewGuid().ToString("N"));
        private string Database => Path.Combine(_root, "recipes.db");

        internal Fixture()
        {
            Directory.CreateDirectory(_root);
            using var index = Index();
            _ = index.Stats("source");
            Exec(@"INSERT INTO kn_files
(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES('source','synthetic.pdf','synthetic.pdf',3,0,'older','Structured','2000-01-01');");
        }

        internal KnowledgeIndex Index() => new(Database, new KnowledgeIndexOptions { EmbedChunks = false, ProtectedFolders = [] });

        internal SqliteConnection Open()
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            c.Open();
            return c;
        }

        internal void StagePrefix() => Exec(@"UPDATE kn_pdf_progress SET next_page=17,next_ord=1,empty_pages=15;
INSERT INTO kn_pdf_staging(source_id,path,ord,text,page,char_offset)
VALUES('source','synthetic.pdf',0,'fixture prefix',1,0);");

        internal void Exec(string text)
        {
            using var db = Open();
            using var statement = db.CreateCommand();
            statement.CommandText = text;
            statement.ExecuteNonQuery();
        }

        internal long Count(string table)
        {
            using var db = Open();
            using var statement = db.CreateCommand();
            statement.CommandText = "SELECT COUNT(*) FROM " + table + ";";
            return (long)statement.ExecuteScalar()!;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
