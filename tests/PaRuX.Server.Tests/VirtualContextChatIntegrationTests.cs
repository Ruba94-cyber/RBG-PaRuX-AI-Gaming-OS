using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.ArtifactWorkspace;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VirtualContextChatIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "parux-virtual-chat-" + Guid.NewGuid().ToString("N"));
    private readonly List<McpClientRegistry> _registries = new();

    public void Dispose()
    {
        foreach (McpClientRegistry registry in _registries)
        {
            try { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private ContextEngineService CreateEngine(VirtualContextLedgerStore ledger)
    {
        Directory.CreateDirectory(_root);
        var embeddings = new EmbeddingService(Path.Combine(_root, "embeddings-" + Guid.NewGuid().ToString("N")));
        var memory = new MemoryStore(embeddings, Path.Combine(_root, "memory-" + Guid.NewGuid().ToString("N")));
        var rag = new RagStore(embeddings, Path.Combine(_root, "rag-" + Guid.NewGuid().ToString("N")));
        var graph = new ContextGraphStore(Path.Combine(_root, "graph-" + Guid.NewGuid().ToString("N")));
        var artifacts = new ArtifactStore(Path.Combine(_root, "artifacts-" + Guid.NewGuid().ToString("N")));
        var conversations = new ConversationStore(Path.Combine(_root, "conversations-" + Guid.NewGuid().ToString("N")));
        var internet = new InternetSettingsService(Path.Combine(_root, "internet-" + Guid.NewGuid().ToString("N")));
        var web = new WebSearchService(internet);
        var mcp = new McpClientRegistry(Path.Combine(_root, "mcp-" + Guid.NewGuid().ToString("N")));
        _registries.Add(mcp);
        var repoIndex = new RepoIndexService(graph);
        return new ContextEngineService(
            memory, rag, graph, artifacts, conversations, web, internet, mcp, repoIndex, ledger);
    }

    [Fact]
    public async Task Explicit_durable_ledger_is_injected_even_when_raw_conversation_history_is_disabled()
    {
        string conversationId = "conversation-" + Guid.NewGuid().ToString("N");
        var ledger = new VirtualContextLedgerStore(Path.Combine(_root, "ledger"));
        ledger.Append(new AppendVirtualContextLedgerRequest
        {
            Scope = "conversation",
            ScopeId = conversationId,
            Kind = VirtualContextLedgerKind.Constraint,
            Text = "VIRTUAL_LEDGER_MARKER: never use the system Python runtime.",
            Source = "user-explicit"
        });
        ContextEngineService engine = CreateEngine(ledger);

        ChatContextResult result = await engine.BuildForChatAsync(
            "continue the implementation",
            skill: null,
            conversationId: conversationId,
            includeConversationHistory: false,
            CancellationToken.None);

        ContextItemDto item = Assert.Single(result.Pack.Items.Where(x => x.Kind == "virtual_context_v2"));
        Assert.Contains("VIRTUAL_LEDGER_MARKER", item.Content, StringComparison.Ordinal);
        Assert.Contains("Virtual Context V2", result.Pack.SourceLabels);
        Assert.DoesNotContain(result.Pack.Items, x => x.Kind == "conversation");
    }

    [Fact]
    public async Task Missing_raw_conversation_retry_preserves_existing_durable_ledger_scope()
    {
        string conversationId = "not-yet-persisted-" + Guid.NewGuid().ToString("N");
        var ledger = new VirtualContextLedgerStore(Path.Combine(_root, "ledger"));
        ledger.Append(new AppendVirtualContextLedgerRequest
        {
            Scope = "conversation",
            ScopeId = conversationId,
            Kind = VirtualContextLedgerKind.Decision,
            Text = "VIRTUAL_RETRY_MARKER: keep the existing authoritative Core path.",
            Source = "user-explicit"
        });
        ContextEngineService engine = CreateEngine(ledger);

        ChatContextResult result = await engine.BuildForChatAsync(
            "continue",
            skill: null,
            conversationId: conversationId,
            includeConversationHistory: true,
            CancellationToken.None);

        Assert.Contains("VIRTUAL_RETRY_MARKER", result.Pack.PromptText, StringComparison.Ordinal);
        Assert.Contains(result.Pack.Items, x => x.Kind == "virtual_context_v2");
        Assert.DoesNotContain(result.Pack.Items, x => x.Kind == "conversation");
    }

    [Fact]
    public async Task Chat_with_no_explicit_ledger_entries_does_not_invent_virtual_context()
    {
        string conversationId = "empty-ledger-" + Guid.NewGuid().ToString("N");
        var ledger = new VirtualContextLedgerStore(Path.Combine(_root, "ledger"));
        ContextEngineService engine = CreateEngine(ledger);

        ChatContextResult result = await engine.BuildForChatAsync(
            "ordinary question",
            skill: null,
            conversationId: conversationId,
            includeConversationHistory: false,
            CancellationToken.None);

        Assert.DoesNotContain(result.Pack.Items, x => x.Kind == "virtual_context_v2");
    }

    [Fact]
    public async Task Bounded_chat_projection_keeps_late_correction_and_tombstone_after_reopen()
    {
        const string conversationId = "large-projection";
        const string oldFact = "retired constraint marker";
        const string correctedFact = "corrected constraint marker";
        const string foreignFact = "separate scope marker";
        const int activeFillers = 10_050;
        const int packBudget = 1_000;
        string ledgerPath = Path.Combine(_root, "ledger");
        var store = new VirtualContextLedgerStore(ledgerPath);

        VirtualContextLedgerEntryDto old = Append(store, VirtualContextLedgerKind.Constraint, oldFact);
        Append(store, VirtualContextLedgerKind.Constraint, foreignFact, scopeId: "another-conversation");
        for (int i = 0; i < activeFillers; i++)
            Append(store, VirtualContextLedgerKind.Constraint, "synthetic durable constraint " + i);
        VirtualContextLedgerEntryDto correction = Append(store, VirtualContextLedgerKind.Constraint, correctedFact, old.Id);

        var reopened = new VirtualContextLedgerStore(ledgerPath);
        ContextEngineService engine = CreateEngine(reopened);
        ContextPackDto corrected = await BuildLedgerOnlyPack(engine);
        AssertProjection(corrected, reopened);
        Assert.Contains(correctedFact, corrected.PromptText, StringComparison.Ordinal);
        Assert.DoesNotContain(oldFact, corrected.PromptText, StringComparison.Ordinal);
        Assert.DoesNotContain(foreignFact, corrected.PromptText, StringComparison.Ordinal);

        Append(reopened, VirtualContextLedgerKind.Tombstone, "retire corrected constraint", correction.Id);
        reopened = new VirtualContextLedgerStore(ledgerPath);
        ContextPackDto deleted = await BuildLedgerOnlyPack(CreateEngine(reopened));
        AssertProjection(deleted, reopened);
        Assert.DoesNotContain(correctedFact, deleted.PromptText, StringComparison.Ordinal);
        Assert.DoesNotContain(oldFact, deleted.PromptText, StringComparison.Ordinal);
        Assert.DoesNotContain(foreignFact, deleted.PromptText, StringComparison.Ordinal);
        Assert.Equal(old.Id, reopened.Get(old.Id)?.Id);
        Assert.Equal(correction.Id, reopened.Get(correction.Id)?.Id);
        Assert.Equal(activeFillers, reopened.GetState("conversation", conversationId, maxEntries: 1).ActiveConstraints.Count);

        static VirtualContextLedgerEntryDto Append(VirtualContextLedgerStore ledger, string kind, string text,
            string? superseded = null, string scopeId = conversationId) => ledger.Append(new AppendVirtualContextLedgerRequest
            {
                Scope = "conversation",
                ScopeId = scopeId,
                Kind = kind,
                Text = text,
                Source = "inert integration fixture",
                SupersedesIds = superseded is null ? [] : [superseded]
            });

        static Task<ContextPackDto> BuildLedgerOnlyPack(ContextEngineService engine) => engine.BuildAsync(
            new ContextBuildRequest
            {
                Query = "continue",
                ConversationId = conversationId,
                MaxCharacters = packBudget,
                IncludeMemory = false,
                IncludeRag = false,
                IncludeGraph = false,
                IncludeArtifacts = false,
                IncludeWeb = false,
                IncludeRepository = false,
                IncludeConversationHistory = false
            }, CancellationToken.None);

        static void AssertProjection(ContextPackDto actual, VirtualContextLedgerStore ledger)
        {
            Assert.Equal(packBudget, actual.MaxCharacters);
            Assert.InRange(actual.PromptText.Length, 1, packBudget);
            ContextItemDto item = Assert.Single(actual.Items);
            Assert.Equal("virtual_context_v2", item.Kind);
            Assert.Equal("virtual-context-v2:conversation:" + conversationId, item.Source);
            string directPrompt = ledger.BuildPromptText("conversation", conversationId);
            ContextPackDto expected = ContextEngineService.Assemble(
                [[new("virtual_context_v2", item.Source, "Durable conversation ledger", directPrompt, "Virtual Context V2")]], packBudget);
            Assert.Equal(expected.PromptText, actual.PromptText);
            Assert.Equal(expected.SourceLabels, actual.SourceLabels);
        }
    }
}
