using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeSingleSourceSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-single-source-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task The_reviewed_search_returns_only_the_exact_folder_and_rejects_a_replacement_root()
    {
        var (rag, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            var registration = Assert.Single(rag.ListSources(), s => s.Id == first);
            string pin = PaRuX.Contracts.ReviewedDocumentSearchScope.Fingerprint(first, registration.FolderPath, registration.AddedUtc)!;
            var hit = Assert.Single(service.SearchReviewedSource(first, pin, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10, default)!);
            Assert.Equal("first.txt", hit.FileName);
            Assert.Empty(service.SearchReviewedSource(first, pin, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10, default)!);
            Assert.Null(service.SearchReviewedSource(second, pin, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10, default));

            // Give the same exact registration a stale indexed projection from a different root.
            string competingRoot = Path.Combine(_root, "second");
            Assert.True((await index.IndexFolderAsync(first, competingRoot)).Indexed > 0);
            Assert.Null(service.SearchReviewedSource(first, pin, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10, default));
        }
    }

    [Fact]
    public async Task Single_source_search_never_uses_another_source_to_fill_results()
    {
        var (rag, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            Assert.Equal(2, index.Search("PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10, service.EnabledSourceIds()).Count);
            var firstHit = Assert.Single(service.SearchSingleSource(first, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10)!);
            Assert.Equal("first.txt", firstHit.FileName);
            Assert.Empty(service.SearchSingleSource(first, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10)!);
            var secondHit = Assert.Single(service.SearchSingleSource(second, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10)!);
            Assert.Equal("second.txt", secondHit.FileName);
        }
    }

    [Fact]
    public async Task Compatibility_search_rejects_an_index_projection_from_another_root()
    {
        var (_, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            Assert.True((await index.IndexFolderAsync(first, Path.Combine(_root, "second"))).Indexed > 0);
            Assert.Null(service.SearchSingleSource(first, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10));
            Assert.Equal("second.txt", Assert.Single(
                service.SearchSingleSource(second, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10)!).FileName);
        }
    }

    [Fact]
    public async Task Compatibility_search_does_not_publish_after_a_disable_and_reenable_during_reranking()
    {
        RagStore? store = null;
        string? sourceId = null;
        int calls = 0;
        var reranker = new TestReranker(() =>
        {
            if (++calls != 1) return;
            store!.SetSourceEnabled(sourceId!, false);
            store.SetSourceEnabled(sourceId!, true);
        });
        var (rag, _, service, first, _) = await IndexTwoFoldersAsync(reranker);
        store = rag;
        sourceId = first;
        using (service)
        {
            Assert.Null(service.SearchSingleSource(first, "first source readiness", KnowledgeSearchMode.Auto, 10));
            Assert.Equal(1, calls);
            Assert.NotEmpty(service.SearchSingleSource(first, "first source readiness", KnowledgeSearchMode.Auto, 10)!);
        }
    }

    [Fact]
    public async Task All_enabled_search_never_uses_another_enabled_folder_as_a_stale_source_root()
    {
        var (rag, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            Assert.Equal(2, service.SearchEnabledSources("PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10, default)!.Count);
            Assert.True((await index.IndexFolderAsync(first, Path.Combine(_root, "second"))).Indexed > 0);
            Assert.Equal(2, index.Search("PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10, service.EnabledSourceIds()).Count);

            // The path is valid for second, but the hit indexed under first cannot borrow its root.
            Assert.Null(service.SearchEnabledSources("PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10, default));
            rag.SetSourceEnabled(first, false);
            var healthy = Assert.Single(service.SearchEnabledSources("PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10, default)!);
            Assert.Equal("second.txt", healthy.FileName);
            Assert.NotNull(service.SearchSingleSource(second, "PARUX_SECOND_90", KnowledgeSearchMode.Exact, 10));
        }
    }

    [Fact]
    public async Task Document_chat_refuses_stale_indexed_evidence_outside_its_registered_root()
    {
        var (_, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            const string query = "PARUX_SECOND_90";
            Assert.NotEmpty(DocumentChatPlanner.Search(query, 6, [second], service));
            Assert.Empty(DocumentChatPlanner.Search(query, 6, [first], service));
            Assert.True((await index.IndexFolderAsync(first, Path.Combine(_root, "second"))).Indexed > 0);
            Assert.NotEmpty(index.Search(query, KnowledgeSearchMode.Exact, 6, [first]));

            Assert.Empty(DocumentChatPlanner.Search(query, 6, [first], service));
            Assert.Empty(DocumentChatPlanner.Search(query, 6, null, service));
            var refused = DocumentChatPlanner.Plan(query, [first], service);
            Assert.Equal(DocumentChatKind.NotEnoughInformation, refused.Kind);
            Assert.Equal(DocumentChatPlanner.SearchFailedText, refused.Text);
            Assert.Empty(refused.Hits);
            Assert.Empty(refused.Citations);

            var healthy = Assert.Single(DocumentChatPlanner.Search(query, 6, [second], service));
            Assert.Equal(second, healthy.IndexedSourceId);
        }
    }

    private sealed class TestReranker(Action run) : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity => new("synthetic", "offline-fixture", "1");
        public bool IsAvailable => true;
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            run();
            return documents.Select(_ => (float?)1f).ToArray();
        }
    }

    [Fact]
    public async Task Disabled_and_unrecognized_sources_do_not_broaden_an_exact_lookup()
    {
        var (rag, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            rag.SetSourceEnabled(first, false);
            Assert.Single(index.Search("PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10, [first]));
            Assert.Null(service.SearchSingleSource(first, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10));
            Assert.Null(service.SearchSingleSource("missing", "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10));
            Assert.Null(service.SearchSingleSource("", "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10));
            Assert.Null(service.SearchSingleSource(" " + second, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10));
            Assert.Single(service.SearchSingleSource(second, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10)!);
        }
    }

    [Fact]
    public async Task Index_readiness_preserves_registered_disabled_sources_but_excludes_removed_sources()
    {
        var (rag, index, service, first, second) = await IndexTwoFoldersAsync();
        using (service)
        {
            rag.SetSourceEnabled(first, false);
            rag.SetSourceEnabled(second, false);
            Assert.True(service.HasData);
            Assert.Empty(service.EnabledSourceIds());
            Assert.Null(service.SearchSingleSource(first, "PARUX_SCOPE_42", KnowledgeSearchMode.Exact, 10));

            rag.RemoveSource(first);
            rag.RemoveSource(second);
            // The test deliberately leaves stale rows in the position-bearing index.
            Assert.True(index.HasAnyIndexedChunks([first, second]));
            Assert.False(service.HasData);
        }
    }

    private async Task<(RagStore Rag, KnowledgeIndex Index, KnowledgeJobService Service, string First, string Second)> IndexTwoFoldersAsync(IRetrievalRerankerProvider? reranker = null)
    {
        string firstPath = Path.Combine(_root, "first");
        string secondPath = Path.Combine(_root, "second");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        File.WriteAllText(Path.Combine(firstPath, "first.txt"), "PARUX_SCOPE_42 readiness from the first source.");
        if (reranker is not null)
            File.WriteAllText(Path.Combine(firstPath, "first-extra.txt"), "Other first source readiness procedure.");
        File.WriteAllText(Path.Combine(secondPath, "second.txt"), "PARUX_SCOPE_42 PARUX_SECOND_90 from the second source.");

        var rag = new RagStore(new EmbeddingService(Path.Combine(_root, "embedding")), Path.Combine(_root, "rag"));
        string first = rag.AddSource(firstPath).Id;
        string second = rag.AddSource(secondPath).Id;
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"), new KnowledgeIndexOptions { ThrottleMilliseconds = 0 }, reranker: reranker) { GamingActive = () => false };
        await index.IndexFolderAsync(first, firstPath);
        await index.IndexFolderAsync(second, secondPath);
        var service = new KnowledgeJobService(rag, new KnowledgeSettingsStore(Path.Combine(_root, "settings.json")),
            index: index, ocr: new UnavailableOcrEngine("fixture"));
        return (rag, index, service, first, second);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
