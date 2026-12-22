using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Synthetic folders generated here; no real documents. Embeddings are not needed for any of these (no generative or
/// embedding model is loaded), which is itself part of what is verified.</summary>
public sealed class KnowledgeIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lks-idx-" + Guid.NewGuid().ToString("N"));
    private readonly string _docs;
    private readonly KnowledgeIndex _index;

    public KnowledgeIndexTests()
    {
        _docs = Path.Combine(_root, "docs");
        Directory.CreateDirectory(_docs);
        _index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
    }

    public void Dispose() { _index.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(_root, true); } catch { } }

    private string W(string rel, string text)
    {
        string full = Path.Combine(_docs, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private Task<IndexProgress> Index(IndexControl? control = null, CancellationToken ct = default) => _index.IndexFolderAsync("s1", _docs, null, control, ct);

    [Theory]
    [InlineData("exact-event", true)]
    [InlineData("different-name", false)]
    [InlineData("other-source", false)]
    [InlineData("excluded-event", false)]
    [InlineData("manual", false)]
    public async Task Only_a_scoped_watched_event_rechecks_equal_metadata_and_updates_sqlite_text(string scenario, bool updated)
    {
        const string previous = "autumnroute";
        const string current = "springroute";
        string changed = W("reviewed.txt", previous);
        string sibling = W("sibling.txt", "ordinarystone");
        string excluded = W("node_modules/ignored.txt", "outofscopeevidence");
        _ = await Index();
        Assert.Single(_index.Search(previous, KnowledgeSearchMode.Exact));

        var stamp = File.GetLastWriteTimeUtc(changed);
        long bytes = new FileInfo(changed).Length;
        File.WriteAllText(changed, current);
        File.SetLastWriteTimeUtc(changed, stamp);
        Assert.Equal(bytes, new FileInfo(changed).Length);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(changed));
        int hashingReads = 0;
        _index.InitialHashReadForTests = _ => hashingReads++;

        string id = scenario == "other-source" ? "sibling-source" : "s1";
        string registration = new('a', 64);
        string path = scenario switch
        {
            "different-name" => Path.Combine(_docs, "not-present.txt"),
            "excluded-event" => excluded,
            _ => changed
        };
        var hint = new WatchedFolderFileHints(new(id, _docs, registration, 7), [path], admit => admit());
        IReadOnlySet<string>? exact = null;
        _ = hint.Admit("s1", _docs, registration, 7, paths => { exact = paths; return WatchedFolderStart.Started; });
        var result = await _index.IndexFolderWithProblemReviewAsync("s1", _docs, new Progress<IndexProgress>(),
            new IndexControl(() => false), scenario != "manual", default, new(registration, 7, Guid.NewGuid()), exact);

        Assert.Equal(updated ? 1 : 0, result.Indexed);
        Assert.Equal(updated ? 1 : 2, result.Unchanged);
        Assert.Equal(updated ? 1 : 0, hashingReads); // The unchanged sibling was not pulled into the hash path.
        Assert.Equal(sibling, Assert.Single(_index.Search("ordinarystone", KnowledgeSearchMode.Exact)).FilePath);
        Assert.Equal(changed, Assert.Single(_index.Search(updated ? current : previous, KnowledgeSearchMode.Exact)).FilePath);
        Assert.Empty(_index.Search(updated ? previous : current, KnowledgeSearchMode.Exact));
        Assert.Empty(_index.Search("outofscopeevidence", KnowledgeSearchMode.Exact));
    }

    [Fact]
    public async Task Truncation_stays_with_its_projection_and_not_an_excluded_rename_or_repair()
    {
        string path = W("bounded.txt", new string('a', 128));
        using var index = new KnowledgeIndex(Path.Combine(_root, "bounded.db"), new KnowledgeIndexOptions
        {
            Limits = ExtractionLimits.Default with { MaxCharacters = 64 },
            EmbedChunks = false
        });
        await index.IndexFolderAsync("s1", _docs);
        var warning = Assert.Single(index.Problems("s1"));
        Assert.Equal("truncated", warning.Kind);
        Assert.Equal(1, (await index.IndexFolderAsync("s1", _docs)).Unchanged);
        Assert.Equal(warning, Assert.Single(index.Problems("s1")));

        var excluded = Directory.CreateDirectory(Path.Combine(_docs, "node_modules"));
        string excludedPath = Path.Combine(excluded.FullName, "private.txt");
        File.Move(path, excludedPath);
        Assert.Equal(1, (await index.IndexFolderAsync("s1", _docs)).Removed);
        Assert.Empty(index.Problems("s1"));

        File.Move(excludedPath, path);
        Assert.Equal(1, (await index.IndexFolderAsync("s1", _docs)).Indexed);
        Assert.Equal(warning, Assert.Single(index.Problems("s1")));
        W("bounded.txt", "repaired and within the configured limit");
        Assert.Equal(1, (await index.IndexFolderAsync("s1", _docs)).Indexed);
        Assert.Empty(index.Problems("s1"));
    }

    [Fact]
    public async Task File_lookup_scopes_before_the_sql_limit_and_ranks_older_exact_names_first()
    {
        const string selectedId = "selected 'physical' folder";
        string selectedRoot = Path.Combine(_root, "selected");
        Directory.CreateDirectory(selectedRoot);
        string selected = Path.Combine(selectedRoot, "Spec.txt");
        await File.WriteAllTextAsync(selected, "Authorized reference version.");
        File.SetLastWriteTimeUtc(selected, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await _index.IndexFolderAsync(selectedId, selectedRoot);
        for (int i = 0; i < 501; i++) W($"Spec.txt-{i:000}.txt", $"Unrelated file version {i}.");
        await Index();

        Assert.Equal(selectedId, Assert.Single(_index.FindFiles("Spec.txt", new[] { selectedId }, 1)).SourceId);
        Assert.Equal("Spec.txt", Assert.Single(_index.FindFiles("Spec.txt", null, 1)).Name);
        Assert.Empty(_index.FindFiles("Spec.txt", Array.Empty<string>(), 10));
        Assert.Empty(_index.FindFiles("Spec.txt", new[] { "other scope" }, 10));
        Assert.Empty(_index.FindFiles("Spec.txt", null, 0));
    }

    [Fact]
    public async Task Corpus_scan_filters_before_limit_and_never_returns_filename_or_duplicate_chunks()
    {
        W("unselected.txt", "External work sample.");
        await Index();
        string selectedRoot = Path.Combine(_root, "selected");
        Directory.CreateDirectory(selectedRoot);
        await File.WriteAllTextAsync(Path.Combine(selectedRoot, "chosen.txt"), "A scoped body marker.");
        await File.WriteAllTextAsync(Path.Combine(selectedRoot, "copy.txt"), "A scoped body marker.");
        const string scope = "selected 'quoted' scope";
        await _index.IndexFolderAsync(scope, selectedRoot);

        var limited = Assert.Single(_index.ScanChunks(new[] { scope }, 1));
        Assert.Equal("scan", limited.Match);
        Assert.Equal("A scoped body marker.", limited.Text);
        Assert.Single(_index.ScanChunks(new[] { scope }, 20));
        Assert.Equal(2, _index.ScanChunks(null, 20).Count);
        Assert.Empty(_index.ScanChunks(new[] { "other scope" }, 20));
        Assert.Empty(_index.ScanChunks(Array.Empty<string>(), 20));
        Assert.Empty(_index.ScanChunks(null, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corpus_scan_uses_one_surviving_duplicate_when_the_canonical_body_is_gone(bool replace)
    {
        const string body = "Twin calibration body marker.";
        const string replacement = "Replacement baseline with different content.";
        string original = W("primary.txt", body);
        Assert.Equal(1, (await Index()).Indexed);

        W("first-copy.txt", body);
        Assert.Equal(1, (await Index()).Duplicates);
        W("second-copy.txt", body);
        Assert.Equal(1, (await Index()).Duplicates);
        Assert.Equal("primary.txt", Assert.Single(_index.ScanChunks(["s1"], 10)).FileName);

        string otherRoot = Directory.CreateDirectory(Path.Combine(_root, "other-corpus")).FullName;
        await File.WriteAllTextAsync(Path.Combine(otherRoot, "unselected.txt"), body);
        await _index.IndexFolderAsync("other", otherRoot);

        if (replace) W("primary.txt", replacement);
        else File.Delete(original);
        IndexProgress scan = await Index();
        Assert.Equal(replace ? 1 : 0, scan.Indexed);
        Assert.Equal(replace ? 0 : 1, scan.Removed);

        var chosen = Assert.Single(_index.ScanChunks(["s1"], 1));
        Assert.Equal("first-copy.txt", chosen.FileName);
        Assert.Equal(body, chosen.Text);
        var all = _index.ScanChunks(["s1"], 10);
        Assert.Equal(replace ? 2 : 1, all.Count);
        Assert.Single(all, hit => hit.Text == body);
        Assert.DoesNotContain(all, hit => hit.FileName is "second-copy.txt" or "unselected.txt");
        Assert.Equal(replace, all.Any(hit => hit.FileName == "primary.txt" && hit.Text == replacement));
        Assert.Equal(2, _index.ScanChunks(null, 10).Count(hit => hit.Text == body));
    }

    [Fact]
    public async Task Corpus_scan_preserves_a_real_heading_matching_the_synthetic_file_label()
    {
        W("guide.md", "# file name\nFile: published baseline record.\n");
        await Index();

        var file = Assert.Single(_index.FindFiles("guide.md", new[] { "s1" }));
        var scan = Assert.Single(_index.ScanChunks(new[] { "s1" }, 10));
        Assert.Equal("file name", scan.Position.Heading);
        Assert.Contains("File: published baseline record.", scan.Text);
        Assert.DoesNotContain("File: guide.md", scan.Text);

        var passage = Assert.Single(_index.GetPassages(file.Id));
        Assert.Equal(scan.Text, passage.Text);
        Assert.Equal(scan.Position, passage.Position);
    }

    [Theory]
    [InlineData(13, true)] // SQLITE_FULL
    [InlineData(5, false)] // SQLITE_BUSY
    [InlineData(8, false)] // SQLITE_READONLY
    [InlineData(10, false)] // SQLITE_IOERR
    [InlineData(11, false)] // SQLITE_CORRUPT
    public void Disk_full_classifier_distinguishes_sqlite_failures(int code, bool expected)
    {
        var error = new Microsoft.Data.Sqlite.SqliteException("synthetic SQLite failure", code);
        Assert.Equal(expected, KnowledgeIndex.IsIndexDiskFull(error));
        Assert.Equal(expected, KnowledgeIndex.IsIndexDiskFull(new InvalidOperationException("wrapper", error)));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), true)]
    [InlineData(unchecked((int)0x80070027), true)]
    [InlineData(unchecked((int)0x80070005), false)]
    [InlineData(unchecked((int)0x80070020), false)]
    public void Disk_full_classifier_distinguishes_windows_io_failures(int hresult, bool expected) =>
        Assert.Equal(expected, KnowledgeIndex.IsIndexDiskFull(new IOException("synthetic IO failure", hresult)));

    private sealed class FailOnSecondFile : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value)
        {
            if (value.State == "running" && value.FilesSeen == 2)
                throw new Microsoft.Data.Sqlite.SqliteException("synthetic full volume", 13);
        }
    }

    [Fact]
    public async Task Interrupted_indexing_retains_committed_documents_and_can_resume()
    {
        W("a.txt", "alpha checkpoint text");
        W("b.txt", "beta checkpoint text");
        // Inject SQLITE_FULL before the second document. No volume is filled.
        var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => _index.IndexFolderAsync("s1", _docs, new FailOnSecondFile()));
        Assert.True(KnowledgeIndex.IsIndexDiskFull(error));
        Assert.Single(_index.Search("checkpoint text", KnowledgeSearchMode.Lexical));
        IndexProgress resumed = await Index();
        Assert.Equal(1, resumed.Unchanged);
        Assert.Equal(1, resumed.Indexed);
        Assert.Equal(2, _index.Search("checkpoint text", KnowledgeSearchMode.Lexical).Count);
    }

    [Fact]
    public async Task SQLite_page_quota_reports_full_without_losing_previously_committed_documents()
    {
        string database = Path.Combine(_root, "knowledge.db");
        W("a.txt", "first durable record alpinemarker");
        Assert.Equal(1, (await Index()).Indexed);
        W("b.txt", "new record meadowmarker\n" + string.Join(' ', Enumerable.Range(0, 20_000)
            .Select(i => "synthetic-entry-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))));

        _index.ConfigureConnectionForTests = connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA page_count";
            long currentPages = (long)command.ExecuteScalar()!;
            command.CommandText = "PRAGMA max_page_count = " +
                currentPages.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(currentPages, (long)command.ExecuteScalar()!);
        };
        try
        {
            var full = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => Index());
            Assert.Equal(13, full.SqliteErrorCode);
            Assert.True(KnowledgeIndex.IsIndexDiskFull(full));
        }
        finally { _index.ConfigureConnectionForTests = null; }

        using var reopened = new KnowledgeIndex(database);
        Assert.Single(reopened.Search("alpinemarker", KnowledgeSearchMode.Lexical));
        Assert.Empty(reopened.Search("meadowmarker", KnowledgeSearchMode.Lexical));
        Assert.Equal(1, (await reopened.IndexFolderAsync("s1", _docs)).Indexed);
        Assert.NotEmpty(reopened.Search("meadowmarker", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public void Fts5_is_available_in_the_bundled_sqlite() => Assert.True(_index.HasFts5);

    [Fact]
    public async Task First_index_then_unchanged_files_are_not_touched()
    {
        W("a.txt", "Calibration of the mass flow controller");
        W("b.md", "Other notes");

        IndexProgress first = await Index();
        IndexProgress second = await Index();

        Assert.Equal(2, first.Indexed);
        Assert.Equal(2, second.Unchanged);
        Assert.Equal(0, second.Indexed);
    }

    [Fact]
    public async Task Modified_file_is_reindexed_and_deleted_file_is_removed()
    {
        string a = W("a.txt", "alpha content");
        W("b.txt", "beta content");
        await Index();

        await Task.Delay(30);
        File.WriteAllText(a, "gamma replacement text");
        File.Delete(Path.Combine(_docs, "b.txt"));
        IndexProgress p = await Index();

        Assert.Equal(1, p.Indexed);
        Assert.Equal(1, p.Removed);
        Assert.Empty(_index.Search("alpha", KnowledgeSearchMode.Lexical));
        Assert.Empty(_index.Search("beta", KnowledgeSearchMode.Lexical));
        Assert.Single(_index.Search("gamma", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public async Task Unclassifiable_entries_preserve_only_exact_prior_rows_and_report_sanitized_problems()
    {
        string uncertainFile = W("notes.txt", "deltastone evidence");
        string uncertainDir = Path.GetDirectoryName(W(Path.Combine("work", "child.txt"), "safestone evidence"))!;
        string nearFile = W("notes.txt-next.txt", "singlemarker evidence");
        string nearChild = W(Path.Combine("workbench", "gone.txt"), "doublemarker evidence");
        await Index();
        long fileId = Assert.Single(_index.FindFiles("notes.txt", new[] { "s1" }), x => x.Path == uncertainFile).Id;
        long childId = Assert.Single(_index.FindFiles("child.txt", new[] { "s1" })).Id;
        File.Delete(nearFile);
        File.Delete(nearChild);
        File.WriteAllText(uncertainFile, "forbiddenfreshtext must not be opened");
        const string reservedName = ".env.synthetic-path-fixture";
        string reservedPath = W(reservedName, "synthetic fixture, not a secret");
        const string privateError = "absolute-private-fixture-data";
        _index.ReadEntryAttributes = path =>
        {
            if (path == uncertainFile || path == reservedPath) throw new UnauthorizedAccessException(privateError);
            if (path == uncertainDir) throw new IOException(privateError);
            if (Path.GetDirectoryName(path) == uncertainDir)
                throw new InvalidOperationException("Unexpected traversal of the unavailable directory.");
            return File.GetAttributes(path);
        };

        IndexProgress p = await Index();
        Assert.Equal(3, p.Failed);
        Assert.Equal(2, p.Removed);
        Assert.Equal(fileId, Assert.Single(_index.FindFiles("notes.txt", new[] { "s1" })).Id);
        Assert.Equal(childId, Assert.Single(_index.FindFiles("child.txt", new[] { "s1" })).Id);
        using (var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db")))
            foreach (string word in new[] { "deltastone", "safestone" })
                Assert.True(Assert.Single(reopened.Search(word, KnowledgeSearchMode.Lexical)).IsPreviousIndexedVersion);
        foreach (string word in new[] { "singlemarker", "doublemarker", "forbiddenfreshtext" })
            Assert.Empty(_index.Search(word, KnowledgeSearchMode.Lexical));
        var problems = _index.Problems("s1");
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, x => x.Kind == "access");
        Assert.Contains(problems, x => x.Kind == "io");
        Assert.All(problems, x =>
        {
            Assert.Equal(".", x.RelativePath);
            Assert.DoesNotContain(reservedName, x.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain(privateError, x.Reason, StringComparison.Ordinal);
        });

        _index.ReadEntryAttributes = File.GetAttributes;
        File.Delete(uncertainFile);
        File.Delete(reservedPath);
        Directory.Delete(uncertainDir, recursive: true);
        Assert.Equal(2, (await Index()).Removed);
        Assert.Empty(_index.Problems("s1"));
        Assert.Empty(_index.Search("safestone", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public async Task Enumerated_but_raced_away_digest_twin_is_not_relocated_by_same_scan()
    {
        string oldFile = W("old.txt", "protectedstone contents");
        await Index();
        long oldId = Assert.Single(_index.FindFiles("old.txt", new[] { "s1" })).Id;
        W("new.txt", "protectedstone contents");
        _index.ReadEntryAttributes = path =>
        {
            if (path != oldFile) return File.GetAttributes(path);
            File.Delete(path);
            throw new FileNotFoundException("Metadata raced with deletion.");
        };

        IndexProgress p = await Index();
        Assert.Equal(1, p.Failed);
        Assert.Equal(0, p.Renamed);
        Assert.Equal(0, p.Removed);
        Assert.Equal(oldId, Assert.Single(_index.FindFiles("old.txt", new[] { "s1" })).Id);
        Assert.NotEqual(oldId, Assert.Single(_index.FindFiles("new.txt", new[] { "s1" })).Id);
        var hits = _index.Search("protectedstone", KnowledgeSearchMode.Lexical);
        Assert.True(Assert.Single(hits, hit => hit.FilePath == oldFile).IsPreviousIndexedVersion);
        Assert.False(Assert.Single(hits, hit => hit.FileName == "new.txt").IsPreviousIndexedVersion);
        Assert.Equal("io", Assert.Single(_index.Problems("s1")).Kind);
    }

    private sealed class UnixPermissionFactAttribute : FactAttribute
    {
        public UnixPermissionFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires Linux filesystem permission denial; Windows ACL acceptance is separate.";
        }
    }

    [UnixPermissionFact]
    public async Task Unreadable_subtree_does_not_move_its_searchable_digest_twin()
    {
        string original = W(Path.Combine("original", "old.txt"), "twinmarker contents");
        string directory = Path.GetDirectoryName(original)!;
        await Index();
        long originalId = Assert.Single(_index.FindFiles("old.txt", new[] { "s1" })).Id;
        string copy = W("new.txt", "twinmarker contents");
        UnixFileMode mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(directory));
            Assert.False(File.Exists(original));
            IndexProgress partial = await Index();
            Assert.Equal(0, partial.Renamed);
            Assert.Equal(0, partial.Removed);
            Assert.Equal(originalId, Assert.Single(_index.FindFiles("old.txt", new[] { "s1" })).Id);
            Assert.NotEqual(originalId, Assert.Single(_index.FindFiles("new.txt", new[] { "s1" })).Id);
            var hits = _index.Search("twinmarker", KnowledgeSearchMode.Lexical);
            Assert.True(Assert.Single(hits, item => item.FilePath == original).IsPreviousIndexedVersion);
            Assert.False(Assert.Single(hits, item => item.FilePath == copy).IsPreviousIndexedVersion);
            Assert.Contains(_index.Problems("s1"), item => item.Kind == "folder");
        }
        finally { File.SetUnixFileMode(directory, mode); }

        File.Delete(copy);
        IndexProgress complete = await Index();
        Assert.Equal(1, complete.Removed);
        Assert.Equal(originalId, Assert.Single(_index.FindFiles("old.txt", new[] { "s1" })).Id);
        Assert.Empty(_index.FindFiles("new.txt", new[] { "s1" }));
        Assert.False(Assert.Single(_index.Search("twinmarker", KnowledgeSearchMode.Lexical)).IsPreviousIndexedVersion);
        Assert.Empty(_index.Problems("s1"));
    }

    [UnixPermissionFact]
    public async Task Unreadable_subtree_does_not_mark_case_distinct_readable_sibling_stale()
    {
        string denied = W(Path.Combine("Manuals", "locked.txt"), "lockedmanualtoken");
        W(Path.Combine("manuals", "healthy.txt"), "healthymanualtoken");
        await Index();
        string folder = Path.GetDirectoryName(denied)!;
        UnixFileMode permittedMode = File.GetUnixFileMode(folder);
        try
        {
            File.SetUnixFileMode(folder, UnixFileMode.None);
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(folder));
            Assert.Equal(0, (await Index()).Removed);
            Assert.True(Assert.Single(_index.Search("lockedmanualtoken", KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
            Assert.False(Assert.Single(_index.Search("healthymanualtoken", KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
        }
        finally { File.SetUnixFileMode(folder, permittedMode); }
    }

    [Fact]
    public async Task Positive_observation_wins_over_an_overlapping_refusal_during_reconciliation()
    {
        string observed = W(Path.Combine("mixed", "observed.txt"), "positiveobservationtoken");
        string refused = W(Path.Combine("mixed", "refused.txt"), "refusedobservationtoken");
        await Index();
        string folder = Path.GetDirectoryName(observed)!;
        string db = Path.Combine(_root, "knowledge.db");

        // Supply the narrow reconciliation inputs directly: a path can be
        // positively collected even when the scan has an overlapping refusal.
        // No filesystem ACL, scan concurrency hook or permission change is needed.
        const System.Reflection.BindingFlags scope = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic;
        var reconcile = typeof(KnowledgeIndex).GetMethod("RemoveMissing", scope);
        Assert.NotNull(reconcile);
        Assert.Equal(0, Assert.IsType<int>(reconcile.Invoke(_index,
            ["s1", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { observed },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { folder },
                new List<string> { folder }, new Dictionary<string, bool>()])));

        using var reopened = new KnowledgeIndex(db);
        Assert.False(Assert.Single(reopened.Search("positiveobservationtoken", KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
        var prior = Assert.Single(reopened.Search("refusedobservationtoken", KnowledgeSearchMode.Exact));
        Assert.Equal(refused, prior.FilePath);
        Assert.True(prior.IsPreviousIndexedVersion);
    }

    [Fact]
    public async Task Failed_read_marks_only_exact_prior_file_and_retry_revalidates_same_timestamp()
    {
        const string oldWord = "retainedhashmarker";
        const string newWord = "replacementhashmarker";
        string denied = W("denied.txt", oldWord);
        W("sibling.txt", "unaffectedhashmarker");
        Assert.Equal(2, (await Index()).Indexed);
        var before = Assert.Single(_index.Search(oldWord, KnowledgeSearchMode.Exact));
        DateTime beforeTimestamp = File.GetLastWriteTimeUtc(denied);
        var original = Assert.Single(_index.FindFiles("denied.txt", ["s1"]));
        File.WriteAllText(denied, newWord);
        try
        {
            // The existing source-linked seam runs only on a real initial read with a control.
            _index.InitialHashReadForTests = _ => throw new UnauthorizedAccessException("private fixture error");
            Assert.Equal(1, (await Index(new IndexControl())).Failed);
        }
        finally { _index.InitialHashReadForTests = null; }

        using (var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db")))
        {
            var retained = Assert.Single(reopened.Search(oldWord, KnowledgeSearchMode.Exact));
            Assert.True(retained.IsPreviousIndexedVersion);
            Assert.Equal(before.ChunkId, retained.ChunkId);
            Assert.Equal(before.Citation, retained.Citation);
            Assert.Equal(original.Id, Assert.Single(reopened.FindFiles("denied.txt", ["s1"])).Id);
            Assert.False(Assert.Single(reopened.Search("unaffectedhashmarker", KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
            Assert.Empty(reopened.Search(newWord, KnowledgeSearchMode.Exact));
            Assert.DoesNotContain("private fixture error", Assert.Single(reopened.Problems("s1")).Reason);
        }

        File.WriteAllText(denied, oldWord);
        File.SetLastWriteTimeUtc(denied, beforeTimestamp);
        int hashReads = 0;
        try
        {
            _index.InitialHashReadForTests = _ => hashReads++;
            Assert.Equal(2, (await Index(new IndexControl())).Unchanged);
        }
        finally { _index.InitialHashReadForTests = null; }
        Assert.True(hashReads > 0);
        var restored = Assert.Single(_index.Search(oldWord, KnowledgeSearchMode.Exact));
        Assert.False(restored.IsPreviousIndexedVersion);
        Assert.Equal(before.ChunkId, restored.ChunkId);
        Assert.Empty(_index.Problems("s1"));
    }

    [Fact]
    public async Task Cancellation_during_entry_classification_propagates_without_cleanup()
    {
        string blocked = W("block.txt", "retainedstone contents");
        string deleted = W("absent.txt", "alsoretained contents");
        await Index();
        File.Delete(deleted);
        using var cts = new CancellationTokenSource();
        _index.ReadEntryAttributes = path =>
        {
            if (path != blocked) return File.GetAttributes(path);
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Index(ct: cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(Assert.Single(_index.Search("alsoretained", KnowledgeSearchMode.Lexical)).IsPreviousIndexedVersion);
        Assert.Empty(_index.Problems("s1"));
    }

    [Fact]
    public async Task Rename_keeps_the_index_without_reextracting_and_duplicates_are_flagged()
    {
        string a = W("old.txt", "unique rename payload");
        await Index();
        File.Move(a, Path.Combine(_docs, "new.txt"));
        IndexProgress renamed = await Index();
        Assert.Equal(1, renamed.Renamed);
        Assert.Equal(0, renamed.Indexed);
        Assert.Equal("new.txt", _index.Search("rename payload", KnowledgeSearchMode.Lexical)[0].FileName);

        W("copy.txt", "unique rename payload");
        IndexProgress dup = await Index();
        Assert.Equal(1, dup.Duplicates);
    }

    private const string CalibrationTable = "Name,Value\ncalibrationmarker,42\n";

    [Theory]
    [InlineData("txt", "csv")]
    [InlineData("csv", "txt")]
    public async Task Cross_format_move_indexes_the_new_projection_even_when_bytes_are_identical(
        string from, string to)
    {
        string original = W("old." + from, CalibrationTable);
        Assert.Equal(1, (await Index()).Indexed);

        string movedName = "new." + to;
        File.Move(original, Path.Combine(_docs, movedName));
        var scan = await Index();
        Assert.Equal(0, scan.Renamed);
        Assert.Equal(1, scan.Indexed);
        Assert.Equal(1, scan.Removed);
        Assert.Equal(1, (await Index()).Unchanged);
        var hit = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(movedName, hit.FileName);
        Assert.Equal(to == "csv" ? movedName : null, hit.Position.Sheet);
    }

    [Fact]
    public async Task Corpus_dedup_preserves_different_projections_and_falls_back_to_same_format_copy()
    {
        W("reference.txt", CalibrationTable);
        await Index();
        string table = W("primary.csv", CalibrationTable);
        Assert.Equal(0, (await Index()).Duplicates);
        W("copy.CSV", CalibrationTable);
        Assert.Equal(1, (await Index()).Duplicates);
        var initial = _index.ScanChunks(["s1"], 10);
        Assert.Equal(2, initial.Count);
        Assert.Contains(initial, hit => hit.FileName == "reference.txt" && hit.Position.Sheet == null);
        Assert.Contains(initial, hit => hit.FileName == "primary.csv" && hit.Position.Sheet == "primary.csv");

        File.Delete(table);
        Assert.Equal(1, (await Index()).Removed);
        var surviving = _index.ScanChunks(["s1"], 10);
        Assert.Equal(2, surviving.Count);
        Assert.Contains(surviving, hit => hit.FileName == "copy.CSV" && hit.Position.Sheet == "copy.CSV");
    }

    [Fact]
    public async Task Ordinary_move_with_different_extension_casing_still_reuses_the_index()
    {
        string original = W("old.txt", CalibrationTable);
        await Index();
        File.Move(original, Path.Combine(_docs, "new.TXT"));
        var scan = await Index();
        Assert.Equal(1, scan.Renamed);
        Assert.Equal(0, scan.Indexed);
        Assert.Equal("new.TXT", Assert.Single(_index.ScanChunks(["s1"], 10)).FileName);
    }

    [Fact]
    public async Task Failed_cross_format_decode_does_not_publish_an_old_text_projection_under_the_new_name()
    {
        string original = W("old.txt", "ordinary text, not a workbook: calibrationmarker");
        await Index();
        File.Move(original, Path.Combine(_docs, "new.xlsx"));
        var scan = await Index();
        Assert.Equal(0, scan.Renamed);
        Assert.Equal(1, scan.Failed);
        Assert.Equal(1, scan.Removed);
        Assert.Empty(_index.ScanChunks(["s1"], 10));
        Assert.Empty(_index.Search("calibrationmarker", KnowledgeSearchMode.Lexical));
    }

    private const string ModeTable = "signal|status\tquality\nmodeprobe|green\taccepted\n";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_bytes_under_distinct_delimiter_policies_are_indexed_independently(bool move)
    {
        string old = W("reviewed.psv", ModeTable);
        await Index();
        var prior = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Contains("signal=modeprobe;", prior.Text);
        string destination = Path.Combine(_docs, "candidate.tsv");
        if (move) File.Move(old, destination); else File.Copy(old, destination);

        var result = await Index();
        Assert.Equal(0, result.Renamed);
        Assert.Equal(1, result.Indexed);
        Assert.Equal(0, result.Duplicates);
        Assert.Equal(move ? 1 : 0, result.Removed);
        var hits = _index.ScanChunks(["s1"], 10);
        var fresh = Assert.Single(hits.Where(hit => hit.FilePath == destination));
        Assert.NotEqual(prior.ChunkId, fresh.ChunkId);
        Assert.Contains("signal|status=modeprobe|green", fresh.Text);
        Assert.Contains("quality=accepted", fresh.Text);
        Assert.Equal("candidate.tsv", fresh.Position.Sheet);
        Assert.Contains(_index.Search("modeprobe", KnowledgeSearchMode.Lexical), hit => hit.FilePath == destination);
        if (!move)
            Assert.Equal(prior.ChunkId, Assert.Single(hits.Where(hit => hit.FilePath == old)).ChunkId);
    }

    [Fact]
    public async Task Changed_destination_after_initial_hash_preserves_the_previous_citation_for_later_retry()
    {
        string old = W("reviewed.psv", ModeTable);
        await Index();
        var prior = Assert.Single(_index.ScanChunks(["s1"], 10));
        string destination = Path.Combine(_docs, "candidate.tsv");
        File.Move(old, destination);
        bool changed = false;
        _index.InitialHashReadForTests = _ =>
        {
            if (changed) return;
            changed = true;
            File.SetLastWriteTimeUtc(destination, new DateTime(2001, 7, 9, 11, 31, 0, DateTimeKind.Utc));
        };
        var rejected = await Index(new IndexControl());
        Assert.True(changed);
        Assert.Equal(1, rejected.Failed);
        Assert.Equal(0, rejected.Removed);
        var retained = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(prior.ChunkId, retained.ChunkId);
        Assert.Equal(old, retained.FilePath);
        Assert.True(retained.IsPreviousIndexedVersion);

        _index.InitialHashReadForTests = null;
        File.WriteAllText(destination, ModeTable);
        var retried = await Index();
        Assert.Equal(1, retried.Indexed);
        var fresh = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(destination, fresh.FilePath);
        Assert.Contains("quality=accepted", fresh.Text);
    }

    [Theory]
    [InlineData("oldcalibration.csv", "newcalibration.csv")]
    [InlineData("oldcalibration.csv", "OLDCALIBRATION.CSV")]
    [InlineData("oldcalibration.tsv", "newcalibration.tab")]
    public async Task Delimited_move_rebinds_sheet_and_filename_without_reassigning_citation_ids(
        string originalName, string movedName)
    {
        string original = W(originalName, originalName.EndsWith(".tsv", StringComparison.Ordinal)
            ? CalibrationTable.Replace(',', '\t') : CalibrationTable);
        await Index();
        var before = Assert.Single(_index.ScanChunks(["s1"], 10));
        // The intermediate name permits a case-only rename on Windows, too.
        string intermediate = Path.Combine(_docs, "intermediate.csv");
        File.Move(original, intermediate);
        File.Move(intermediate, Path.Combine(_docs, movedName));
        var result = await Index();
        Assert.Equal(1, result.Renamed);
        Assert.Equal(0, result.Indexed);
        var after = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(before.ChunkId, after.ChunkId);
        Assert.Equal(before.Text, after.Text);
        Assert.Equal(before.Position.CellRange, after.Position.CellRange);
        Assert.Equal(movedName, after.Position.Sheet);
        Assert.Equal(movedName, after.FileName);
        Assert.Equal("File: " + movedName, ReadDelimitedSyntheticHeader());
        if (originalName != movedName.ToLowerInvariant())
        {
            Assert.Equal(1L, CountDelimitedHeaderFts(movedName));
            Assert.Equal(0L, CountDelimitedHeaderFts(originalName));
        }
        Assert.Equal(1, (await Index()).Unchanged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warm_delimited_move_repairs_only_a_consistent_old_citation(bool ambiguous)
    {
        string original = W("oldcalibration.csv", CalibrationTable);
        await Index();
        var before = Assert.Single(_index.ScanChunks(["s1"], 10));
        string moved = Path.Combine(_docs, "newcalibration.csv");
        File.Move(original, moved);
        using (var db = OpenDelimitedFixtureDatabase())
        {
            using var simulatePriorRename = db.CreateCommand();
            simulatePriorRename.CommandText = @"UPDATE kn_files SET path=$path,name='newcalibration.csv';
UPDATE kn_chunks SET sheet='unproved.csv' WHERE ord>0 AND $ambiguous=1;";
            simulatePriorRename.Parameters.AddWithValue("$path", moved);
            simulatePriorRename.Parameters.AddWithValue("$ambiguous", ambiguous ? 1 : 0);
            simulatePriorRename.ExecuteNonQuery();
        }
        using var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        var sweep = await reopened.IndexFolderAsync("s1", _docs);
        var after = Assert.Single(reopened.ScanChunks(["s1"], 10));
        Assert.Equal(before.ChunkId, after.ChunkId);
        Assert.Equal(ambiguous, after.IsPreviousIndexedVersion);
        Assert.Equal(ambiguous ? "unproved.csv" : "newcalibration.csv", after.Position.Sheet);
        Assert.Equal(ambiguous ? 1 : 0, sweep.Failed);
        Assert.Equal(ambiguous ? "File: oldcalibration.csv" : "File: newcalibration.csv", ReadDelimitedSyntheticHeader());
    }

    [Fact]
    public async Task Delimited_move_does_not_rebind_when_the_observed_source_changes_after_first_hash()
    {
        string original = W("oldcalibration.csv", CalibrationTable);
        await Index();
        var before = Assert.Single(_index.ScanChunks(["s1"], 10));
        string moved = Path.Combine(_docs, "newcalibration.csv");
        File.Move(original, moved);
        bool changed = false;
        _index.InitialHashReadForTests = _ =>
        {
            if (changed) return;
            changed = true;
            File.SetLastWriteTimeUtc(moved, new DateTime(2001, 7, 9, 11, 31, 0, DateTimeKind.Utc));
        };
        var result = await Index(new IndexControl());
        Assert.True(changed);
        Assert.Equal(0, result.Renamed);
        Assert.Equal(1, result.Failed);
        var kept = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(before.ChunkId, kept.ChunkId);
        Assert.Equal("oldcalibration.csv", kept.Position.Sheet);
        Assert.True(kept.IsPreviousIndexedVersion);
        Assert.Equal("File: oldcalibration.csv", ReadDelimitedSyntheticHeader());

        _index.InitialHashReadForTests = null;
        Assert.Equal(1, (await Index()).Renamed);
        Assert.Equal("newcalibration.csv", Assert.Single(_index.ScanChunks(["s1"], 10)).Position.Sheet);
    }

    [Fact]
    public async Task Unchanged_delimited_file_uses_normal_lookup_connection_and_never_hashes()
    {
        string original = W("reference.txt", CalibrationTable);
        await Index();
        int opened = 0;
        _index.ConfigureConnectionForTests = _ => opened++;
        int reads = 0;
        _index.InitialHashReadForTests = _ => reads++;
        Assert.Equal(1, (await Index(new IndexControl())).Unchanged);
        Assert.Equal(0, reads);
        int plainLookupConnections = opened;

        File.Move(original, Path.Combine(_docs, "calibration.csv"));
        _index.InitialHashReadForTests = null;
        Assert.Equal(1, (await Index()).Indexed);
        opened = 0;
        _index.InitialHashReadForTests = _ => reads++;
        var sweep = await Index(new IndexControl());
        Assert.Equal(1, sweep.Unchanged);
        Assert.Equal(0, sweep.Failed);
        Assert.Equal(plainLookupConnections, opened);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Competing_index_writer_at_the_exact_target_refuses_delimited_move_without_replacing_either_row()
    {
        string original = W("oldcalibration.csv", CalibrationTable);
        string peer = W("peer.csv", "Name,Value\npeerwriter,75\n");
        await Index();
        var before = _index.ScanChunks(["s1"], 10).ToDictionary(hit => hit.FileName);
        File.Delete(peer);
        string moved = Path.Combine(_docs, "newcalibration.csv");
        File.Move(original, moved);

        bool competingWriter = false;
        _index.InitialHashReadForTests = _ =>
        {
            if (competingWriter) return;
            competingWriter = true;
            using var db = OpenDelimitedFixtureDatabase();
            using var update = db.CreateCommand();
            // Stage a separate writer's competing path after this walk's
            // initial lookup, without running a second scan inside the callback.
            update.CommandText = "UPDATE kn_files SET path=$path,name='newcalibration.csv' WHERE source_id='s1' AND path=$peer;";
            update.Parameters.AddWithValue("$path", moved);
            update.Parameters.AddWithValue("$peer", peer);
            Assert.Equal(1, update.ExecuteNonQuery());
        };

        var result = await Index(new IndexControl());
        Assert.True(competingWriter);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Renamed);
        var after = _index.ScanChunks(["s1"], 10).ToDictionary(hit => hit.FileName);
        Assert.Equal(2, after.Count);
        var previous = after["oldcalibration.csv"];
        Assert.True(previous.IsPreviousIndexedVersion);
        Assert.Equal(before["oldcalibration.csv"].ChunkId, previous.ChunkId);
        Assert.Equal("oldcalibration.csv", previous.Position.Sheet);
        var competing = after["newcalibration.csv"];
        Assert.False(competing.IsPreviousIndexedVersion);
        Assert.Equal(before["peer.csv"].ChunkId, competing.ChunkId);
        Assert.Equal(before["peer.csv"].Text, competing.Text);
        Assert.Equal(before["peer.csv"].Position, competing.Position);
    }

    [Fact]
    public async Task Warm_txt_projection_at_csv_path_is_reparsed_with_new_position_ids()
    {
        W("unrelated.txt", "unrelated plain reference");
        W("healthy.csv", "Name,Value\nseparate,85\n");
        var legacy = await StageLegacyTxtCsvMove();
        var before = _index.ScanChunks(["s1"], 10).ToDictionary(hit => hit.FileName);
        using var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        var sweep = await reopened.IndexFolderAsync("s1", _docs);
        Assert.Equal(1, sweep.Indexed);
        Assert.Equal(2, sweep.Unchanged);
        var after = reopened.ScanChunks(["s1"], 10).ToDictionary(hit => hit.FileName);
        var table = after[Path.GetFileName(legacy.Path)];
        Assert.NotEqual(legacy.Body.ChunkId, table.ChunkId);
        Assert.NotEqual(legacy.FileId, Assert.Single(reopened.FindFiles("legacy.csv", ["s1"])).Id);
        Assert.False(table.IsPreviousIndexedVersion);
        Assert.Equal("legacy.csv", table.Position.Sheet);
        Assert.Equal("rows 1-2", table.Position.CellRange);
        Assert.Contains("Name=calibrationmarker", table.Text);
        Assert.Equal(before["unrelated.txt"].ChunkId, after["unrelated.txt"].ChunkId);
        Assert.Equal(before["healthy.csv"].ChunkId, after["healthy.csv"].ChunkId);
    }

    [Theory]
    [InlineData("File: legacy.csv")]
    [InlineData("File: earlier.csv")]
    [InlineData("File: folder/legacy.txt")]
    public async Task Legacy_plain_csv_without_an_exact_old_txt_basename_stays_untouched(string label)
    {
        var legacy = await StageLegacyTxtCsvMove();
        UpdateLegacyTxtCsvHeader(label);
        var sweep = await Index();
        Assert.Equal(0, sweep.Indexed);
        Assert.Equal(1, sweep.Unchanged);
        var untouched = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(legacy.Body.ChunkId, untouched.ChunkId);
        Assert.Null(untouched.Position.Sheet);
        Assert.False(untouched.IsPreviousIndexedVersion);
    }

    [Fact]
    public async Task Stale_txt_csv_repair_abstains_if_an_independent_writer_replaces_its_witness()
    {
        var legacy = await StageLegacyTxtCsvMove();
        _index.InitialHashReadForTests = _ => UpdateLegacyTxtCsvHeader("File: competing.txt");
        var sweep = await Index(new IndexControl());
        Assert.Equal(1, sweep.Failed);
        Assert.Equal(0, sweep.Indexed);
        var kept = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(legacy.Body.ChunkId, kept.ChunkId);
        Assert.Equal(legacy.Body.Text, kept.Text);
        Assert.Null(kept.Position.Sheet);
        Assert.True(kept.IsPreviousIndexedVersion);
        Assert.Equal("File: competing.txt", ReadDelimitedSyntheticHeader());
    }

    [Fact]
    public async Task Stale_txt_csv_repair_rehashes_held_bytes_and_keeps_old_projection_on_mismatch()
    {
        var legacy = await StageLegacyTxtCsvMove();
        DateTime oldTime = File.GetLastWriteTimeUtc(legacy.Path);
        _index.InitialHashReadForTests = _ =>
        {
            File.WriteAllText(legacy.Path, CalibrationTable.Replace(",42", ",99"));
            File.SetLastWriteTimeUtc(legacy.Path, oldTime);
        };
        var sweep = await Index(new IndexControl());
        Assert.Equal(1, sweep.Failed);
        Assert.Equal(0, sweep.Indexed);
        var kept = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(legacy.Body.ChunkId, kept.ChunkId);
        Assert.Contains(",42", kept.Text);
        Assert.True(kept.IsPreviousIndexedVersion);
        Assert.Null(kept.Position.Sheet);
    }

    [Fact]
    public async Task Cancellation_cannot_publish_or_discard_a_warm_txt_csv_replacement()
    {
        var legacy = await StageLegacyTxtCsvMove();
        using var cts = new CancellationTokenSource();
        _index.InitialHashReadForTests = _ => cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Index(new IndexControl(), cts.Token));
        var kept = Assert.Single(_index.ScanChunks(["s1"], 10));
        Assert.Equal(legacy.Body.ChunkId, kept.ChunkId);
        Assert.False(kept.IsPreviousIndexedVersion);
        Assert.Equal("File: legacy.txt", ReadDelimitedSyntheticHeader());
    }

    [Fact]
    public async Task Unsupported_warm_txt_csv_repair_leaves_prior_data_with_no_false_new_position()
    {
        var legacy = await StageLegacyTxtCsvMove();
        using var limited = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"), new KnowledgeIndexOptions
        {
            Limits = ExtractionLimits.Default with { MaxStructuredFileBytes = 4 },
            EmbedChunks = false
        });
        var sweep = await limited.IndexFolderAsync("s1", _docs);
        Assert.Equal(1, sweep.Failed);
        Assert.Equal(0, sweep.Indexed);
        var kept = Assert.Single(limited.ScanChunks(["s1"], 10));
        Assert.Equal(legacy.Body.ChunkId, kept.ChunkId);
        Assert.True(kept.IsPreviousIndexedVersion);
        Assert.Null(kept.Position.Sheet);
    }

    [Fact]
    public async Task Refused_warm_txt_csv_row_cannot_authorize_a_same_digest_table_copy()
    {
        var legacy = await StageLegacyTxtCsvMove();
        W("copy.csv", CalibrationTable);
        _index.ReadEntryAttributes = path => path == legacy.Path
            ? throw new UnauthorizedAccessException() : File.GetAttributes(path);
        var scan = await Index();
        Assert.Equal(0, scan.Duplicates);
        Assert.Equal(1, scan.Indexed);
        var after = _index.ScanChunks(["s1"], 10).ToDictionary(hit => hit.FileName);
        Assert.Equal(legacy.Body.ChunkId, after["legacy.csv"].ChunkId);
        Assert.True(after["legacy.csv"].IsPreviousIndexedVersion);
        Assert.Equal("copy.csv", after["copy.csv"].Position.Sheet);
    }

    private async Task<(string Path, KnowledgeHit Body, long FileId)> StageLegacyTxtCsvMove()
    {
        string txt = W("legacy.txt", CalibrationTable);
        await Index();
        var body = Assert.Single(_index.ScanChunks(["s1"], 10), hit => hit.FileName == "legacy.txt");
        long fileId = Assert.Single(_index.FindFiles("legacy.txt", ["s1"])).Id;
        string csv = Path.Combine(_docs, "legacy.csv");
        File.Move(txt, csv);
        using var db = OpenDelimitedFixtureDatabase();
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE kn_files SET path=$path,name='legacy.csv' WHERE source_id='s1' AND path=$old;";
        update.Parameters.AddWithValue("$path", csv);
        update.Parameters.AddWithValue("$old", txt);
        Assert.Equal(1, update.ExecuteNonQuery());
        return (csv, body, fileId);
    }

    private void UpdateLegacyTxtCsvHeader(string label)
    {
        using var db = OpenDelimitedFixtureDatabase();
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE kn_chunks SET text=$label WHERE ord=0 AND file_id=(SELECT id FROM kn_files WHERE name='legacy.csv');";
        update.Parameters.AddWithValue("$label", label);
        Assert.Equal(1, update.ExecuteNonQuery());
    }

    private Microsoft.Data.Sqlite.SqliteConnection OpenDelimitedFixtureDatabase()
    {
        var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(_root, "knowledge.db") + ";Pooling=False");
        db.Open();
        return db;
    }

    private long CountDelimitedHeaderFts(string name)
    {
        using var db = OpenDelimitedFixtureDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM kn_fts f JOIN kn_chunks k ON k.id=f.rowid WHERE kn_fts MATCH $name AND k.ord=0;";
        cmd.Parameters.AddWithValue("$name", "\"" + name + "\"");
        return Assert.IsType<long>(cmd.ExecuteScalar());
    }

    private string ReadDelimitedSyntheticHeader()
    {
        using var db = OpenDelimitedFixtureDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT text FROM kn_chunks WHERE ord=0;";
        return Assert.IsType<string>(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Exact_identifier_beats_fuzzy_words_and_partial_identifiers_are_found()
    {
        W("params.txt", "Parameter ABC_1234 sets the idle speed.\nParameter ABC_9999 sets the limit.");
        W("prose.txt", "A calibration procedure for ABC systems with idle behaviour explained at length.");
        await Index();

        IReadOnlyList<KnowledgeHit> exact = _index.Search("Trova il parametro esatto ABC_1234");
        Assert.NotEmpty(exact);
        Assert.All(exact, h => Assert.Contains("ABC_1234", h.Text));
        Assert.Equal("exact", exact[0].Match);

        IReadOnlyList<KnowledgeHit> partial = _index.Search("ABC_12", KnowledgeSearchMode.Exact);
        Assert.Contains(partial, h => h.Text.Contains("ABC_1234"));
        Assert.DoesNotContain(partial, h => h.Text.Contains("ABC_9999") && !h.Text.Contains("ABC_1234"));
    }

    [Theory]
    [InlineData("Where is parameter ABC_1234?", "ABC_1234")]
    [InlineData("DTC P0420 meaning", "P0420")]
    [InlineData("address 0x7E0 request", "0x7E0")]
    [InlineData("find \"idle speed\" quickly", "idle speed")]
    public void Router_extracts_identifiers_and_quoted_phrases(string query, string expected) =>
        Assert.Contains(expected, KnowledgeIndex.ExactTerms(query));

    [Fact]
    public void Plain_questions_have_no_exact_terms() =>
        Assert.Empty(KnowledgeIndex.ExactTerms("how do I calibrate the controller"));

    [Fact]
    public async Task Lexical_search_works_without_any_model_and_file_names_are_searchable()
    {
        W("procedure.txt", "The MFC calibration procedure for the Daily vehicle.");
        File.WriteAllBytes(Path.Combine(_docs, "diagram-Wiring_X77.bin"), new byte[] { 0, 1, 2, 0, 3 });
        await Index();

        Assert.Equal("procedure.txt", _index.Search("calibration procedure vehicle")[0].FileName);
        Assert.Contains(_index.Search("Wiring_X77"), h => h.FileName == "diagram-Wiring_X77.bin");
    }

    [Fact]
    public async Task Corporate_selected_source_scopes_FTS_before_topK_even_with_thousands_of_other_matches()
    {
        // The old query applied source scope AFTER the global LIMIT.
        // A large unselected corpus could suppress an exact result in source B.
        for (int i = 0; i < 80; i++)
            W("unselected-" + i + ".txt",
                "DID_AB45 diagnostic identifier found in unrelated source A, item " + i);
        await _index.IndexFolderAsync("source-A", _docs);
        string selectedFolder = Path.Combine(_root, "chosen");
        Directory.CreateDirectory(selectedFolder);
        File.WriteAllText(Path.Combine(selectedFolder, "approved-spec.txt"),
            "DID_AB45: selected ECU response is a 2-byte positive confirmation.");
        await _index.IndexFolderAsync("source-B", selectedFolder);

        IReadOnlyList<KnowledgeHit> exact = _index.Search("DID_AB45",
            KnowledgeSearchMode.Exact, 1, new[] { "source-B" });
        KnowledgeHit selected = Assert.Single(exact);
        Assert.Equal("approved-spec.txt", selected.FileName);
        Assert.Contains("2-byte", selected.Text);

        IReadOnlyList<KnowledgeHit> lexical = _index.Search("DID_AB45",
            KnowledgeSearchMode.Lexical, 1, new[] { "source-B" });
        Assert.All(lexical, h => Assert.Equal("approved-spec.txt", h.FileName));
        Assert.Empty(_index.Search("DID_AB45", KnowledgeSearchMode.Exact,
            5, Array.Empty<string>()));
    }

    [Fact]
    public void Bundled_sqlite_supports_parameterized_json_table_scopes()
    {
        // The knowledge filter uses a single bound JSON array rather than
        // >900 SQL parameters. Explicitly gate the required bundled feature.
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM json_each($sourceIds)";
        query.Parameters.AddWithValue("$sourceIds", "[\"s1\",\"s2\",\"s3\"]");
        Assert.Equal(3L, (long)query.ExecuteScalar()!);
    }

    [Fact]
    public async Task Corporate_scope_with_more_than_1200_folders_finds_only_approved_evidence()
    {
        // Only one folder needs a document; the other IDs model a large
        // registry. The old >900-parameter guard made ALL-folder mode fail.
        string finance = Path.Combine(_root, "finance");
        Directory.CreateDirectory(finance);
        File.WriteAllText(Path.Combine(finance, "invoice.md"),
            "Invoice INV_2026_884 totals EUR 420.00 and is payable on 30 November 2026.");
        const string approved = "finance/quoted\\path,\"東京\"";
        await _index.IndexFolderAsync(approved, finance);

        string[] unrelated = Enumerable.Range(0, 1250)
            .Select(i => "no-evidence-" + i).ToArray();
        string[] selected = unrelated.Append(approved).ToArray();

        Assert.True(_index.HasAnyIndexedChunks(selected));
        Assert.False(_index.HasAnyIndexedChunks(unrelated));
        Assert.False(_index.HasAnyIndexedChunks(Array.Empty<string>()));

        IReadOnlyList<KnowledgeHit> exact = _index.Search("INV_2026_884",
            KnowledgeSearchMode.Exact, 5, selected);
        Assert.Single(exact);
        Assert.Contains("EUR 420.00", exact[0].Text);

        IReadOnlyList<KnowledgeHit> lexical = _index.Search("invoice payable",
            KnowledgeSearchMode.Lexical, 5, selected);
        Assert.Contains(lexical, h => h.FileName == "invoice.md");

        Assert.Empty(_index.Search("INV_2026_884",
            KnowledgeSearchMode.Exact, 5, unrelated));
        Assert.Empty(_index.Search("invoice payable",
            KnowledgeSearchMode.Lexical, 5, unrelated));
    }

    [Fact]
    public async Task Multi_invoice_search_reserves_a_result_for_a_rare_second_code()
    {
        for (int i = 0; i < 18; i++)
            W("frequent-" + i + ".txt",
                "Invoice INV_2026_884 is due in November. Reminder #" + i + ".");
        W("rare.txt", "Invoice INV_2026_885 was paid in December and has zero balance.");
        await Index();

        // The exact router must not fill all three results with a frequent
        // identifier and then tell Document Chat the rare one is missing.
        var hits = _index.Search("Compare INV_2026_884 and INV_2026_885",
            KnowledgeSearchMode.Auto, 3);
        Assert.Contains(hits, h => h.Text.Contains("INV_2026_884"));
        Assert.Contains(hits, h => h.Text.Contains("INV_2026_885"));
        Assert.Equal(3, hits.Count);
    }

    [Fact]
    public async Task Positions_survive_into_citations()
    {
        W("long.txt", new string('x', 2000) + " NEEDLE_77 " + new string('y', 500));
        await Index();

        KnowledgeHit hit = _index.Search("NEEDLE_77")[0];

        Assert.Contains("long.txt", hit.Citation);
        Assert.True(hit.Position.CharOffset > 0);
    }

    [Fact]
    public async Task Excluded_folders_lock_files_and_hidden_files_are_skipped()
    {
        W("keep.txt", "keep me");
        W(".git/config.txt", "git internals");
        W("node_modules/x.txt", "dependency");
        W("~$lock.txt", "office lock");

        IndexProgress p = await Index();

        Assert.Equal(1, p.Indexed);
        Assert.Empty(_index.Search("dependency", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public async Task Corrupt_and_unreadable_files_are_listed_without_content()
    {
        File.WriteAllText(Path.Combine(_docs, "bad.docx"), "TOPSECRET-not-a-zip");
        W("fine.txt", "fine");

        IndexProgress p = await Index();

        Assert.Equal(1, p.Failed);
        IndexFileProblem problem = Assert.Single(_index.Problems("s1"), x => x.Kind == "failed");
        Assert.Equal("bad.docx", problem.RelativePath);
        Assert.DoesNotContain("TOPSECRET", problem.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_ordinary_replacement_keeps_verified_projection_until_repair_or_confirmed_deletion(bool delete)
    {
        const string oldMarker = "previousprojection";
        const string newMarker = "recoveredprojection";
        string file = Path.Combine(_docs, "work.docx");
        void WriteWord(string marker)
        {
            using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                file, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
            doc.AddMainDocumentPart().Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new DocumentFormat.OpenXml.Wordprocessing.Body(new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                    new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text(marker)))));
        }

        WriteWord(oldMarker);
        byte[] originalBytes = File.ReadAllBytes(file);
        DateTime originalTimestamp = File.GetLastWriteTimeUtc(file);
        Assert.Equal(1, (await Index()).Indexed);
        var original = Assert.Single(_index.FindFiles("work.docx", ["s1"]));
        var originalHit = Assert.Single(_index.Search(oldMarker, KnowledgeSearchMode.Exact));
        Assert.False(originalHit.IsPreviousIndexedVersion);
        File.WriteAllText(file, "not a Word package, private marker");
        var replacementTime = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, replacementTime);

        Assert.Equal(1, (await Index()).Failed);
        var problem = Assert.Single(_index.Problems("s1"));
        Assert.Equal("failed", problem.Kind);
        Assert.Contains("last successful version", problem.Reason);
        Assert.DoesNotContain("private marker", problem.Reason);
        using var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        var retained = Assert.Single(reopened.Search(oldMarker, KnowledgeSearchMode.Exact));
        Assert.True(retained.IsPreviousIndexedVersion);
        Assert.True(Assert.Single(reopened.ScanChunks(["s1"], 10)).IsPreviousIndexedVersion);
        Assert.Equal(originalHit.Citation, retained.Citation);
        Assert.Equal(originalHit.ChunkId, retained.ChunkId);
        Assert.Equal(original.Hash, Assert.Single(reopened.FindFiles("work.docx", ["s1"])).Hash);
        Assert.Equal(1, (await Index()).Failed);
        Assert.Single(_index.Problems("s1"));

        if (delete)
        {
            File.Delete(file);
            Assert.Equal(1, (await Index()).Removed);
            Assert.Empty(_index.FindFiles("work.docx", ["s1"]));
        }
        else
        {
            // Returning to exactly the stored size and timestamp must not bypass SHA-256.
            File.WriteAllBytes(file, originalBytes);
            File.SetLastWriteTimeUtc(file, originalTimestamp);
            int hashReads = 0;
            _index.InitialHashReadForTests = _ => hashReads++;
            try { Assert.Equal(1, (await Index(new IndexControl())).Unchanged); }
            finally { _index.InitialHashReadForTests = null; }
            Assert.True(hashReads > 0);
            var restored = Assert.Single(_index.Search(oldMarker, KnowledgeSearchMode.Exact));
            Assert.Equal(retained.ChunkId, restored.ChunkId);
            Assert.False(restored.IsPreviousIndexedVersion);

            File.WriteAllText(file, "not a Word package again");
            File.SetLastWriteTimeUtc(file, replacementTime);
            Assert.Equal(1, (await Index()).Failed);
            Assert.True(Assert.Single(_index.Search(oldMarker, KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);

            WriteWord(newMarker);
            File.SetLastWriteTimeUtc(file, replacementTime);
            Assert.Equal(1, (await Index()).Indexed);
            Assert.False(Assert.Single(_index.Search(newMarker, KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
            Assert.NotEqual(original.Hash, Assert.Single(_index.FindFiles("work.docx", ["s1"])).Hash);
        }
        Assert.Empty(_index.Search(oldMarker, KnowledgeSearchMode.Exact));
        Assert.Empty(_index.Problems("s1"));
    }

    [Fact]
    public async Task Previous_version_flag_migrates_a_legacy_index_without_inventing_old_content()
    {
        const string marker = "legacymigrationtoken";
        string database = Path.Combine(_root, "legacy-knowledge.db");
        W("legacy.txt", marker);
        using (var first = new KnowledgeIndex(database))
            Assert.Equal(1, (await first.IndexFolderAsync("legacy", _docs)).Indexed);

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + database))
        {
            connection.Open();
            using var erase = connection.CreateCommand();
            erase.CommandText = "ALTER TABLE kn_files DROP COLUMN previous_indexed_version;";
            erase.ExecuteNonQuery();
        }

        using var reopened = new KnowledgeIndex(database);
        Assert.False(Assert.Single(reopened.Search(marker, KnowledgeSearchMode.Exact)).IsPreviousIndexedVersion);
    }

    [Fact]
    public async Task Cancellation_stops_the_job_and_a_rerun_completes_it()
    {
        for (int i = 0; i < 20; i++) W($"f{i}.txt", "content " + i);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Index(null, cts.Token));

        IndexProgress done = await Index();
        Assert.Equal(20, done.Indexed);
    }

    [Fact]
    public async Task Pause_blocks_progress_until_resume()
    {
        W("p.txt", "paused file");
        var control = new IndexControl();
        control.Pause();
        Task<IndexProgress> job = Index(control);
        await Task.Delay(300);
        Assert.False(job.IsCompleted);
        control.Resume();
        Assert.Equal(1, (await job).Indexed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initial_hash_stops_reading_between_chunks_without_publishing_a_partial_replacement(bool manual)
    {
        string path = W("manual.txt", "stable old corpus marker alphapersist");
        Assert.Equal(1, (await Index()).Indexed);
        W("manual.txt", "replacement marker omegaunique " + new string(' ', 150_000));
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        int gaming = 0, observed = 0;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new IndexControl(() => Volatile.Read(ref gaming) != 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        _index.InitialHashReadForTests = bytes =>
        {
            if (Interlocked.Increment(ref observed) == 1)
            {
                Assert.InRange(bytes, 1, 64 * 1024);
                if (manual) control.Pause();
                else Volatile.Write(ref gaming, 1);
            }
        };
        Task<IndexProgress> working = _index.IndexFolderAsync("s1", _docs,
            new InlineProgressForHash(p => { if (p.State == "paused") paused.TrySetResult(); }), control, stop.Token);
        try
        {
            await paused.Task.WaitAsync(deadline.Token);
            Assert.Equal(1, Volatile.Read(ref observed));
            Assert.False(working.IsCompleted);
            Assert.Single(_index.Search("alphapersist", KnowledgeSearchMode.Exact));
            Assert.Empty(_index.Search("omegaunique", KnowledgeSearchMode.Exact));
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => working);
            _index.InitialHashReadForTests = null;
        }

        Volatile.Write(ref gaming, 0);
        control.Resume();
        Assert.Equal(1, (await Index(control, deadline.Token)).Indexed);
        Assert.Empty(_index.Search("alphapersist", KnowledgeSearchMode.Exact));
        Assert.Single(_index.Search("omegaunique", KnowledgeSearchMode.Exact));
        Assert.Equal(digest, Assert.Single(_index.FindFiles("manual.txt", ["s1"])).Hash);
    }

    private sealed class InlineProgressForHash(Action<IndexProgress> callback) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => callback(value);
    }

    [Fact]
    public async Task Removing_a_source_deletes_only_the_index_never_the_documents()
    {
        string f = W("keep.txt", "stays on disk");
        await Index();

        _index.RemoveSource("s1");

        Assert.True(File.Exists(f));
        Assert.Equal((0, 0), _index.Stats("s1"));
        Assert.Empty(_index.Search("stays", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public async Task Existing_data_is_preserved_when_the_index_is_reopened()
    {
        W("persist.txt", "persistent knowledge");
        await Index();
        using var reopened = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"));
        Assert.Single(reopened.Search("persistent knowledge", KnowledgeSearchMode.Lexical));
    }

    [Fact]
    public async Task Missing_folder_fails_clearly()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _index.IndexFolderAsync("s1", Path.Combine(_root, "nope")));
    }

    /// <summary>Tiny deterministic embedder: one dimension per concept word.</summary>
    private sealed class ConceptEmbedder : IRetrievalEmbeddingProvider
    {
        private static readonly string[] Concepts = { "pallet", "badge", "laptop", "invoice" };
        public RetrievalEmbeddingIdentity Identity { get; } = new("test", "concepts", "1", 4, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.5f;
        public float[]? TryEmbed(string text)
        {
            var v = Concepts.Select(c => text.Contains(c, StringComparison.OrdinalIgnoreCase) ? 1f : 0f).ToArray();
            float n = MathF.Sqrt(v.Sum(x => x * x));
            return n == 0 ? v : v.Select(x => x / n).ToArray();
        }
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) => texts.Select(TryEmbed).ToList();
    }

    [Fact]
    public async Task Default_index_factory_wires_the_embedder_so_semantic_search_finds_chunks()
    {
        // Regression: KnowledgeJobService built its index without an embedder, so Semantic search silently returned nothing.
        W("a.txt", "Stock on each pallet is rotated every two weeks.");
        W("b.txt", "Weather was pleasant during the picnic.");
        using KnowledgeIndex wired = KnowledgeJobService.CreateIndex(Path.Combine(_root, "wired.db"), new ConceptEmbedder());
        await wired.IndexFolderAsync("s1", _docs, null, null, default);
        IReadOnlyList<KnowledgeHit> hits = wired.Search("where are pallets kept", KnowledgeSearchMode.Semantic, 5, null);
        Assert.Contains(hits, h => h.FileName == "a.txt");
        Assert.DoesNotContain(hits, h => h.FileName == "b.txt");
        using KnowledgeIndex plain = KnowledgeJobService.CreateIndex(Path.Combine(_root, "plain.db"), null);
        await plain.IndexFolderAsync("s1", _docs, null, null, default);
        Assert.Empty(plain.Search("where are pallets kept", KnowledgeSearchMode.Semantic, 5, null));
    }
}
