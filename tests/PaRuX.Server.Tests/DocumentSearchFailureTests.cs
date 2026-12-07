using PaRuX.Server.Knowledge;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("KnowledgeStatic")]
public sealed class DocumentSearchFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-docfail-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void A_search_that_cannot_run_is_not_reported_as_missing_evidence()
    {
        string docs = Path.Combine(_root, "docs");
        // A folder where the index file should be: every attempt to open the index fails.
        string unreadable = Path.Combine(_root, "index.db");
        Directory.CreateDirectory(docs);
        Directory.CreateDirectory(unreadable);
        var rag = new RagStore(new EmbeddingService(Path.Combine(_root, "emb")), Path.Combine(_root, "rag"));
        rag.AddSource(docs);
        using var index = new KnowledgeIndex(unreadable);
        var service = new KnowledgeJobService(rag, new KnowledgeSettingsStore(Path.Combine(_root, "settings.json")), null, index,
            new UnavailableOcrEngine("test"));

        DocumentChatPlan plan = DocumentChatPlanner.Plan("What is the warranty period of the gearbox?", (IReadOnlyCollection<string>?)null, service);

        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Equal(DocumentChatPlanner.SearchFailedText, plan.Text);
        Assert.Empty(DocumentChatPlanner.Search("warranty", 6, null, service));
    }
}
