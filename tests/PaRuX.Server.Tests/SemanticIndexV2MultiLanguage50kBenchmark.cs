using System.Diagnostics;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.ContextGraph;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>
/// BIC-10 opt-in benchmark: a deterministic 50,000-file synthetic repository (C#, Python, TypeScript, Go,
/// Java in equal parts). PARUX_BENCH_50K=1 keeps that baseline; PARUX_BENCH_50K_JS=1 runs
/// a separately named cohort that includes JavaScript AST plants. PARUX_BENCH_50K_TS=1
/// runs the same six-language corpus with the actual opt-in TypeScript syntax worker.
/// PARUX_BENCH_50K_MIXED_AST=1 enables both explicit TypeScript and Python fixture pipes.
/// The default suite skips these resource-intensive measurements.
/// The same post-churn bytes are then independently rebuilt in a fresh store, sequentially.
/// Timings (including this fresh-state oracle), ranked results and graph parity are synthetic
/// evidence only. A fresh SQLite store is not a cold OS cache or a speed claim.
/// </summary>
[Trait("Category", "Benchmark")]
[Trait("Benchmark", "SemanticIndex50k")]
public sealed class SemanticIndexV2MultiLanguage50kBenchmark
{
    private const int FileCount = 50_000;
    private const int PlantedCount = 25;
    private const int TopK = 5;
    private const int FoldersPerLanguage = 200;
    private static readonly string[] Extensions = { ".cs", ".py", ".ts", ".go", ".java" };
    private static readonly string[] ExtensionsWithJavaScript = [.. Extensions, ".js"];

    private readonly ITestOutputHelper _output;

    public SemanticIndexV2MultiLanguage50kBenchmark(ITestOutputHelper output) => _output = output;

    [BenchmarkOptInFact("PARUX_BENCH_50K")]
    public void Fifty_thousand_file_multi_language_repository_index_sync_and_retrieval_numbers()
        => RunCohort(Extensions, "legacy-mixed-v5");

    [BenchmarkOptInFact("PARUX_BENCH_50K_JS")]
    public void Fifty_thousand_file_mixed_JavaScript_AST_index_sync_and_retrieval_numbers()
        => RunCohort(ExtensionsWithJavaScript, "js-ast-mixed-v5");

    [BenchmarkOptInFact("PARUX_BENCH_50K_TS")]
    public void Fifty_thousand_file_mixed_TypeScript_AST_index_sync_and_retrieval_numbers()
        => RunCohort(ExtensionsWithJavaScript, "ts-js-ast-mixed-v5", useTypeScript: true);

    [BenchmarkOptInFact("PARUX_BENCH_50K_MIXED_AST")]
    public void Fifty_thousand_file_mixed_Python_and_TypeScript_AST_index_sync_and_retrieval_numbers()
        => RunCohort(ExtensionsWithJavaScript, "py-ts-js-ast-mixed-v5", useTypeScript: true, usePython: true);

