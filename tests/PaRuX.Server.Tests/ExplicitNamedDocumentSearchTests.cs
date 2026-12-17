using Microsoft.Data.Sqlite;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExplicitNamedDocumentSearchTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-explicit-file-search-");
    private const string Name = "Procedura officinà.txt";
    private const string Identifier = "ECU-1234";

    [Fact]
    public async Task Quoted_file_is_admitted_before_competing_identifier_passages_can_fill_the_result_window()
    {
        var rag = Store();
        var index = Index();
        string folder = Child("documents");
        for (int i = 0; i < 100; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"decoy-{i:D3}.txt"),
                $"{Identifier} {Identifier} {Identifier}: unrelated calibration sample {i:D3}.");
        }
        await File.WriteAllTextAsync(Path.Combine(folder, Name),
            "Procedura approvata. Prefazione e contesto del manuale di prova. "
            + "Questa istruzione documenta la procedura concordata per il banco. "
            + Identifier + ": conferma il raffreddamento prima della verifica.");
        var source = rag.AddSource(folder);
        Assert.Equal(101, (await index.IndexFolderAsync(source.Id, folder)).Indexed);
        using var service = Service(rag, index);

        Assert.DoesNotContain(index.Search(Identifier, KnowledgeSearchMode.Exact, 30, [source.Id]),
            hit => hit.FileName == Name);
        string query = $"Nel file «{Name}», cosa indica {Identifier}?";
        var hits = DocumentChatPlanner.Search(query, 6, [source.Id], service);
        var hit = Assert.Single(hits);
        Assert.Equal(Name, hit.FileName);
        Assert.Contains("conferma il raffreddamento", hit.Text);
        Assert.True(hit.IndexedFileId > 0);
        Assert.False(string.IsNullOrEmpty(hit.IndexedFileHash));
        var plan = DocumentChatPlanner.Plan(query, [source.Id], service);
        Assert.NotEmpty(plan.Citations);
        Assert.All(plan.Citations, citation => Assert.StartsWith(Name + ",", citation));
    }

    [Fact]
    public async Task Unknown_ambiguous_disabled_and_unselected_names_do_not_return_decoys()
    {
        var rag = Store();
        var index = Index();
        string first = Child("first");
        string second = Child("second");
        await File.WriteAllTextAsync(Path.Combine(first, Name), Identifier + " first inspection.");
        await File.WriteAllTextAsync(Path.Combine(second, Name.ToUpperInvariant()), Identifier + " different inspection.");
        await File.WriteAllTextAsync(Path.Combine(second, "decoy.txt"), Identifier + " unrelated entry.");
        string one = rag.AddSource(first).Id;
        string two = rag.AddSource(second).Id;
        Assert.Equal(1, (await index.IndexFolderAsync(one, first)).Indexed);
        Assert.Equal(2, (await index.IndexFolderAsync(two, second)).Indexed);
        using var service = Service(rag, index);
        string query = $"In the file \"{Name}\", find {Identifier}.";
        Assert.Empty(DocumentChatPlanner.Search(query, 6, [one, two], service));
        Assert.Contains("first inspection", Assert.Single(DocumentChatPlanner.Search(query, 6, [one], service)).Text);
        Assert.Contains("different inspection", Assert.Single(DocumentChatPlanner.Search(query, 6, [two], service)).Text);
        var plan = DocumentChatPlanner.Plan(query, [one], service);
        Assert.NotEmpty(plan.Citations);
        Assert.All(plan.Citations, citation => Assert.StartsWith(Name + ",", citation));
        Assert.Empty(DocumentChatPlanner.Search($"In the file \"missing.txt\", find {Identifier}.", 6, [two], service));
        Assert.Empty(DocumentChatPlanner.Search(query, 6, ["not-a-registered-source"], service));
        rag.SetSourceEnabled(one, false);
        Assert.Empty(DocumentChatPlanner.Search(query, 6, [one], service));
    }

    [Fact]
    public async Task A_bound_file_has_lexical_and_vector_candidates_before_global_ranking()
    {
        var rag = Store();
        var index = Index(new ProbeEmbedder());
        string folder = Child("documents");
        await File.WriteAllTextAsync(Path.Combine(folder, "aaa.txt"), "zeta alpha other text");
        await File.WriteAllTextAsync(Path.Combine(folder, Name), "zeta beta exact content");
        string source = rag.AddSource(folder).Id;
        Assert.Equal(2, (await index.IndexFolderAsync(source, folder)).Indexed);
        var lexical = Assert.Single(index.SearchNamedFile("zeta beta", Name, 1, [source], CancellationToken.None));
        Assert.Equal(Name, lexical.FileName);
        var semantic = Assert.Single(index.SearchNamedFile("unrelated paraphrase", Name, 1, [source], CancellationToken.None));
        Assert.Equal(Name, semantic.FileName);
        Assert.NotNull(semantic.IndexedFileHash);
    }

    [Fact]
    public async Task Named_markdown_RAG_preserves_the_authored_heading_hashes_and_exact_source()
    {
        const string filename = "Programming notes.md";
        const string identifier = "CHECK-4567";
        var rag = Store();
        var index = Index();
        string folder = Child("documents");
        await File.WriteAllTextAsync(Path.Combine(folder, filename), "# C# ###\n## Issue #42#\n"
            + identifier + ": Check local parsing before startup.");
        await File.WriteAllTextAsync(Path.Combine(folder, "Other.md"), "# Decoy\n" + identifier + ": Unrelated entry.");
        string source = rag.AddSource(folder).Id;
        Assert.Equal(2, (await index.IndexFolderAsync(source, folder)).Indexed);
        using var service = Service(rag, index);

        string query = $"In the file \"{filename}\", find {identifier}.";
        var plan = DocumentChatPlanner.Plan(query, [source], service);
        var hit = Assert.Single(plan.Hits);
        Assert.Equal(filename, hit.FileName);
        Assert.Equal("C# > Issue #42#", hit.Position.Heading);
        Assert.True(hit.IndexedFileId > 0);
        Assert.False(string.IsNullOrEmpty(hit.IndexedFileHash));
        Assert.Contains("Check local parsing", hit.Text);
        Assert.Contains("C# > Issue #42#", Assert.Single(plan.Citations));
    }

    [Theory]
    [InlineData("Kestrel", false)]
    [InlineData("OspreyArchive", false)]
    [InlineData("Osprey", true)]
    public async Task Quoted_filename_cannot_supply_a_missing_named_subject_from_real_indexed_passages(
        string indexedSubject, bool expectedSupported)
    {
        const string filename = "Osprey recordings.txt";
        var rag = Store();
        var index = Index();
        string folder = Child("documents");
        await File.WriteAllTextAsync(Path.Combine(folder, filename),
            $"The duration of the {indexedSubject} recording is four minutes.");
        // Positive evidence in another indexed file cannot repair this selection.
        await File.WriteAllTextAsync(Path.Combine(folder, "neighbour.txt"),
            "The duration of the Osprey recording is eighty minutes.");
        string source = rag.AddSource(folder).Id;
        Assert.Equal(2, (await index.IndexFolderAsync(source, folder)).Indexed);
        using var service = Service(rag, index);

        string query = $"What is the duration of the Osprey recording in the file \"{filename}\"?";
        var hits = DocumentChatPlanner.Search(query, 6, [source], service);
        Assert.All(hits, selected => Assert.Equal(filename, selected.FileName));
        var hit = Assert.Single(hits.Where(DocumentExactEvidence.IsPassage));
        Assert.Contains("four minutes", hit.Text);

        var plan = DocumentChatPlanner.Plan(query, [source], service);
        if (expectedSupported)
        {
            Assert.Equal(DocumentChatKind.NeedsModel, plan.Kind);
            Assert.All(plan.Citations, citation => Assert.StartsWith(filename + ",", citation));
            Assert.Contains("four minutes", Assert.Single(plan.Hits).Text);
        }
        else
        {
            Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
            Assert.Empty(plan.Hits);
            Assert.Empty(plan.Citations);
        }
    }

    [Fact]
    public void Valid_explicit_file_passage_does_not_need_to_repeat_its_capitalized_filename()
    {
        var hit = new KnowledgeHit(1, "fixtures/manual.txt", "Revision Notes.txt",
            "The expected duration is four minutes.", new DocumentPosition(Page: 1), 1.0, "lexical", 1.0);
        string query = "What is the duration in the file \"Revision Notes.txt\"?";
        Assert.Equal(DocumentChatKind.NeedsModel, DocumentChatPlanner.Plan(query, [hit]).Kind);
    }

    [Theory]
    [InlineData("Nel file «manuale.txt», cerca ECU-1234", "manuale.txt")]
    [InlineData("From the file “manuale.txt”, find ECU-1234", "manuale.txt")]
    [InlineData("In the file \"sub/folder.txt\", find ECU-1234", null)]
    [InlineData("In the file \"manuale.txt\" and \"other.txt\", find ECU-1234", null)]
    [InlineData("In the file \"manuale.txt, find ECU-1234", null)]
    public void Explicit_scope_does_not_infer_paths_or_pick_one_of_multiple_files(string query, string? expected)
    {
        Assert.True(DocumentChatPlanner.TryReadExplicitNamedFile(query, out string? name, out string? content));
        Assert.Equal(expected, name);
        if (expected is not null)
        {
            Assert.NotNull(content);
            Assert.DoesNotContain(expected, content);
            Assert.Contains(Identifier, content);
        }
    }

    [Fact]
    public void Ordinary_quoted_identifiers_do_not_become_filename_scopes()
    {
        Assert.False(DocumentChatPlanner.TryReadExplicitNamedFile("What does \"ECU-1234\" indicate?",
            out _, out _));
    }

    private RagStore Store() => new(new EmbeddingService(Child("embedding")), Child("rag"));
    private KnowledgeIndex Index(IRetrievalEmbeddingProvider? embedder = null) =>
        new(Path.Combine(Child("knowledge"), "ii.db"), new KnowledgeIndexOptions { ThrottleMilliseconds = 0 }, embedder);
    private KnowledgeJobService Service(RagStore rag, KnowledgeIndex index) => new(rag,
        new KnowledgeSettingsStore(Path.Combine(_fixture.FullName, "settings.json")),
        index: index, ocr: new UnavailableOcrEngine("fixture"));
    private string Child(string value) => _fixture.CreateSubdirectory(value).FullName;

    private sealed class ProbeEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("test", "fixed", "v1", 4);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.1f;
        public float[]? TryEmbed(string text) => [1, 0, 0, 0];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) => texts.Select(TryEmbed).ToArray();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
