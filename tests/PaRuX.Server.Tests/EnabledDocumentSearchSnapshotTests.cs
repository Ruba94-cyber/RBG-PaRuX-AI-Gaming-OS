using System.Text;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using Microsoft.Data.Sqlite;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("KnowledgeStatic")]
public sealed class EnabledDocumentSearchSnapshotTests
{
    [Theory]
    [InlineData("disable")]
    [InlineData("disable-and-enable")]
    [InlineData("external-rebind")]
    [InlineData("add")]
    [InlineData("unrelated-write")]
    [InlineData("unchanged")]
    public async Task All_enabled_search_never_publishes_hits_from_a_retired_scope(string change)
    {
        var root = Directory.CreateTempSubdirectory("parux-enabled-document-search-");
        string ragDirectory = Path.Combine(root.FullName, "classic");
        string ragDatabase = Path.Combine(ragDirectory, "rag.db");
        string knowledgeDatabase = Path.Combine(root.FullName, "knowledge.db");
        try
        {
            var rag = new RagStore(new EmbeddingService(Path.Combine(root.FullName, "unused-model")), ragDirectory);
            string firstFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "first")).FullName;
            string secondFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "second")).FullName;
            string excludedFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "excluded")).FullName;
            var first = rag.AddSource(firstFolder);
            var second = rag.AddSource(secondFolder);
            var excluded = rag.AddSource(excludedFolder);
            rag.SetSourceEnabled(excluded.Id, false);
            await File.WriteAllTextAsync(Path.Combine(firstFolder, "one.txt"), "Calibrate the synthetic spectrometer with a ceramic plate.");
            await File.WriteAllTextAsync(Path.Combine(secondFolder, "two.txt"), "The synthetic spectrometer uses a copper reference.");
            await File.WriteAllTextAsync(Path.Combine(excludedFolder, "excluded.txt"), "The excluded synthetic spectrometer uses glass.");

            int scoreCalls = 0, finishedWrites = 0;
            var reranker = new FixtureReranker(() =>
            {
                if (Interlocked.Increment(ref scoreCalls) != 1) return;
                // Write on a second task: this must not wait behind a registry lock held during inference.
                Task.Run(() =>
                {
                    if (change is "disable" or "disable-and-enable")
                    {
                        rag.SetSourceEnabled(first.Id, false);
                        if (change == "disable-and-enable") rag.SetSourceEnabled(first.Id, true);
                    }
                    else if (change == "external-rebind")
                    {
                        using var db = Open(ragDatabase);
                        using var command = db.CreateCommand();
                        command.CommandText = "UPDATE rag_sources SET folder_path=$path WHERE id=$id;";
                        command.Parameters.AddWithValue("$path", Path.Combine(root.FullName, "other"));
                        command.Parameters.AddWithValue("$id", first.Id);
                        command.ExecuteNonQuery();
                    }
                    else if (change == "add") rag.AddSource(Path.Combine(root.FullName, "new"));
                    else if (change == "unrelated-write")
                    {
                        using var db = Open(ragDatabase);
                        using var command = db.CreateCommand();
                        command.CommandText = "CREATE TABLE synthetic_unrelated (value INTEGER);";
                        command.ExecuteNonQuery();
                        rag.SetSourceEnabled(first.Id, true); // no-op must not retire the running search
                    }
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Interlocked.Increment(ref finishedWrites);
            });
            var index = new KnowledgeIndex(knowledgeDatabase, reranker: reranker) { GamingActive = () => false };
            using var service = new KnowledgeJobService(rag,
                new KnowledgeSettingsStore(Path.Combine(root.FullName, "settings.json")), index: index,
                ocr: new UnavailableOcrEngine("fixture"));
            await index.IndexFolderAsync(first.Id, firstFolder);
            await index.IndexFolderAsync(second.Id, secondFolder);
            await index.IndexFolderAsync(excluded.Id, excludedFolder);
            var hits = service.SearchEnabledSources("spectrometer", KnowledgeSearchMode.Auto, 10, default);
            Assert.Equal(1, scoreCalls);
            Assert.Equal(1, finishedWrites);
            if (change is "unchanged" or "unrelated-write")
            {
                Assert.NotNull(hits);
                Assert.Equal(new[] { "one.txt", "two.txt" }, hits.Select(hit => hit.FileName).OrderBy(name => name).ToArray());
            }
            else Assert.Null(hits);

            if (change == "disable")
            {
                var retried = service.SearchEnabledSources("spectrometer", KnowledgeSearchMode.Auto, 10, default);
                Assert.Equal("two.txt", Assert.Single(retried!).FileName);
            }
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(ragDatabase);
            SqlitePoolIsolation.ClearDatabasePools(knowledgeDatabase);
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "disable")]
    [InlineData(false, "disable-and-enable")]
    [InlineData(false, "external-rebind")]
    [InlineData(false, "unchanged")]
    [InlineData(true, "disable-and-enable")]
    [InlineData(true, "external-rebind")]
    [InlineData(true, "unchanged")]
    [InlineData(true, "cancel")]
    [InlineData(false, "cancel")]
    [InlineData(false, "plan-disable")]
    [InlineData(true, "plan-cancel")]
    public async Task Ordinary_document_chat_retires_source_and_turn_evidence_during_retrieval(bool named, string change)
    {
        using var cancel = new CancellationTokenSource();
        var root = Directory.CreateTempSubdirectory("parux-chat-document-source-");
        string ragDirectory = Path.Combine(root.FullName, "classic");
        string ragDatabase = Path.Combine(ragDirectory, "rag.db");
        string knowledgeDatabase = Path.Combine(root.FullName, "knowledge.db");
        try
        {
            var rag = new RagStore(new EmbeddingService(Path.Combine(root.FullName, "unused-model")), ragDirectory);
            string firstFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "first")).FullName;
            string secondFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "second")).FullName;
            var first = rag.AddSource(firstFolder);
            var second = rag.AddSource(secondFolder);
            await File.WriteAllTextAsync(Path.Combine(firstFolder, "one.txt"), string.Join("\n\n",
                Enumerable.Range(0, 25).Select(n => $"Synthetic spectrometer procedure {n} uses a ceramic calibration plate.")));
            await File.WriteAllTextAsync(Path.Combine(secondFolder, "two.txt"), "The other synthetic spectrometer uses a copper reference.");

            int writes = 0;
            var reranker = new FixtureReranker(() =>
            {
                if (Interlocked.Increment(ref writes) != 1) return;
                Task.Run(() =>
                {
                    if (change is "disable" or "disable-and-enable" or "plan-disable")
                    {
                        rag.SetSourceEnabled(first.Id, false);
                        if (change == "disable-and-enable") rag.SetSourceEnabled(first.Id, true);
                    }
                    else if (change == "external-rebind")
                    {
                        using var db = Open(ragDatabase);
                        using var command = db.CreateCommand();
                        command.CommandText = "UPDATE rag_sources SET folder_path=$path WHERE id=$id;";
                        command.Parameters.AddWithValue("$path", secondFolder);
                        command.Parameters.AddWithValue("$id", first.Id);
                        command.ExecuteNonQuery();
                    }
                    else if (change is "cancel" or "plan-cancel") cancel.Cancel();
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            });
            var index = new KnowledgeIndex(knowledgeDatabase, reranker: reranker) { GamingActive = () => false };
            using var service = new KnowledgeJobService(rag,
                new KnowledgeSettingsStore(Path.Combine(root.FullName, "settings.json")), index: index,
                ocr: new UnavailableOcrEngine("fixture"));
            await index.IndexFolderAsync(first.Id, firstFolder);
            await index.IndexFolderAsync(second.Id, secondFolder);
            string query = named ? "Explain synthetic spectrometer calibration in the file \"one.txt\"."
                : "Explain synthetic spectrometer calibration.";
            string[] selected = [first.Id]; // A retired scope cannot fall back to the other enabled folder.
            IReadOnlyList<KnowledgeHit> Search() => DocumentChatPlanner.Search(query, 6, selected, service, cancel.Token);

            if (change == "cancel") Assert.ThrowsAny<OperationCanceledException>(() => Search());
            else if (change == "plan-cancel")
                Assert.ThrowsAny<OperationCanceledException>(() => DocumentChatPlanner.Plan(query, selected, service, cancel.Token));
            else if (change == "plan-disable")
            {
                var plan = DocumentChatPlanner.Plan(query, selected, service);
                Assert.Equal(DocumentChatPlanner.SearchFailedText, plan.Text);
                Assert.Empty(plan.Hits);
            }
            else
            {
                var hits = Search();
                if (change == "unchanged")
                {
                    Assert.NotEmpty(hits);
                    Assert.All(hits, hit => Assert.Equal("one.txt", hit.FileName));
                }
                else Assert.Empty(hits);
            }
            Assert.Equal(1, writes);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(ragDatabase);
            SqlitePoolIsolation.ClearDatabasePools(knowledgeDatabase);
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData("retired", true)]
    [InlineData("retired", false)]
    [InlineData("empty", true)]
    [InlineData("current", false)]
    public async Task Document_prompt_uses_only_the_second_pass_when_it_still_contains_scoped_evidence(string state, bool stream)
    {
        var root = Directory.CreateTempSubdirectory("parux-document-prompt-");
        string ragDirectory = Path.Combine(root.FullName, "rag");
        string indexDatabase = Path.Combine(root.FullName, "knowledge.db");
        var rag = new RagStore(new EmbeddingService(Path.Combine(root.FullName, "unused-model")), ragDirectory);
        string selectedFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "selected")).FullName;
        string otherFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "other")).FullName;
        var selected = rag.AddSource(selectedFolder);
        var other = rag.AddSource(otherFolder);
        await File.WriteAllTextAsync(Path.Combine(selectedFolder, "one.txt"), string.Join("\n\n",
            Enumerable.Range(0, 25).Select(n => $"Synthetic spectrometer procedure {n} uses a ceramic calibration plate.")));
        await File.WriteAllTextAsync(Path.Combine(otherFolder, "other.txt"),
            "The other synthetic spectrometer uses a copper reference.");
        int scoringPass = 0;
        var index = new KnowledgeIndex(indexDatabase, reranker: new FixtureReranker(() =>
        {
            if (++scoringPass != 2 || state != "retired") return;
            rag.SetSourceEnabled(selected.Id, false);
            rag.SetSourceEnabled(selected.Id, true);
        })) { GamingActive = () => false };
        var previous = KnowledgeContextProvider.Current;
        using var service = new KnowledgeJobService(rag,
            new KnowledgeSettingsStore(Path.Combine(root.FullName, "settings.json")), index: index,
            ocr: new UnavailableOcrEngine("fixture"));
        try
        {
            await index.IndexFolderAsync(selected.Id, selectedFolder);
            await index.IndexFolderAsync(other.Id, otherFolder);
            KnowledgeContextProvider.Current = service;
            const string question = "Explain synthetic spectrometer calibration.";
            var request = new ChatCompletionRequest
            {
                PreferLowLatency = true,
                Stream = stream,
                Messages = [new() { Role = "user", Content = question }],
                Documents = new ChatDocumentScope { Enabled = true, SourceIds = [selected.Id] }
            };
            var preliminary = DocumentChatPlanner.Plan(question, request.Documents.SourceIds);
            Assert.Equal(DocumentChatKind.NeedsModel, preliminary.Kind);
            Assert.NotEmpty(preliminary.Hits);
            Assert.Equal(1, scoringPass);
            if (state == "empty") rag.SetSourceEnabled(selected.Id, false);

            // The real context builder must neither run unrelated providers/tool discovery nor fall back to another folder.
            var contextEngine = new ContextEngineService(null!, rag, null!, null!, null!, null!, null!, null!, null!,
                new VirtualContextLedgerStore(Path.Combine(root.FullName, "ledger")));
            var context = await contextEngine.BuildForChatAsync(question, null, null, false, default, request.Documents);
            Assert.Equal(state == "empty" ? 1 : 2, scoringPass);
            Assert.Empty(context.ToolSchemas);
            Assert.DoesNotContain("copper", context.Pack.PromptText);
            var http = new DefaultHttpContext();
            using var buffer = new MemoryStream();
            http.Response.Body = buffer;

            bool allowed = await ChatProxyService.TryApplyDocumentContextAsync(request, context.Pack, http.Response, default);

            if (state == "current")
            {
                Assert.True(allowed);
                Assert.Equal(0L, buffer.Length);
                var prompt = Assert.Single(request.Messages, message => message.Role == "system").Content;
                Assert.Contains("ceramic", prompt);
                Assert.Contains(DocumentChatPlanner.GroundingInstruction, prompt);
                Assert.DoesNotContain("copper", prompt);
            }
            else
            {
                Assert.False(allowed);
                Assert.Equal(question, Assert.Single(request.Messages).Content);
                string body = Encoding.UTF8.GetString(buffer.ToArray());
                Assert.Contains("not_enough_information", body);
                Assert.Contains("\"usedModel\":false", body);
                Assert.Contains(ChatProxyService.DocumentPromptEvidenceUnavailable, body);
                Assert.DoesNotContain("ceramic", body);
                Assert.DoesNotContain("copper", body);
                Assert.DoesNotContain("rag_sources", body);
            }
        }
        finally
        {
            KnowledgeContextProvider.Current = previous;
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(ragDirectory, "rag.db"));
            SqlitePoolIsolation.ClearDatabasePools(indexDatabase);
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task A_history_only_pack_does_not_authorize_a_document_prompt()
    {
        var pack = ContextEngineService.Assemble([[new("conversation", "conversation:one", "Conversation",
            "A prior assistant answered without seeing the selected folder.", "History")]], 2_000);
        var request = new ChatCompletionRequest { Messages = [new() { Role = "user", Content = "Explain." }] };
        var http = new DefaultHttpContext();
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;

        Assert.False(await ChatProxyService.TryApplyDocumentContextAsync(request, pack, http.Response, default));
        Assert.Single(request.Messages);
        Assert.DoesNotContain("prior assistant", Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private sealed class FixtureReranker(Action run) : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity => new("synthetic", "offline-fixture", "1");
        public bool IsAvailable => true;
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            run();
            return documents.Select(_ => (float?)1f).ToArray();
        }
    }
}
