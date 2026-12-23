using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoSymbolReaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-saved-symbols-");
    private const string Exact = "fixture-root";
    private string Database => Path.Combine(_root.FullName, "context-graph.db");

    [Fact]
    public void Missing_store_is_not_initialized()
    {
        Assert.Equal("not_indexed", Read("thing").Status);
        Assert.False(File.Exists(Database));
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void Existing_store_never_migrates_an_unsupported_schema()
    {
        using (var db = OpenFixture())
        {
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE other(id TEXT);";
            command.ExecuteNonQuery();
        }
        string before = Hash();
        var view = Read("thing");
        Assert.Equal("unavailable", view.Status);
        Assert.Empty(view.Symbols);
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Unicode_names_use_a_literal_match_inside_only_the_exact_saved_scope()
    {
        using (var db = CreateSchema())
        {
            Add(db, Exact, "src/one.cs", "Prüfen", """{"relativePath":"src/one.cs","line":9}""");
            Add(db, Exact, "src/two.cs", "Prüfen%", """{"relativePath":"src/two.cs","line":10}""");
            Add(db, Exact + "::other", "src/foreign.cs", "Prüfen%", null);
            Add(db, Exact + "-other", "foreign.py", "Prüfen%", null);
            Add(db, Exact, "../broken.cs", "Prüfen%", null);
        }
        string before = Hash();
        var result = Read("PRÜFEN%");
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "PRÜFEN%"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "stale-query"));
        Assert.Equal(new("Prüfen%", "src/two.cs", 10), Assert.Single(result.Symbols));
        Assert.False(result.Truncated);
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Name_filtered_search_preserves_exact_unicode_rank_scope_presence_and_location()
    {
        using (var db = CreateSchema())
        {
            Add(db, Exact, "src/Ordinary.cs", "Ordinary", null);
            Add(db, Exact, "../shadow.cs", "Prüfen", null);
            Add(db, Exact + "::sub", "src/Shadow.cs", "Prüfen", null);
            Add(db, Exact, "src/Bad.cs", "Prüfen\u202e", null);
            Add(db, Exact, "src/Call.cs", "CallPrüfen",
                """{"relativePath":"src/Call.cs","line":2}""");
            Add(db, Exact, "src/Exact.cs", "Prüfen",
                """{"relativePath":"src/Exact.cs","line":8}""");
        }
        var result = Read("PRÜFEN");
        Assert.Equal("indexed", result.Status);
        Assert.Equal(new SavedRepoSymbol[]
        {
            new("Prüfen", "src/Exact.cs", 8),
            new("CallPrüfen", "src/Call.cs", 2)
        }, result.Symbols);
        var absent = Read("not found");
        Assert.Equal("indexed", absent.Status);
        Assert.Empty(absent.Symbols);
    }

    [Fact]
    public void Ambiguous_or_foreign_line_metadata_is_never_displayed_as_a_location()
    {
        using (var db = CreateSchema())
        {
            Add(db, Exact, "x.cs", "SampleA", """{"relativePath":"x.cs","line":2,"line":4}""");
            Add(db, Exact, "y.cs", "SampleB", """{"relativePath":"z.cs","line":3}""");
            Add(db, Exact, "z.cs", "SampleC", """{"relativePath":"z.cs","line":5}""");
        }
        Assert.Equal(new int?[] { null, null, 5 }, Read("sample").Symbols.Select(symbol => symbol.IndexedLine));
    }

    [Theory]
    [InlineData("""{"relativePath":"src/fixture.cs","line":2,"Line":4}""")]
    [InlineData("""{"Line":2,"line":2,"relativePath":"src/fixture.cs"}""")]
    [InlineData("""{"relativePath":"src/fixture.cs","RelativePath":"src/other.cs","line":2}""")]
    [InlineData("""{"RELATIVEPATH":"src/fixture.cs","relativePath":"src/fixture.cs","line":2}""")]
    [InlineData("""{"relativePath":"src/fixture.cs","l\u0069ne":2,"\u004Cine":null}""")]
    [InlineData("""{"relativePath":"src/fixture.cs","Line":2}""")]
    [InlineData("""{"relativePath":"src/\uD800.cs","line":2}""")]
    [InlineData("""{"relativePath":"src/fixture.cs","line":2,"\uD800":null}""")]
    public void Only_unambiguous_saved_lines_can_be_copied_from_search_and_exact_outline(string metadata)
    {
        const string path = "src/fixture.cs";
        using (var db = CreateSchema())
        {
            Add(db, Exact, path, "BadgeA", metadata);
            Add(db, Exact, path, "BadgeB",
                """{"relativePath":"src/fixture.cs","l\u0069ne":7,"outline":true,"other":{"Line":9}}""");
            Add(db, "different-repository", path, "BadgeForeign",
                """{"relativePath":"src/fixture.cs","line":2}""");
        }
        string before = Hash();
        foreach (var result in new[] { Read("badge"), SavedRepoSymbolReader.Read(Database, Exact, "", default, path) })
        {
            Assert.Equal("indexed", result.Status);
            Assert.Collection(result.Symbols.OrderBy(row => row.Name, StringComparer.Ordinal),
                row =>
                {
                    Assert.Equal(new("BadgeA", path, null), row);
                    Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(result, result, row));
                },
                row =>
                {
                    Assert.Equal(new("BadgeB", path, 7), row);
                    Assert.Equal(path + ":7", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(result, result, row));
                });
        }
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Empty_matches_are_distinct_from_a_foreign_or_unindexed_scope()
    {
        using (var db = CreateSchema()) Add(db, Exact, "x.cs", "x", null, type: "file");
        Assert.Equal("indexed", Read("absent").Status);
        Assert.Empty(Read("absent").Symbols);
        Assert.Equal("not_indexed", SavedRepoSymbolReader.Read(Database, Exact + "-other", "x", default).Status);
    }

    [Fact]
    public void Result_count_and_scope_receipt_are_bounded()
    {
        using (var db = CreateSchema())
            for (int i = 29; i >= 0; i--)
                Add(db, Exact, $"s{i:00}.cs", $"Item{i:00}", null);
        var result = Read("item");
        Assert.True(result.Truncated);
        Assert.Equal(25, result.Symbols.Count);
        Assert.Equal("Item00", result.Symbols[0].Name);
        Assert.Equal("Item24", result.Symbols[^1].Name);
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, "other", "item"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result with { Symbols = [new("Item", "../x.cs", 5)] }, Exact, "item"));
    }

    [Theory]
    [InlineData("Beacon", "BEACON")]
    [InlineData("Prüfen%", "PRÜFEN%")]
    public void Exact_typed_name_survives_the_substring_cap_without_widening_scope(string name, string query)
    {
        const string firstPath = "src/core.cs";
        const string secondPath = "src/other.cs";
        using (var db = CreateSchema())
        {
            for (int i = 30; i >= 0; i--)
                Add(db, Exact, firstPath, $"A{i:00}{name}Suffix", null);
            Add(db, Exact, secondPath, name, """{"relativePath":"src/other.cs","line":9}""");
            Add(db, Exact, firstPath, name, """{"relativePath":"src/core.cs","line":4}""");
            Add(db, Exact + "::different", firstPath, name, null);
            Add(db, "neighbor", firstPath, name, null);
            Add(db, Exact, "../broken.cs", name, null);
        }
        string before = Hash();
        var result = Read(query);
        Assert.True(result.Truncated);
        Assert.Equal(SavedRepoSymbolSearchPolicy.MaximumResults, result.Symbols.Count);
        Assert.Equal(new(name, firstPath, 4), result.Symbols[0]);
        Assert.Equal(new(name, secondPath, 9), result.Symbols[1]);
        Assert.Equal($"A00{name}Suffix", result.Symbols[2].Name);
        Assert.Equal($"A22{name}Suffix", result.Symbols[^1].Name);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, query));
        Assert.Equal(firstPath + ":4", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(result, result, result.Symbols[0]));

        var outline = SavedRepoSymbolReader.Read(Database, Exact, "", default, firstPath);
        Assert.Equal(new(name, firstPath, 4), outline.Symbols[0]);
        Assert.Equal($"A00{name}Suffix", outline.Symbols[1].Name);
        Assert.True(outline.Truncated);
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Read_only_WAL_connection_sees_saved_index_without_rewriting_graph_rows()
    {
        using var db = CreateSchema();
        using var pragma = db.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        Assert.Equal("wal", pragma.ExecuteScalar());
        Add(db, Exact, "source.cs", "Seen", null);
        string before = Hash();
        string walBefore = Convert.ToHexString(SHA256.HashData(ReadShared(Database + "-wal")));
        Assert.Equal("Seen", Assert.Single(Read("seen").Symbols).Name);
        Assert.Equal(before, Hash());
        Assert.Equal(walBefore, Convert.ToHexString(SHA256.HashData(ReadShared(Database + "-wal"))));
    }

    [Fact]
    public void Invalid_or_cancelled_input_does_not_admit_a_read()
    {
        Assert.Null(SavedRepoSymbolSearchPolicy.NormalizeQuery("a\nb"));
        Assert.Null(SavedRepoSymbolSearchPolicy.NormalizeQuery("abc\u202Edef"));
        Assert.Null(SavedRepoSymbolSearchPolicy.RepositoryKey("relative/path"));
        Assert.Throws<OperationCanceledException>(() => SavedRepoSymbolReader.Read(
            Database, Exact, "item", new CancellationToken(canceled: true)));
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void Exact_file_outline_never_reads_another_case_file_repository_or_wildcard_match()
    {
        const string path = "src/file[1]%.cs";
        using (var db = CreateSchema())
        {
            Add(db, Exact, path, "Zulu", """{"relativePath":"src/file[1]%.cs","line":2}""");
            Add(db, Exact, path, "Alpha", """{"relativePath":"src/file[1]%.cs","line":7}""");
            Add(db, Exact, "src/File[1]%.cs", "DifferentCase", null);
            Add(db, Exact, "src/file1A.cs", "PatternSibling", null);
            Add(db, Exact + "::other", path, "PrefixCollision", null);
            Add(db, "neighbor", path, "ForeignRepository", null);
        }
        string before = Hash();
        var result = SavedRepoSymbolReader.Read(Database, Exact, "", default, path);
        Assert.Equal(path, result.FileScope);
        Assert.Equal(new[] { "Zulu", "Alpha" }, result.Symbols.Select(row => row.Name));
        Assert.Equal(new int?[] { 2, 7 }, result.Symbols.Select(row => row.IndexedLine));
        Assert.All(result.Symbols, row => Assert.Equal(path, row.RelativePath));
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "", path));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "Alpha"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "", "src/File[1]%.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, "neighbor", "", path));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result with { FileScope = null }, Exact, "", path));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result with
        {
            Symbols = [new("Alpha", "src/foreign.cs", 1)]
        }, Exact, "", path));
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Only_an_explicit_safe_file_plus_exact_empty_query_admits_outline()
    {
        Assert.Null(SavedRepoSymbolSearchPolicy.NormalizeQuery("")); // Old Core rejects the wire payload.
        Assert.True(SavedRepoSymbolSearchPolicy.IsExactFileOutline("", "src/file.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline(" ", "src/file.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline("name", "src/file.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline("", "../file.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline("", "src\\file.cs"));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline("", "C:/file.cs"));
        Assert.Equal("unavailable", SavedRepoSymbolReader.Read(Database, Exact, "", default, "../file.cs").Status);
        Assert.Equal("unavailable", SavedRepoSymbolReader.Read(Database, Exact, "name", default, "src/file.cs").Status);
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void File_outline_distinguishes_missing_file_from_indexed_file_with_no_declarations()
    {
        using (var db = CreateSchema()) Add(db, Exact, "file.cs", "file.cs", null, type: "file");
        var present = SavedRepoSymbolReader.Read(Database, Exact, "", default, "file.cs");
        Assert.Equal("indexed", present.Status);
        Assert.Empty(present.Symbols);
        var absent = SavedRepoSymbolReader.Read(Database, Exact, "", default, "not-there.cs");
        Assert.Equal("not_indexed", absent.Status);
        Assert.Equal("not-there.cs", absent.FileScope);
    }

    [Fact]
    public void File_outline_caps_the_exact_projection_before_handing_rows_to_desktop()
    {
        using (var db = CreateSchema())
            for (int i = 30; i >= 0; i--)
                Add(db, Exact, "long.cs", $"Name{i:00}", null);
        var result = SavedRepoSymbolReader.Read(Database, Exact, "", default, "long.cs");
        Assert.True(result.Truncated);
        Assert.Equal(25, result.Symbols.Count);
        Assert.Equal("Name00", result.Symbols[0].Name);
        Assert.Equal("Name24", result.Symbols[^1].Name);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "", "long.cs"));
    }

    [Fact]
    public void File_outline_prefers_verified_declarations_before_the_cap_without_reranking_search()
    {
        const string path = "src/workspace.cs";
        using (var db = CreateSchema())
        {
            Add(db, Exact, path, "AOld", """{"relativePath":"src/workspace.cs","line":1,"Line":1}""");
            Add(db, Exact, path, "ZFirst", Location(path, 2));
            Add(db, Exact, path, "ZSecond", Location(path, 4));
            for (int i = 30; i >= 0; i--)
                Add(db, Exact, path, $"A{i:00}", Location(path, i + 10));
        }

        string before = Hash();
        var outline = SavedRepoSymbolReader.Read(Database, Exact, "", default, path);
        Assert.True(outline.Truncated);
        Assert.Equal(new SavedRepoSymbol("ZFirst", path, 2), outline.Symbols[0]);
        Assert.Equal(new SavedRepoSymbol("ZSecond", path, 4), outline.Symbols[1]);
        Assert.Equal(new SavedRepoSymbol("A22", path, 32), outline.Symbols[^1]);
        Assert.DoesNotContain(outline.Symbols, row => row.Name == "AOld");
        var filtered = SavedRepoSymbolReader.Read(Database, Exact, "AOld", default, path, filterFile: true);
        Assert.Equal(new SavedRepoSymbol("AOld", path, null), Assert.Single(filtered.Symbols));
        Assert.Equal(before, Hash());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Repeated_destinations_cannot_hide_distinct_overloads_in_the_exact_file(bool filter)
    {
        const string path = "src/codec.go";
        using (var db = CreateSchema())
        {
            for (int i = 0; i < 40; i++)
                Add(db, Exact, path, "Codec.Read", Location(path, 4));
            Add(db, Exact, path, "Codec.read", Location(path, 4));
            Add(db, Exact, path, "Codec.Read", Location(path, 17));
            Add(db, Exact, path, "Codec.ReadFallback", Location(path, 25));
            Add(db, Exact, path, "Codec.ReadFallback", """{"relativePath":"src/other.go","line":25}""");
            Add(db, Exact, path, "Codec.ReadFallback", null);
            Add(db, Exact, "src/other.go", "Codec.ReadElsewhere", Location("src/other.go", 4));
        }

        string before = Hash();
        string query = filter ? "Codec.Read" : "";
        var result = SavedRepoSymbolReader.Read(Database, Exact, query, default, path, filter);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, query, path, filter));
        Assert.False(result.Truncated);
        Assert.Equal(new SavedRepoSymbol[]
        {
            new("Codec.Read", path, 4),
            new("Codec.read", path, 4),
            new("Codec.Read", path, 17),
            new("Codec.ReadFallback", path, 25),
            new("Codec.ReadFallback", path, null)
        }, result.Symbols);
        Assert.True(Read("Codec.Read").Truncated);
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void File_filter_keeps_navigable_exact_names_before_unknown_exact_matches()
    {
        const string path = "src/codec.go";
        using (var db = CreateSchema())
        {
            Add(db, Exact, path, "Codec.Read", null, id: "00000000000000000000000000000001");
            Add(db, Exact, path, "Codec.Read", Location(path, 17), id: "00000000000000000000000000000002");
            Add(db, Exact, path, "Codec.ReadLater", Location(path, 2));
        }
        var result = SavedRepoSymbolReader.Read(Database, Exact, "Codec.Read", default, path, filterFile: true);
        Assert.Equal(new SavedRepoSymbol[]
        {
            new("Codec.Read", path, 17),
            new("Codec.Read", path, null),
            new("Codec.ReadLater", path, 2)
        }, result.Symbols);
    }

    private static string Location(string path, int line) =>
        System.Text.Json.JsonSerializer.Serialize(new { relativePath = path, line });

    [Fact]
    public void Filtered_exact_file_finds_declaration_missed_by_both_bounded_legacy_reads()
    {
        const string path = "src/file[1]%.cs";
        const string query = "ZülU";
        using (var db = CreateSchema())
        {
            Add(db, Exact, path, "Anchor", null);
            for (int i = 0; i < 30; i++)
            {
                Add(db, Exact, path, $"A{i:00}ZüluSuffix", Location(path, i + 10));
                Add(db, Exact, $"aa{i:00}.cs", "Zülu", null);
            }
            Add(db, Exact, path, "Zülu", """{"relativePath":"src/file[1]%.cs","line":71}""");
            Add(db, Exact, "src/File[1]%.cs", "Zülu", null);
            Add(db, Exact, "src/file1A.cs", "Zülu", null);
            Add(db, Exact + "::different", path, "Zülu", null);
        }
        Assert.Equal(path, Assert.Single(Read("Anchor").Symbols).RelativePath);
        Assert.DoesNotContain(SavedRepoSymbolReader.Read(Database, Exact, "", default, path).Symbols, row => row.Name == "Zülu");
        Assert.DoesNotContain(Read(query).Symbols, row => row.RelativePath == path);
        string before = Hash();
        var result = SavedRepoSymbolReader.Read(Database, Exact, query, default, path, filterFile: true);
        Assert.True(result.Truncated);
        Assert.Equal(25, result.Symbols.Count);
        Assert.Equal(new("Zülu", path, 71), result.Symbols[0]);
        Assert.All(result.Symbols, row => Assert.Equal(path, row.RelativePath));
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, query, path, filterFile: true));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "", path));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, query, "src/File[1]%.cs", filterFile: true));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, query, path));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result with { FileQuery = null }, Exact, query, path, filterFile: true));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact + "::different", query, path, filterFile: true));
        Assert.Equal(before, Hash());
    }

    [Fact]
    public void Filtered_exact_file_distinguishes_no_match_and_missing_and_requires_the_query_receipt()
    {
        const string path = "src/file.cs";
        using (var db = CreateSchema()) Add(db, Exact, path, "AnotherSymbol", null);
        foreach (var (candidatePath, status) in new[] { (path, "indexed"), ("src/missing.cs", "not_indexed") })
        {
            var result = SavedRepoSymbolReader.Read(Database, Exact, "Name", default, candidatePath, filterFile: true);
            Assert.Equal(status, result.Status);
            Assert.Empty(result.Symbols);
            Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "Name", candidatePath, filterFile: true));
            Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(result, Exact, "Stale", candidatePath, filterFile: true));
        }
    }

    [Theory]
    [InlineData("", "src/file.cs")]
    [InlineData("  name", "src/file.cs")]
    [InlineData("name", null)]
    [InlineData("name", "../file.cs")]
    [InlineData("name", "src\\file.cs")]
    public void Filtered_exact_file_rejects_bad_scope_before_opening_the_index(string query, string? path)
    {
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileSearch(query, path));
        Assert.Equal("unavailable", SavedRepoSymbolReader.Read(Database, Exact, query, default, path, filterFile: true).Status);
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void Exact_line_window_reaches_beyond_outline_inside_half_open_bounds_and_writes_nothing()
    {
        const string file = "src/Long.cs";
        using (var db = CreateSchema())
        {
            for (int line = 1; line <= 30; line++) AddLine(db, Exact, file, "Early" + line, line);
            AddLine(db, Exact, file, "TooEarly", 399);
            AddLine(db, Exact, file, "First", 400);
            AddLine(db, Exact, file, "First", 400);
            AddLine(db, Exact, file, "Last", 499);
            AddLine(db, Exact, file, "TooLate", 500);
            AddLine(db, Exact, "src/long.cs", "WrongCase", 400);
            AddLine(db, Exact, "src/Other.cs", "OtherFile", 400);
            AddLine(db, Exact + "-other", file, "OtherRepo", 400);
            Add(db, Exact, file, "ForeignMetadata", """{"relativePath":"src/Other.cs","line":400}""");
            Add(db, Exact, file, "WrongLocation", """{"relativePath":"src/Long.cs","line":400,"Line":400}""");
        }
        string before = Hash();
        var outline = SavedRepoSymbolReader.Read(Database, Exact, "", default, file);
        Assert.True(outline.Truncated);
        Assert.DoesNotContain(outline.Symbols, row => row.Name == "First");
        var window = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 400);
        Assert.Equal("indexed", window.Status);
        Assert.Equal(new SavedRepoSymbolLineWindow(400, 500), window.LineWindow);
        Assert.Equal(new[] { "First", "Last" }, window.Symbols.Select(row => row.Name));
        Assert.False(window.Truncated);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window, Exact, file, 400));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(window, Exact, "", file));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window, Exact, file, 401));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window, Exact, "src/long.cs", 400));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window, Exact + "-other", file, 400));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window with { Symbols = window.Symbols.Reverse().ToArray() }, Exact, file, 400));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window with { Symbols = [window.Symbols[0], window.Symbols[0]] }, Exact, file, 400));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window with { Symbols = [new("NoLine", file, null)] }, Exact, file, 400));
        Assert.Equal(before, Hash());
        Assert.False(File.Exists(Database + "-wal"));
    }

    [Fact]
    public void Exact_line_window_distinguishes_empty_missing_and_truncated_and_caps_the_last_window()
    {
        const string file = "src/Long.cs";
        const int max = SavedRepoSymbolSearchPolicy.MaximumIndexedLine;
        using (var db = CreateSchema())
        {
            for (int line = 100; line < 129; line++) AddLine(db, Exact, file, "Declared" + line, line);
            AddLine(db, Exact, file, "FinalLine", max);
        }
        var capped = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 100);
        Assert.True(capped.Truncated);
        Assert.Equal(25, capped.Symbols.Count);
        Assert.Equal(124, capped.Symbols[^1].IndexedLine);
        Assert.Equal("indexed", SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 1000).Status);
        Assert.Empty(SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 1000).Symbols);
        Assert.Equal("not_indexed", SavedRepoSymbolReader.Read(Database, Exact, "", default, "src/Missing.cs", startLine: 100).Status);
        var last = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: max);
        Assert.Equal(new SavedRepoSymbolLineWindow(max, max + 1), last.LineWindow);
        Assert.Equal(max, Assert.Single(last.Symbols).IndexedLine);
    }

    [Theory]
    [InlineData(false, 124)]
    [InlineData(true, 101)]
    public void Legacy_next_line_window_remains_available_when_the_core_cannot_page(
        bool crowdedFirstLine, int expectedStart)
    {
        const string file = "src/Long.cs";
        using (var db = CreateSchema())
        {
            for (int i = 0; i < 25; i++)
                AddLine(db, Exact, file, "Declared" + i, crowdedFirstLine ? 100 : 100 + i);
            AddLine(db, Exact, file, "TailAtBoundary", crowdedFirstLine ? 100 : 124);
            AddLine(db, Exact, file, "LaterDeclaration", 150);
        }
        var capped = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 100) with { SupportsLinePaging = false };
        Assert.True(capped.Truncated);
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(capped with { }, capped, Exact, file, true));
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(capped, capped, Exact, "src/Other.cs", true));
        var next = SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(capped, capped, Exact, file, true);
        Assert.NotNull(next);
        Assert.Equal(expectedStart, next.StartLine);
        var continued = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: next.StartLine);
        Assert.Contains(continued.Symbols, row => row.Name == "LaterDeclaration");
        if (!crowdedFirstLine)
            Assert.Contains(continued.Symbols, row => row.Name == "TailAtBoundary");
        else
            Assert.Contains(SavedRepoSymbolReader.Read(Database, Exact, "TailAtBoundary", default, file, filterFile: true).Symbols,
                row => row.Name == "TailAtBoundary");
    }

    [Fact]
    public void A_crowded_saved_line_pages_forward_and_backward_with_exact_binary_ties()
    {
        const string file = "src/Crowded.cs";
        const string other = "src/Other.cs";
        string[] names = Enumerable.Range(0, 29).Select(i => $"D{i:D2}").ToArray();
        using (var db = CreateSchema())
        {
            foreach (string name in names.Reverse()) AddLine(db, Exact, file, name, 100);
            AddLine(db, Exact, file, "D23", 100); // Same displayed location is one declaration.
            foreach (string tie in new[] { "d24", "d23", "É", "é" }) AddLine(db, Exact, file, tie, 100);
            AddLine(db, Exact, file, "FollowingLine", 101);
            AddLine(db, Exact, file, "NextWindow", 200);
            AddLine(db, Exact, other, "D23", 101); // Not the same anchor.
            AddLine(db, Exact + "-other", file, "D23", 101);
        }
        string before = Hash();
        SavedRepoSymbolSearchResult ReadAt(string path, SavedRepoSymbolLineCursor? cursor = null) =>
            SavedRepoSymbolReader.Read(Database, Exact, "", default, path, startLine: 100, cursor: cursor);

        var first = ReadAt(file);
        Assert.True(first.Truncated);
        Assert.Equal(names.Take(24).Append("d23"), first.Symbols.Select(row => row.Name));
        var after = Assert.IsType<SavedRepoSymbolLineCursor>(
            SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(first, first, Exact, file, forward: true));
        Assert.Equal(new SavedRepoSymbolLineCursor(100, "d23", false), after);
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(first with { }, first, Exact, file, forward: true));
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(first, first, Exact, other, forward: true));
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(first, first, Exact + "-other", file, forward: true));
        var legacy = first with { SupportsLinePaging = false };
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(legacy, legacy, Exact, file, forward: true));

        var later = ReadAt(file, after);
        Assert.Equal(after, later.LineCursor);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(later, Exact, file, 100, after));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(later, Exact, file, 100));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(later with { LineCursor = null },
            Exact, file, 100, after));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(later with { Symbols = [first.Symbols[^1], .. later.Symbols] },
            Exact, file, 100, after));
        Assert.Equal(new[] { "D24", "d24", "D25", "D26", "D27", "D28", "É", "é", "FollowingLine" },
            later.Symbols.Select(row => row.Name));
        Assert.False(later.Truncated);
        Assert.Null(SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(later, later, Exact, file, forward: true));
        Assert.Equal(200, SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(later, later, Exact, file, forward: true)!.StartLine);

        var back = Assert.IsType<SavedRepoSymbolLineCursor>(
            SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(later, later, Exact, file, forward: false));
        var earlier = ReadAt(file, back);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(earlier, Exact, file, 100, back));
        Assert.Equal(first.Symbols.ToArray(), earlier.Symbols.ToArray());
        var next = SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(earlier, earlier, Exact, file, forward: true);
        Assert.Equal(after, next);
        Assert.Equal("unavailable", ReadAt(other, after).Status);
        Assert.Equal("unavailable", ReadAt(file, after with { Name = "missing" }).Status);
        Assert.Equal("unavailable", ReadAt(file, after with { Line = 200 }).Status);
        Assert.Equal(before, Hash());

        using var writer = OpenFixture();
        using var delete = writer.CreateCommand();
        delete.CommandText = "DELETE FROM context_entities WHERE name COLLATE BINARY = 'd23';";
        Assert.Equal(1, delete.ExecuteNonQuery());
        Assert.Equal("unavailable", ReadAt(file, after).Status);
    }

    [Fact]
    public void Adjacent_line_windows_move_monotonically_and_respect_the_final_index_line()
    {
        const string file = "src/Long.cs";
        const int max = SavedRepoSymbolSearchPolicy.MaximumIndexedLine;
        var symbols = Enumerable.Range(0, SavedRepoSymbolSearchPolicy.MaximumResults)
            .Select(i => new SavedRepoSymbol("Declaration" + i, file, max)).ToArray();
        SavedRepoSymbolSearchResult At(int start, SavedRepoSymbol[] rows, bool truncated) =>
            new(SavedRepoSymbolSearchPolicy.ScopeTag(Exact), "indexed", rows, truncated, file)
                { LineWindow = SavedRepoSymbolSearchPolicy.WindowForStart(start) };
        int? Move(SavedRepoSymbolSearchResult result, bool forward) =>
            SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(result, result, Exact, file, forward)?.StartLine;

        var overlapsFinal = At(max - 1, symbols, true);
        Assert.Equal(max, Move(overlapsFinal, true));
        var crowdedFinal = At(max, symbols, true);
        Assert.Null(Move(crowdedFinal, true));
        Assert.Equal(max - 100, Move(crowdedFinal, false));
        var ordinary = At(191, [], false);
        Assert.Equal(291, Move(ordinary, true));
        Assert.Equal(91, Move(ordinary, false));
    }

    [Theory]
    [InlineData(0, "src/A.cs", "", false)]
    [InlineData(-1, "src/A.cs", "", false)]
    [InlineData(SavedRepoSymbolSearchPolicy.MaximumIndexedLine + 1, "src/A.cs", "", false)]
    [InlineData(22, null, "", false)]
    [InlineData(22, "../A.cs", "", false)]
    [InlineData(22, "src/A.cs", "filter", true)]
    [InlineData(22, "src/A.cs", "filter", false)]
    public void Invalid_window_never_creates_store(int line, string? path, string query, bool filterFile)
    {
        Assert.Equal("unavailable", SavedRepoSymbolReader.Read(Database, Exact, query, default, path, filterFile, line).Status);
        Assert.False(File.Exists(Database));
    }

    [Theory]
    [InlineData("10", true)]
    [InlineData("16777216", true)]
    [InlineData("16777217", false)]
    [InlineData("+10", false)]
    [InlineData(" 10", false)]
    [InlineData("١٠", false)]
    [InlineData("0", false)]
    public void Indexed_start_line_has_bounded_ascii_decimal_grammar(string input, bool valid) =>
        Assert.Equal(valid, SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(input, out _));

    [Fact]
    public void Saved_match_can_browse_its_own_physical_line_even_when_outline_does_not_include_it()
    {
        const string file = "src/First Worker.cs";
        using (var db = CreateSchema())
        {
            for (int line = 1; line <= 26; line++) AddLine(db, Exact, file, "Earlier" + line, line);
            AddLine(db, Exact, file, "RunLate", 500);
            AddLine(db, Exact, file, "StartsAfter", 501);
            AddLine(db, Exact, "src/Second Worker.cs", "RunLate", 501);
        }
        var matches = Read("RunLate");
        var anchor = Assert.Single(matches.Symbols.Where(row => row.RelativePath == file));
        Assert.DoesNotContain(anchor, SavedRepoSymbolReader.Read(Database, Exact, "", default, file).Symbols);
        var window = SavedRepoSymbolSearchPolicy.LineWindowForMatch(matches, matches, anchor, Exact, "RunLate");
        Assert.Equal(new SavedRepoSymbolLineWindow(500, 600), window);
        var admitted = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: window!.StartLine);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(admitted, Exact, anchor));
        Assert.Equal(new[] { "RunLate", "StartsAfter" }, admitted.Symbols.Select(row => row.Name));
        var other = SavedRepoSymbolReader.Read(Database, Exact, "", default, "src/Second Worker.cs", startLine: 500);
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(other, Exact, anchor));
        var moved = anchor with { IndexedLine = 502 };
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(admitted, Exact, moved));
        Assert.Null(SavedRepoSymbolSearchPolicy.LineWindowForMatch(matches with { }, matches, anchor, Exact, "RunLate"));
        Assert.Null(SavedRepoSymbolSearchPolicy.LineWindowForMatch(matches, matches, anchor with { }, Exact, "RunLate"));
        using (var writer = OpenFixture())
        {
            using var move = writer.CreateCommand();
            move.CommandText = "UPDATE context_entities SET metadata_json=json_set(metadata_json, '$.line', 502) " +
                "WHERE name='RunLate' AND json_extract(metadata_json, '$.relativePath')=$file";
            move.Parameters.AddWithValue("$file", file);
            Assert.Equal(1, move.ExecuteNonQuery());
        }
        var updated = SavedRepoSymbolReader.Read(Database, Exact, "", default, file, startLine: 500);
        Assert.Contains(moved, updated.Symbols);
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(updated, Exact, anchor));

    }

    private static void AddLine(SqliteConnection db, string scope, string path, string name, int line) =>
        Add(db, scope, path, name, System.Text.Json.JsonSerializer.Serialize(new { relativePath = path, line }));

    private SavedRepoSymbolSearchResult Read(string query) => SavedRepoSymbolReader.Read(Database, Exact, query, default);
    private string Hash() => Convert.ToHexString(SHA256.HashData(ReadShared(Database)));
    private SqliteConnection OpenFixture()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private SqliteConnection CreateSchema()
    {
        SqliteConnection db = OpenFixture();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE context_entities(id TEXT, entity_type TEXT, name TEXT, metadata_json TEXT, source TEXT);"
            + "CREATE INDEX ix_context_entities_source ON context_entities(source);";
        command.ExecuteNonQuery();
        return db;
    }

    private static void Add(SqliteConnection db, string root, string file, string name, string? metadata, string type = "symbol", string? id = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO context_entities VALUES ($id,$type,$name,$metadata,$source);";
        cmd.Parameters.AddWithValue("$id", id ?? Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$metadata", (object?)metadata ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source", "repo-index:" + root + "::" + file);
        cmd.ExecuteNonQuery();
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