    private void RunCohort(string[] extensions, string cohort, bool useTypeScript = false, bool usePython = false)
    {
        string suffix = Guid.NewGuid().ToString("N");
        string stateDir = Path.Combine(Path.GetTempPath(), "parux-bench50k-state-" + suffix);
        string repoDir = Path.Combine(Path.GetTempPath(), "parux-bench50k-repo-" + suffix);
        string coldDir = Path.Combine(Path.GetTempPath(), "parux-bench50k-cold-" + suffix);
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(repoDir);
        try
        {
            var planted = new Dictionary<string, string>(StringComparer.Ordinal); // symbol -> relative file
            int edits = FileCount / 100; // 1% churn: edits, plus a few adds/removes
            var symbolProbes = SemanticIndexBenchmarkChurn.SymbolProbes(edits, extensions.Length,
                index => RelativePath(index, extensions));
            var changedProbeIndexes = symbolProbes.Select(probe => probe.Index).ToHashSet();
            var importProbes = SemanticIndexBenchmarkChurn.ImportProbes(symbolProbes, FileCount, edits,
                extensions.Length * FoldersPerLanguage, index => RelativePath(index, extensions));
            Assert.Equal(extensions.Contains(".js", StringComparer.Ordinal) ? 3 : 2, importProbes.Count);
            string symbolDatabase = Path.Combine(stateDir, "context-graph.db");
            string repoKey = Assert.IsType<string>(SavedRepoSymbolSearchPolicy.RepositoryKey(repoDir));
            string scopeTag = SavedRepoSymbolSearchPolicy.ScopeTag(repoKey);
            void AssertSymbolRefresh(bool edited)
            {
                foreach (var probe in symbolProbes)
                    Assert.True(SemanticIndexBenchmarkChurn.MatchesSymbolProbe(probe, scopeTag, edited,
                        name => SavedRepoSymbolReader.Read(symbolDatabase, repoKey, name, CancellationToken.None,
                            probe.RelativePath, filterFile: true)), "Exact saved symbol churn did not converge.");
            }
            var removedFiles = Enumerable.Range(0, 50).Select(offset => FileCount - 1 - offset * 3)
                .Select(index => SemanticIndexBenchmarkChurn.MembershipProbe(index, RelativePath(index, extensions))).ToArray();
            var addedFiles = Enumerable.Range(0, 50)
                .Select(offset => SemanticIndexBenchmarkChurn.MembershipProbe(FileCount + offset,
                    "added/Added" + offset.ToString("D4") + extensions[offset % extensions.Length])).ToArray();
            var singleEditFile = SemanticIndexBenchmarkChurn.MembershipProbe(0, RelativePath(0, extensions));
            var singleEdit = new SemanticIndexBenchmarkChurn.SymbolProbe(singleEditFile.Index, singleEditFile.RelativePath,
                singleEditFile.Name, "Alt" + singleEditFile.Name[3..], singleEditFile.Line);
            var untouched = Enumerable.Range(1, extensions.Length * 2)
                .Where(index => !SemanticIndexBenchmarkChurn.Includes(index, edits))
                .Select(index => SemanticIndexBenchmarkChurn.MembershipProbe(index, RelativePath(index, extensions)))
                .GroupBy(probe => Path.GetExtension(probe.RelativePath), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var stableProbes = extensions.Select(ext => untouched[ext]).ToArray();
            Assert.Equal(".cs", Path.GetExtension(singleEdit.RelativePath)); // No extra parser-worker invocation.
            Assert.DoesNotContain(singleEdit.Index, removedFiles.Select(probe => probe.Index));
            Assert.Null(PlantedSymbolFor(singleEdit.Index));
            Assert.All(stableProbes, probe => Assert.DoesNotContain(probe.Index, removedFiles.Select(item => item.Index)));

            void AssertFileMembership(bool edited)
            {
                foreach (var probe in removedFiles.Concat(addedFiles))
                {
                    bool expectedIndexed = probe.Index >= FileCount ? edited : !edited;
                    var receipt = SavedRepoSymbolReader.Read(symbolDatabase, repoKey, probe.Name,
                        CancellationToken.None, probe.RelativePath, filterFile: true);
                    Assert.True(SemanticIndexBenchmarkChurn.MatchesFileMembership(probe, scopeTag, expectedIndexed, receipt),
                        $"Saved membership of the synthetic file {probe.RelativePath} did not converge.");
                }
            }
            Stopwatch generation = Stopwatch.StartNew();
            for (int index = 0; index < FileCount; index++)
            {
                string? symbol = PlantedSymbolFor(index);
                string relative = RelativePath(index, extensions);
                WriteFile(repoDir, relative, index, version: 1, symbol, normalizedPythonPlant: usePython,
                    importLine: importProbes.GetValueOrDefault(index)?.Line(edited: false));
                if (index == singleEdit.Index || SemanticIndexBenchmarkChurn.Includes(index, edits))
                    SemanticIndexBenchmarkChurn.RecordInitialEpoch(Path.Combine(repoDir, relative));
                if (symbol != null) planted[symbol] = relative.Replace('\\', '/');
            }
            generation.Stop();
            Assert.Equal(PlantedCount, planted.Count);

            var graph = new ContextGraphStore(stateDir);
            var service = new SemanticIndexV2Service(stateDir, new RepoIndexService(graph));
            void AssertImportRefresh(bool edited)
            {
                foreach (var probe in importProbes.Values)
                    Assert.True(SemanticIndexBenchmarkChurn.MatchesImportProbe(probe, graph, repoDir, symbolDatabase, edited),
                        $"Exact saved import churn did not converge for {probe.Source.RelativePath}.");
            }
            int workerStarts = 0, pythonWorkerStarts = 0;
            if (useTypeScript)
                service.TypeScriptSourceForTests = _ =>
                {
                    workerStarts++;
                    return SemanticIndexTypeScriptProjectionTests.OpenVerifiedLocalPipe();
                };
            if (usePython)
                service.PythonSourceForTests = _ =>
                {
                    pythonWorkerStarts++;
                    return SemanticIndexPythonProjectionTests.OpenVerifiedLocalPipe();
                };
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "bench", RepositoryRoot = repoDir });

            ForceCollect();
            long managedBefore = GC.GetTotalMemory(true);
            Stopwatch clock = Stopwatch.StartNew();
            SemanticRepositorySyncResult initial = service.Sync(new SemanticIndexSyncRequest
            {
                Aliases = new List<string> { "bench" }
            }).Repositories.Single();
            clock.Stop();
            long initialMs = clock.ElapsedMilliseconds;
            long managedAfterInitial = GC.GetTotalMemory(false);
            long managedRetainedInitial = GC.GetTotalMemory(true);
            Assert.True(initial.FullRebuild);
            Assert.Equal(FileCount, initial.IndexedFiles);
            AssertSymbolRefresh(edited: false);
            AssertFileMembership(edited: false);
            AssertImportRefresh(edited: false);
            var initialStable = stableProbes.Select(probe => SemanticIndexBenchmarkChurn.CaptureStableIdentity(
                stateDir, graph, repoDir, probe, CancellationToken.None)).ToArray();
            void AssertStableIdentities() => Assert.Equal(initialStable, stableProbes.Select(probe =>
                SemanticIndexBenchmarkChurn.CaptureStableIdentity(stateDir, graph, repoDir, probe, CancellationToken.None)));

            for (int edit = 1; edit <= edits; edit++)
            {
                int index = SemanticIndexBenchmarkChurn.CorpusIndex(edit);
                string relative = RelativePath(index, extensions);
                SemanticIndexBenchmarkChurn.RewritePreservingLength(Path.Combine(repoDir, relative),
                    () => WriteFile(repoDir, relative, index, version: 2,
                        PlantedSymbolFor(index), normalizedPythonPlant: usePython,
                        renameChurnType: changedProbeIndexes.Contains(index),
                        importLine: importProbes.GetValueOrDefault(index)?.Line(edited: true)));
            }
            foreach (var probe in removedFiles)
                File.Delete(Path.Combine(repoDir, probe.RelativePath));
            foreach (var probe in addedFiles)
                WriteFile(repoDir, probe.RelativePath, probe.Index, 1, null);

            clock.Restart();
            SemanticRepositorySyncResult incremental = service.Sync(new SemanticIndexSyncRequest
            {
                Aliases = new List<string> { "bench" }
            }).Repositories.Single();
            clock.Stop();
            long incrementalMs = clock.ElapsedMilliseconds;
            long managedRetainedIncremental = GC.GetTotalMemory(true);
            Assert.False(incremental.FullRebuild);
            Assert.Equal(edits, incremental.ChangedFiles);
            Assert.Equal(50, incremental.AddedFiles);
            Assert.Equal(50, incremental.RemovedFiles);
            AssertSymbolRefresh(edited: true);
            AssertFileMembership(edited: true);
            AssertImportRefresh(edited: true);
            AssertStableIdentities();

            clock.Restart();
            SemanticRepositorySyncResult noop = service.Sync(new SemanticIndexSyncRequest
            {
                Aliases = new List<string> { "bench" }
            }).Repositories.Single();
            clock.Stop();
            long noopMs = clock.ElapsedMilliseconds;
            Assert.False(noop.FullRebuild);
            Assert.Equal(0, noop.AddedFiles);
            Assert.Equal(0, noop.RemovedFiles);
            Assert.Equal(0, noop.ChangedFiles);
            AssertSymbolRefresh(edited: true);
            AssertFileMembership(edited: true);
            AssertImportRefresh(edited: true);

            AssertStableIdentities();

            TimeSpan oneEditElapsed = SemanticIndexBenchmarkChurn.MeasureSingleEdit(singleEdit, scopeTag, repoDir,
                name => SavedRepoSymbolReader.Read(symbolDatabase, repoKey, name, CancellationToken.None,
                    singleEdit.RelativePath, filterFile: true),
                () => WriteFile(repoDir, singleEdit.RelativePath, singleEdit.Index, 2, null, renameChurnType: true),
                () => service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "bench" } }).Repositories.Single(),
                FileCount, CancellationToken.None);
            AssertStableIdentities();
            AssertSymbolRefresh(edited: true);
            AssertFileMembership(edited: true);
            AssertImportRefresh(edited: true);

            int hitsAtK = 0, hitsAt1 = 0;
            var rankedIncremental = new Dictionary<string, SemanticIndexSearchResponse>(StringComparer.Ordinal);
            Stopwatch search = Stopwatch.StartNew();
            foreach ((string symbol, string file) in planted)
            {
                SemanticIndexSearchResponse response = service.Search(new SemanticIndexSearchRequest
                {
                    Query = symbol,
                    Aliases = new List<string> { "bench" },
                    MaxFiles = TopK,
                    MaxSymbols = TopK
                });
                rankedIncremental.Add(symbol, response);
                var hits = SemanticIndexBenchmarkRetrieval.Score(response, "bench", file, symbol, TopK);
                if (hits.AtK) hitsAtK++;
                if (hits.At1) hitsAt1++;
            }
            search.Stop();

            // The JS plants use escaped identifier spelling inside the class.
            // Verify their real persisted symbol projection independently of ranking.
            if (extensions.Contains(".js", StringComparer.Ordinal))
            {
                var javaScriptPlants = planted.Where(item => item.Value.EndsWith(".js", StringComparison.Ordinal)).ToArray();
                Assert.Equal(4, javaScriptPlants.Length);
                foreach ((string name, string file) in javaScriptPlants)
                    Assert.Contains(graph.ListEntitiesBySource("symbol", RepoIndexService.RepoScope(repoDir) + file), symbol => symbol.Name == name);
                _output.WriteLine($"BENCH50K verifiedJavaScriptPlants={javaScriptPlants.Length}");
            }

            if (useTypeScript)
            {
                var typeScriptPlants = planted.Where(item => item.Value.EndsWith(".ts", StringComparison.Ordinal)).ToArray();
                Assert.Equal(4, typeScriptPlants.Length);
                foreach ((string name, string file) in typeScriptPlants)
                    Assert.Contains(graph.ListEntitiesBySource("symbol", RepoIndexService.RepoScope(repoDir) + file),
                        symbol => symbol.Name == name && symbol.MetadataJson?.Contains("typescript-6.0.3", StringComparison.Ordinal) == true);
                Assert.Equal(2, workerStarts); // Initial and changed sources only; no process on the no-op sync.
                Assert.Equal(planted.Count, hitsAtK);
                _output.WriteLine($"BENCH50K verifiedTypeScriptPlants={typeScriptPlants.Length} workerStarts={workerStarts}");
            }

            if (usePython)
            {
                var pythonPlants = planted.Where(item => item.Value.EndsWith(".py", StringComparison.Ordinal)).ToArray();
                Assert.Equal(5, pythonPlants.Length);
                foreach ((string name, string file) in pythonPlants)
                {
                    var scoped = graph.ListEntitiesBySource("symbol", RepoIndexService.RepoScope(repoDir) + file);
                    Assert.Contains(scoped, symbol => symbol.Name == name
                        && symbol.MetadataJson?.Contains("async def Mod", StringComparison.Ordinal) == true);
                    Assert.DoesNotContain(scoped, symbol => symbol.Name.StartsWith('Ｐ'));
                }
                Assert.Equal(2, pythonWorkerStarts); // Initial and changed passes, no worker for no-op.
                Assert.Equal(planted.Count, hitsAtK);
                _output.WriteLine($"BENCH50K verifiedPythonPlants={pythonPlants.Length} pythonWorkerStarts={pythonWorkerStarts}");
            }

            // Run one index at a time under the existing throttled suite's lock. The
            // original state and final source bytes are untouched; baseline storage is
            // separate, so ordering, stale rows and orphaned edges cannot hide in reuse.
            foreach (string databaseName in new[] { "context-graph.db", "semantic-index-v2.db" })
                SqlitePoolIsolation.ClearDatabasePools(Path.Combine(stateDir, databaseName));
            ForceCollect();
            Directory.CreateDirectory(coldDir);
            var cold = new SemanticIndexV2Service(coldDir, new RepoIndexService(new ContextGraphStore(coldDir)));
            int coldTypeScript = 0, coldPython = 0;
            if (useTypeScript)
                cold.TypeScriptSourceForTests = _ =>
                {
                    coldTypeScript++;
                    return SemanticIndexTypeScriptProjectionTests.OpenVerifiedLocalPipe();
                };
            if (usePython)
                cold.PythonSourceForTests = _ =>
                {
                    coldPython++;
                    return SemanticIndexPythonProjectionTests.OpenVerifiedLocalPipe();
                };
            cold.Register(new RegisterSemanticRepositoryRequest { Alias = "bench", RepositoryRoot = repoDir });
            clock.Restart();
            var fresh = cold.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "bench" } }).Repositories.Single();
            clock.Stop();
            long finalColdMs = clock.ElapsedMilliseconds;
            Assert.True(fresh.FullRebuild);
            Assert.Equal(FileCount, fresh.IndexedFiles);
            Assert.Equal(useTypeScript ? 1 : 0, coldTypeScript);
            Assert.Equal(usePython ? 1 : 0, coldPython);
            var parity = SemanticIndexBenchmarkParity.Verify(stateDir, coldDir, FileCount);
            foreach ((string symbol, var incrementalResults) in rankedIncremental)
            {
                var coldResults = cold.Search(new SemanticIndexSearchRequest
                {
                    Query = symbol,
                    Aliases = new List<string> { "bench" },
                    MaxFiles = TopK,
                    MaxSymbols = TopK
                });
                Assert.True(SemanticIndexBenchmarkParity.MatchesSearch(incrementalResults, coldResults),
                    "The final fresh index did not return the same ranked files, symbols and exact positions.");
            }
            _output.WriteLine($"BENCH50K finalColdIndexMs={finalColdMs} verifiedParityFiles={parity.ManifestFiles} verifiedParityEntities={parity.Entities} verifiedParityRelations={parity.Relations} verifiedParityTopology={parity.TopologyInputs} verifiedParitySearches={rankedIncremental.Count}");

            _output.WriteLine($"BENCH50K files={FileCount} cohort={cohort} languages={string.Join(",", extensions.Select(e => e[1..]))} generationMs={generation.ElapsedMilliseconds}");
            _output.WriteLine($"BENCH50K initialIndexMs={initialMs} indexed={initial.IndexedFiles}");
            _output.WriteLine($"BENCH50K verifiedChurnSymbols={symbolProbes.Count}");
            _output.WriteLine($"BENCH50K verifiedCrossFileImports={importProbes.Count}");
            _output.WriteLine($"BENCH50K verifiedAddedFiles={addedFiles.Length} verifiedRemovedFiles={removedFiles.Length}");
            _output.WriteLine($"BENCH50K incrementalSyncMs={incrementalMs} added={incremental.AddedFiles} removed={incremental.RemovedFiles} changed={incremental.ChangedFiles}");
            _output.WriteLine($"BENCH50K noopSyncMs={noopMs} changed={noop.ChangedFiles}");
            _output.WriteLine($"BENCH50K oneEditSyncMs={oneEditElapsed.Ticks / TimeSpan.TicksPerMillisecond} changed=1 verifiedRenamedDeclaration=1");
            _output.WriteLine($"BENCH50K verifiedStableFiles={stableProbes.Length} stableLanguages={string.Join(",", stableProbes.Select(probe => Path.GetExtension(probe.RelativePath)[1..]))}");
            _output.WriteLine($"BENCH50K precision@{TopK}={hitsAtK}/{planted.Count} precision@1={hitsAt1}/{planted.Count} searchTotalMs={search.ElapsedMilliseconds}");
            _output.WriteLine($"BENCH50K managedBytesBefore={managedBefore} afterInitialLive={managedAfterInitial} retainedAfterInitial={managedRetainedInitial} retainedAfterIncremental={managedRetainedIncremental} peakWorkingSet={Process.GetCurrentProcess().PeakWorkingSet64}");
        }
        finally
        {
            foreach (string store in new[] { stateDir, coldDir })
            {
                foreach (string databaseName in new[] { "context-graph.db", "semantic-index-v2.db" })
                {
                    try { SqlitePoolIsolation.ClearDatabasePools(Path.Combine(store, databaseName)); } catch { }
                }
                try { Directory.Delete(store, recursive: true); } catch { }
            }
            try { Directory.Delete(repoDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Generator_is_deterministic_and_covers_every_language()
    {
        Assert.Equal(RelativePath(12_345), RelativePath(12_345));
        Assert.Equal(Extensions.Length, Enumerable.Range(0, 10).Select(i => Path.GetExtension(RelativePath(i))).Distinct().Count());
        int planted = Enumerable.Range(0, FileCount).Count(i => PlantedSymbolFor(i) != null);
        Assert.Equal(PlantedCount, planted);
        Assert.Equal(PlantedSymbolFor(2_507), PlantedSymbolFor(2_507));
    }

    [Fact]
    public void JavaScript_cohort_contains_all_languages_and_projects_escaped_plant_names()
    {
        Assert.Equal(ExtensionsWithJavaScript.Length, Enumerable.Range(0, 12)
            .Select(i => Path.GetExtension(RelativePath(i, ExtensionsWithJavaScript))).Distinct().Count());
        const string plant = "PlantedFixture";
        string root = Path.Combine(Path.GetTempPath(), "parux-js-plant-" + Guid.NewGuid().ToString("N"));
        const string relative = "fixture/plant.js";
        try
        {
            WriteFile(root, relative, 5, 1, plant);
            string[] lines = File.ReadAllLines(Path.Combine(root, relative));
            Assert.Contains("\\u0050lantedFixture", string.Join('\n', lines));
            Assert.Contains(RepoIndexService.ExtractSymbols(relative, lines), row => row.Name == plant);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Mixed_AST_cohort_uses_an_explicit_Python_normalization_plant()
    {
        const string relative = "fixture/plant.py";
        const string plant = "PlantedFixture";
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-python-plant-");
        try
        {
            WriteFile(root.FullName, relative, 1, 1, plant, normalizedPythonPlant: true);
            string text = File.ReadAllText(Path.Combine(root.FullName, relative));
            Assert.Contains("async def ＰlantedFixture", text);
            Assert.DoesNotContain("def PlantedFixture", text);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Small_multi_language_repo_retrieves_planted_symbols_in_top_k()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string stateDir = Path.Combine(Path.GetTempPath(), "parux-bench-small-state-" + suffix);
        string repoDir = Path.Combine(Path.GetTempPath(), "parux-bench-small-repo-" + suffix);
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(repoDir);
        try
        {
            var planted = new Dictionary<string, string>();
            for (int index = 0; index < 200; index++)
            {
                string? symbol = index % 41 == 7 ? "PlantedNeedle" + (index / 41).ToString("D2") + "Zq" : null;
                string relative = RelativePath(index);
                WriteFile(repoDir, relative, index, 1, symbol);
                if (symbol != null) planted[symbol] = relative;
            }
            var service = new SemanticIndexV2Service(stateDir, new RepoIndexService(new ContextGraphStore(stateDir)));
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "small", RepositoryRoot = repoDir });
            service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "small" } });
            foreach ((string symbol, string file) in planted)
            {
                SemanticIndexSearchResponse response = service.Search(new SemanticIndexSearchRequest
                {
                    Query = symbol, Aliases = new List<string> { "small" }, MaxFiles = TopK, MaxSymbols = TopK
                });
                bool found = response.RelevantSymbols.Any(s => s.Replace('\\', '/').Contains(file, StringComparison.OrdinalIgnoreCase) && s.Contains(symbol, StringComparison.Ordinal));
                _output.WriteLine(symbol + " expect " + file + " foundInTopK=" + found);
                if (!file.EndsWith(".ts", StringComparison.Ordinal)) Assert.True(found, "planted symbol not retrieved: " + symbol + " in " + file);
            }
        }
        finally
        {
            foreach (string databaseName in new[] { "context-graph.db", "semantic-index-v2.db" })
            {
                try { SqlitePoolIsolation.ClearDatabasePools(Path.Combine(stateDir, databaseName)); } catch { }
            }
            try { Directory.Delete(stateDir, recursive: true); } catch { }
            try { Directory.Delete(repoDir, recursive: true); } catch { }
        }
    }

    internal static string RelativePath(int index) => RelativePath(index, Extensions);

    private static string RelativePath(int index, IReadOnlyList<string> extensions)
    {
        string extension = extensions[index % extensions.Count];
        return $"{extension[1..]}/pkg{index / extensions.Count % FoldersPerLanguage:D3}/mod{index:D6}{extension}";
    }

    internal static string? PlantedSymbolFor(int index)
    {
        // Spread 25 plants across all languages. The stride is coprime to five and six.
        if (index % 2_003 != 7) return null;
        return "PlantedNeedle" + (index / 2_003).ToString("D2") + "Zq";
    }

    internal static void WriteFile(string root, string relative, int index, int version, string? planted,
        bool normalizedPythonPlant = false, bool renameChurnType = false, string? importLine = null)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string name = (renameChurnType ? "Alt" : "Mod") + index.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        string needle = planted ?? string.Empty;
        string text = Path.GetExtension(path) switch
        {
            ".cs" => $"namespace Bench;\npublic sealed class {name}\n{{\n    public int Version() => {version};\n"
                     + (needle.Length > 0 ? $"    public string {needle}() => \"x\";\n" : string.Empty) + "}\n",
            ".py" => $"class {name}:\n    def version(self):\n        return {version}\n"
                     + (needle.Length == 0 ? string.Empty : normalizedPythonPlant
                         ? $"    async def Ｐ{needle[1..]}(self):\n        return 'x'\n"
                         : $"    def {needle}(self):\n        return 'x'\n"),
            ".ts" => $"export class {name} {{\n  version(): number {{ return {version}; }}\n"
                     + (needle.Length > 0 ? $"  {needle}(): string {{ return 'x'; }}\n" : string.Empty) + "}\n",
            ".js" => $"export class {name} {{\n  version() {{ return {version}; }}\n"
                     + (needle.Length > 0 ? $"  \\u0050{needle[1..]}() {{ return 'x'; }}\n" : string.Empty) + "}\n",
            ".go" => $"package pkg\n\ntype {name} struct{{}}\n\nfunc (m {name}) Version() int {{ return {version} }}\n"
                     + (needle.Length > 0 ? $"\nfunc (m {name}) {needle}() string {{ return \"x\" }}\n" : string.Empty),
            _ => $"package bench;\npublic class {name} {{\n  public int version() {{ return {version}; }}\n"
                     + (needle.Length > 0 ? $"  public String {needle}() {{ return \"x\"; }}\n" : string.Empty) + "}\n"
        };
        File.WriteAllText(path, importLine is null ? text : text + importLine + "\n");
    }

    private static void ForceCollect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
