using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagFolderScanTests
{
    private static readonly string Root = Path.GetFullPath("rag-folder-fixture");
    private static bool IsText(string path) => Path.GetExtension(path) == ".txt";

    [Fact]
    public void Ordinary_complete_source_returns_only_supported_documents_and_confirms_empty_sources()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("rag-folder-fixture-");
        try
        {
            string root = temp.FullName;
            DirectoryInfo empty = temp.CreateSubdirectory("empty");
            DirectoryInfo nested = temp.CreateSubdirectory("nested");
            string first = Path.Combine(root, "first.txt");
            string second = Path.Combine(nested.FullName, "second.txt");
            File.WriteAllText(first, "one");
            File.WriteAllText(second, "two");
            File.WriteAllText(Path.Combine(nested.FullName, "other.bin"), "ignored");
            // The folder inventory uses metadata only. Content-read sharing is
            // handled by the existing per-file deferral, not the inventory gate.
            using (new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(new[] { first, second }, RagFolderScan.Scan(root, () => { }, IsText).Order());
            Assert.Empty(RagFolderScan.Scan(empty.FullName, () => { }, IsText));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void Cancellation_is_observed_during_empty_subtrees_without_waiting_for_a_later_file()
    {
        using var cts = new CancellationTokenSource();
        string empty = Path.Combine(Root, "empty");
        string later = Path.Combine(Root, "later");
        var visited = new List<string>();
        IEnumerable<string> Enumerate(string directory)
        {
            visited.Add(directory);
            if (directory == Root) { yield return empty; yield return later; }
            if (directory == empty) cts.Cancel(); // Last, empty MoveNext races a caller retirement.
        }
        Assert.ThrowsAny<OperationCanceledException>(() => RagFolderScan.Scan(Root,
            cts.Token.ThrowIfCancellationRequested, IsText, Enumerate, _ => FileAttributes.Directory));
        Assert.Equal(new[] { Root, empty }, visited);
    }

    [Fact]
    public void Admission_failure_after_empty_enumeration_is_not_converted_to_a_complete_scan()
    {
        bool paused = false;
        var refusal = new InvalidOperationException("Synthetic indexing hold.");
        IEnumerable<string> CancelAtEnd()
        {
            paused = true;
            yield break;
        }
        Assert.Same(refusal, Assert.Throws<InvalidOperationException>(() => RagFolderScan.Scan(Root,
            () => { if (paused) throw refusal; }, IsText, _ => CancelAtEnd(), _ => FileAttributes.Directory)));
    }

    [Theory]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Directory | FileAttributes.Offline)]
    [InlineData(FileAttributes.Directory | (FileAttributes)0x00400000)]
    [InlineData(FileAttributes.ReparsePoint)]
    public void Uncertain_entry_never_yields_a_partial_inventory_or_is_entered(FileAttributes flags)
    {
        string document = Path.Combine(Root, "seen.txt");
        string uncertain = Path.Combine(Root, "uncertain");
        var visited = new List<string>();
        IEnumerable<string> Enumerate(string path)
        {
            visited.Add(path);
            Assert.Equal(Root, path);
            return [document, uncertain];
        }
        var error = Assert.Throws<InvalidOperationException>(() => RagFolderScan.Scan(Root, () => { }, IsText,
            Enumerate, path => path == uncertain ? flags : path == document ? FileAttributes.Normal : FileAttributes.Directory));
        Assert.Contains("linked, offline or non-ordinary entry", error.Message);
        Assert.Contains("Choose an ordinary local folder with available files.", error.Message);
        Assert.Contains("The existing index was kept.", error.Message);
        Assert.DoesNotContain(uncertain, error.Message);
        Assert.Equal(Root, Assert.Single(visited));
    }

    [Fact]
    public void Uncertain_configured_ancestor_is_checked_before_any_descendant_or_enumeration()
    {
        string uncertain = Path.GetDirectoryName(Root)!;
        var observed = new List<string>();
        Assert.Throws<InvalidOperationException>(() => RagFolderScan.Scan(Root, () => { }, IsText,
            _ => throw new Xunit.Sdk.XunitException("An uncertain root may not enumerate."),
            path =>
            {
                observed.Add(path);
                return path == uncertain ? FileAttributes.Directory | FileAttributes.ReparsePoint : FileAttributes.Directory;
            }));
        Assert.Equal(uncertain, observed[^1]);
        Assert.DoesNotContain(Root, observed);
    }

    [Fact]
    public void Empty_and_excluded_entries_count_against_the_same_inventory_bound()
    {
        string first = Path.Combine(Root, "excluded");
        string second = Path.Combine(Root, "empty");
        var visited = new List<string>();
        IEnumerable<string> Enumerate(string folder)
        {
            visited.Add(folder);
            return folder == Root ? [first, second] : [];
        }
        FileAttributes Attributes(string path) => path == first
            ? FileAttributes.Directory | FileAttributes.Hidden : FileAttributes.Directory;
        Assert.Empty(RagFolderScan.Scan(Root, () => { }, IsText, Enumerate, Attributes, maximumEntries: 2));
        Assert.Equal(new[] { Root, second }, visited);
        visited.Clear();
        var error = Assert.Throws<InvalidOperationException>(() =>
            RagFolderScan.Scan(Root, () => { }, IsText, Enumerate, Attributes, maximumEntries: 1));
        Assert.Contains("entry limit", error.Message);
        Assert.Contains("The existing index was kept. Add narrower folders as separate sources.", error.Message);
        Assert.Equal(Root, Assert.Single(visited));
    }

    [Fact]
    public void Incomplete_depth_or_io_observation_cannot_return_seen_document_prefix()
    {
        string document = Path.Combine(Root, "already-seen.txt");
        string child = Path.Combine(Root, "nested");
        FileAttributes Attributes(string path) => path == document ? FileAttributes.Normal : FileAttributes.Directory;
        IEnumerable<string> Enumerate(string path) => path == Root ? [document, child] : [];
        var depth = Assert.Throws<InvalidOperationException>(() =>
            RagFolderScan.Scan(Root, () => { }, IsText, Enumerate, Attributes, maximumDepth: 0));
        Assert.Contains("depth limit", depth.Message);
        Assert.Contains("The existing index was kept. Add narrower folders as separate sources.", depth.Message);

        var denied = Assert.Throws<InvalidOperationException>(() =>
            RagFolderScan.Scan(Root, () => { }, IsText,
                path => path == Root ? [document, child] : throw new UnauthorizedAccessException("Synthetic denial."), Attributes));
        Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
    }

    [Fact]
    public void One_hundred_thousand_supported_files_plus_ordinary_folders_fit_the_production_budget()
    {
        string corpus = Path.Combine(Root, "corpus.v1");
        IEnumerable<string> Enumerate(string path)
        {
            if (path == corpus)
            {
                for (int i = 0; i < 1_000; i++) yield return Path.Combine(path, "folder-" + i + ".docs");
            }
            else
            {
                for (int i = 0; i < 100; i++) yield return Path.Combine(path, "document-" + i + ".txt");
                yield return Path.Combine(path, "other.bin");
            }
        }

        // Fixture files are the grandchildren of the corpus. Root ancestors
        // and directory names may contain dots (for example VSTest's net10.0).
        FileAttributes Attributes(string path)
        {
            string? parent = Path.GetDirectoryName(path);
            return parent is not null && Path.GetDirectoryName(parent) == corpus
                ? FileAttributes.Normal
                : FileAttributes.Directory;
        }

        List<string> files = RagFolderScan.Scan(corpus, () => { }, IsText, Enumerate, Attributes);
        Assert.Equal(100_000, files.Count);
        Assert.Equal(100_000, files.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Path.Combine(corpus, "folder-999.docs", "document-99.txt"), files[^1]);
    }

    [Fact]
    public void Retained_path_limit_is_independent_of_observation_limit_and_names_no_paths()
    {
        string document = Path.Combine(Root, "fixture.txt");
        string child = Path.Combine(Root, "pending-directory");
        FileAttributes Attributes(string path) => path == document ? FileAttributes.Normal : FileAttributes.Directory;
        IEnumerable<string> Enumerate(string path) => path == Root ? [document, child] : [];
        var limit = Assert.Throws<InvalidOperationException>(() => RagFolderScan.Scan(Root,
            () => { }, IsText, Enumerate, Attributes,
            maximumEntries: 10, maximumRetainedPathCharacters: document.Length + child.Length - 1));
        Assert.Contains("retained path limit", limit.Message);
        Assert.Contains("The existing index was kept. Add narrower folders as separate sources.", limit.Message);
        Assert.DoesNotContain(Root, limit.Message);
        Assert.Equal(document, Assert.Single(RagFolderScan.Scan(Root, () => { }, IsText, Enumerate,
            Attributes, maximumEntries: 10, maximumRetainedPathCharacters: document.Length + child.Length)));
    }

    [Fact]
    public void Existing_owner_endpoint_and_settings_expose_the_path_free_scan_failure()
    {
        string program = ReadRepoFile("src", "PaRuX.Server", "Program.cs");
        int route = program.IndexOf("/api/v1/rag/sources/{id}/reindex", StringComparison.Ordinal);
        int next = program.IndexOf("KnowledgeEndpoints.MapKnowledgeEndpoints(app)", StringComparison.Ordinal);
        Assert.True(route >= 0 && next > route);
        Assert.Contains("error = exception.Message", program[route..next]);
        Assert.Contains("StatusCodes.Status503ServiceUnavailable", program[route..next]);

        string client = ReadRepoFile("src", "PaRuX.App", "Services", "RagClient.cs");
        Assert.Contains("await response.Content.ReadAsStringAsync(ct)", client);
        Assert.Contains("): \" + detail", client);
        string view = ReadRepoFile("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        Assert.Contains("RagIndexStatus.Text = T(\"Indexing failed: \", \"Indicizzazione non riuscita: \") + ex.Message", view);
        string classic = ReadSource("RagStore.cs");
        string managed = ReadSource("RagStore.ManagedProviders.cs");
        const string deferred = "try { checksum = ComputeChecksum(file); }";
        Assert.Contains(deferred, classic);
        Assert.Contains(deferred, managed);
        Assert.Contains("catch { deferred++; continue; }", classic);
        Assert.Contains("catch { deferred++; continue; }", managed);
    }

    [Theory]
    [InlineData("RagStore.cs", "ScanIndexableFiles(folderPath, ct.ThrowIfCancellationRequested)", "ct.ThrowIfCancellationRequested();")]
    [InlineData("RagStore.ManagedProviders.cs", "ScanIndexableFiles(registration.FolderPath,", "RequireManagedIndexingIdle(cancellationToken, GamingActive);")]
    public void Both_rag_indexers_require_complete_inventory_and_current_admission_before_reconciliation(
        string filename, string invocation, string fence)
    {
        string source = ReadSource(filename);
        int scan = source.IndexOf(invocation, StringComparison.Ordinal);
        int clear = source.IndexOf("RemoveDeletedFiles(registration, diskFiles,", StringComparison.Ordinal);
        Assert.True(scan >= 0 && clear > scan);
        // Pruning receives the complete scan result itself, never a filtered or partial list (3531ce58f).
        Assert.Contains("List<string> diskFiles = ScanIndexableFiles(", source[..clear]);
        Assert.DoesNotContain("diskFiles.Remove", source[scan..clear]);
        Assert.Contains(fence, source[scan..clear]);
        int end = source.IndexOf(';', clear);
        string prune = source[clear..end];
        Assert.Contains(filename == "RagStore.cs" ? "ct.ThrowIfCancellationRequested"
            : "() => RequireManagedIndexingIdle(cancellationToken, GamingActive)", prune);
        string store = ReadSource("RagStore.cs");
        Assert.Contains("tx => RequireIndexingSource(connection, registration, tx)", store);

        Assert.Contains("RagFolderScan.Scan(folderPath, requireAdmission, DocumentTextExtractor.CanExtractForRag)", ReadSource("RagStore.cs"));
    }

    private static string ReadSource(string file) => ReadRepoFile("src", "PaRuX.Server", file);

    private static string ReadRepoFile(params string[] parts)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, Path.Combine(parts));
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
