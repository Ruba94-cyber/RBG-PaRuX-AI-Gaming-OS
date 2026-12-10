using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagStoreCompleteScanTests
{
    private sealed class UnixPermissionTheoryAttribute : TheoryAttribute
    {
        public UnixPermissionTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires Linux filesystem permission denial; Windows ACL acceptance is separate.";
        }
    }

    [UnixPermissionTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Denied_child_scan_keeps_searchable_rows_and_retry_removes_confirmed_deletion(bool managed)
    {
        // This fixture proves Unix denial with actual permissions; Windows ACL acceptance is separate.
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var temp = Directory.CreateTempSubdirectory("rag-complete-scan-");
        try
        {
            using var paths = LocalAiPaths.UseRootForTests(temp.CreateSubdirectory("localai").FullName);
            using var state = LocalAiPaths.UseStateDirForTests(temp.CreateSubdirectory("localai-state").FullName);
            var directory = temp.CreateSubdirectory("documents");
            var child = directory.CreateSubdirectory("nested");
            string file = Path.Combine(child.FullName, "fixture.txt");
            await File.WriteAllTextAsync(file, "A searchable synthetic fixture remains available.");
            using var embedding = new EmbeddingService(Path.Combine(temp.FullName, "empty-embedding"));
            using var reranker = new RerankerService(Path.Combine(temp.FullName, "empty-reranker"));
            var rag = new RagStore(embedding, temp.CreateSubdirectory("db").FullName);
            var source = rag.AddSource(directory.FullName);
            var models = new ModelDownloadService(stateDirectory: temp.CreateSubdirectory("model-state").FullName);
            await using var resolver = new ManagedRetrievalProviderResolver(embedding, reranker, models,
                new LocalAiProcessManager(), new RetrievalProviderPromotionStore(Path.Combine(temp.FullName, "promotion.json")));
            if (managed) rag.ConfigureManagedProviderResolver(resolver);
            Assert.Equal(1, (await rag.IndexSourceAsync(source.Id, directory.FullName, null, default)).documents);

            UnixFileMode original = File.GetUnixFileMode(child.FullName);
            try
            {
                File.SetUnixFileMode(child.FullName, UnixFileMode.None);
                Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(child.FullName));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    rag.IndexSourceAsync(source.Id, directory.FullName, null, default));
                Assert.Equal("Could not complete the document folder scan. The existing index was kept.", error.Message);
                Assert.Equal(1, rag.GetStats(source.Id).documents);
                Assert.Contains(rag.Retrieve("synthetic fixture", 4), match =>
                    match.Content.Contains("A searchable synthetic fixture", StringComparison.Ordinal));
            }
            finally { File.SetUnixFileMode(child.FullName, original); }

            File.Delete(file);
            Assert.Equal(0, (await rag.IndexSourceAsync(source.Id, directory.FullName, null, default)).documents);
            Assert.Empty(rag.Retrieve("synthetic fixture", 4));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }
}
