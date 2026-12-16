using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedDocumentSearchScopeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-reviewed-scope-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Reviewed_lookup_checks_the_exact_Database_registration_before_read_and_after_search()
    {
        var store = new RagStore(new EmbeddingService(Path.Combine(_root, "embedding")), _root);
        RagSourceDto original = store.AddSource(Path.Combine(_root, "synthetic"));
        string pin = Fingerprint(original);
        int reads = 0;
        string Read(string folder) { reads++; return folder; }

        Assert.Null(store.WithReviewedDocumentSource("unknown", pin, Read, default));
        Assert.Null(store.WithReviewedDocumentSource(original.Id, "wrong", Read, default));
        Assert.Equal(0, reads);
        Assert.Equal(original.FolderPath, store.WithReviewedDocumentSource(original.Id, pin, Read, default));

        string movedPath = Path.Combine(_root, "replaced");
        Write("UPDATE rag_sources SET folder_path=$value WHERE id=$id;", original.Id, movedPath);
        Assert.Null(store.WithReviewedDocumentSource(original.Id, pin, Read, default));
        Assert.Equal(1, reads);
        Write("UPDATE rag_sources SET folder_path=$value WHERE id=$id;", original.Id, original.FolderPath);
        Write("UPDATE rag_sources SET added_utc=$value WHERE id=$id;", original.Id, original.AddedUtc.AddSeconds(1).ToString("O"));
        Assert.Null(store.WithReviewedDocumentSource(original.Id, pin, Read, default));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void Disable_then_reenable_and_same_identity_replacement_cannot_publish_the_old_read()
    {
        var store = new RagStore(new EmbeddingService(Path.Combine(_root, "embedding")), _root);
        RagSourceDto original = store.AddSource(Path.Combine(_root, "synthetic"));
        string pin = Fingerprint(original);
        Assert.Null(store.WithReviewedDocumentSource(original.Id, pin, folder =>
        {
            store.SetSourceEnabled(original.Id, false);
            store.SetSourceEnabled(original.Id, true);
            return folder;
        }, default));
        Assert.Null(store.WithReviewedDocumentSource(original.Id, pin, folder =>
        {
            Write("UPDATE rag_sources SET folder_path=$value WHERE id=$id;", original.Id, Path.Combine(_root, "other"));
            Write("UPDATE rag_sources SET folder_path=$value WHERE id=$id;", original.Id, original.FolderPath);
            return folder;
        }, default));
        Assert.Equal(original.FolderPath, store.WithReviewedDocumentSource(original.Id, pin, folder => folder, default));
        Assert.Null(store.WithReviewedDocumentSource(original.Id, pin, folder =>
        {
            Write("DELETE FROM rag_sources WHERE id=$id;", original.Id, "");
            return folder;
        }, default));
    }

    [Fact]
    public void Cancellation_between_the_protected_read_and_publication_never_returns_a_result()
    {
        var store = new RagStore(new EmbeddingService(Path.Combine(_root, "embedding")), _root);
        RagSourceDto original = store.AddSource(Path.Combine(_root, "synthetic"));
        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => store.WithReviewedDocumentSource(original.Id, Fingerprint(original), folder =>
        {
            cts.Cancel();
            return folder;
        }, cts.Token));
    }

    [Fact]
    public void Commitment_binds_ordinal_path_and_time_without_upgrading_ambiguous_UTF16()
    {
        var now = DateTime.UnixEpoch;
        string? baseline = ReviewedDocumentSearchScope.Fingerprint("source", "/fiction/fixture", now);
        Assert.True(ReviewedDocumentSearchScope.IsCanonicalFingerprint(baseline));
        Assert.NotEqual(baseline, ReviewedDocumentSearchScope.Fingerprint("source", "/fiction/Fixture", now));
        Assert.NotEqual(baseline, ReviewedDocumentSearchScope.Fingerprint("source", "/fiction/fixture", now.AddTicks(1)));
        Assert.Null(ReviewedDocumentSearchScope.Fingerprint("source", "/fiction/\ud800", now));
        Assert.Null(ReviewedDocumentSearchScope.Fingerprint("source", "/fiction/fixture", DateTime.SpecifyKind(now, DateTimeKind.Unspecified)));
    }

    private static string Fingerprint(RagSourceDto source) =>
        ReviewedDocumentSearchScope.Fingerprint(source.Id, source.FolderPath, source.AddedUtc)!;

    private void Write(string sql, string id, string value)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_root, "rag.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        if (sql.Contains("$value", StringComparison.Ordinal)) command.Parameters.AddWithValue("$value", value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag.db"));
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
