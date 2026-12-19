using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoSymbolLocationCopyTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void Exact_file_refuses_duplicate_saved_destinations(bool filtered, int? line)
    {
        const string key = "selected";
        const string path = "src/Worker.cs";
        string query = filtered ? "Run" : "";
        var row = new SavedRepoSymbol("Run", path, line);
        var duplicate = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key),
            "indexed", [row, row with { }], false, path) { FileQuery = filtered ? query : null };
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(duplicate, key, query, path, filtered));
        if (!filtered)
        {
            Assert.Null(SavedRepoSymbolSearchPolicy.RestoreFileOutline(duplicate, key, path));
            Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(duplicate, duplicate, key, path));
        }
        var overloads = duplicate with { Symbols = [row, row with { IndexedLine = 8 }, row with { Name = "run" }] };
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(overloads, key, query, path, filtered));
    }

    [Fact]
    public void Outline_uses_exact_selected_row_even_with_an_identical_symbol_in_another_file()
    {
        const string key = "fixture";
        var first = new SavedRepoSymbol("Run", "src/First Worker.cs", 19);
        var second = new SavedRepoSymbol("Run", "src/Second Worker.cs", null);
        var result = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key), "indexed", [first, second], false);

        Assert.Equal("src/Second Worker.cs", SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result, result, second, key, "Run"));
        Assert.Equal("src/First Worker.cs", SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result, result, first, key, "Run"));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result, result, second with { }, key, "Run"));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result with { }, result, second, key, "Run"));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result, result, second, "different", "Run"));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(result, result, second, key, "NotRun"));
    }

    [Fact]
    public void Outline_action_refuses_foreign_or_nonrepository_projection()
    {
        const string key = "fixture";
        var row = new SavedRepoSymbol("Run", "src/Worker.cs", 19);
        var outline = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key), "indexed", [row], false,
            "src/Worker.cs");
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(outline, outline, row, key, "Run"));
        var badPath = row with { RelativePath = "src/../Other/Worker.cs" };
        var malformed = outline with { FileScope = null, Symbols = [badPath] };
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlinePathForMatch(malformed, malformed, badPath, key, "Run"));
    }

    [Fact]
    public void Row_outline_reuses_the_exact_saved_file_read_and_refuses_retired_controls()
    {
        const string file = "src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int start = view.IndexOf("rowOutline.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string action = view[start..view.IndexOf("row.Children.Add(rowOutline);", start, StringComparison.Ordinal)];
        Assert.Contains("!IsCurrent() || currentRead is not null", action);
        Assert.Contains("!results.Children.Contains(row)", action);
        Assert.Contains("NormalizeQuery(input.Text) != matchedQuery", action);
        Assert.Contains("OutlinePathForMatch(visibleResult, response, symbol, key, matchedQuery)", action);
        Assert.Contains("await ReadSavedAsync(\"\", selectedPath);", action);
        Assert.DoesNotContain("exactFiles.SelectedItem", action);
        Assert.DoesNotContain("File.Open", action);
    }

    [Fact]
    public void Match_line_jump_requires_attested_single_read_and_a_still_visible_exact_match()
    {
        const string file = "src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int start = view.IndexOf("rowLines.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string action = view[start..view.IndexOf("row.Children.Add(rowLines);", start, StringComparison.Ordinal)];
        Assert.Contains("!IsCurrent() || currentRead is not null || !visibleMatchesAttested", action);
        Assert.Contains("lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()", action);
        Assert.Contains("LineWindowForMatch(", action);
        Assert.Contains("await SubmitSavedLineWindowAsync(symbol);", action);
        Assert.DoesNotContain("File.Open", action);
        Assert.Contains("matchesAttested: prior.Attested", view);
        Assert.Contains("&& !SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(response, key, anchor)", view);
        Assert.Contains("? await RepoIndexClient.Current.BrowseAttestedSavedMatchesAsync", view);
        string transport = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/RepoIndexClient.cs"));
        int begin = transport.IndexOf("internal Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseAttestedSavedMatchesAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string exact = transport[begin..transport.IndexOf("public Task<ContextPackDto>", begin, StringComparison.Ordinal)];
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", exact);
        Assert.Contains("core == PaRuXServerController.TryReadReviewedCoreIdentity()", exact);
        Assert.DoesNotContain("EnsureRunning", exact);
        Assert.DoesNotContain("BrowseSavedSymbolsAsync(", exact);
    }

    [Fact]
    public void Copies_exact_relative_path_and_positive_saved_line_only()
    {
        var row = new SavedRepoSymbol("Prüfen", "src/file name.cs", 27);
        var visible = Result(row);
        Assert.Equal("src/file name.cs:27", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Fact]
    public void Cleared_replaced_or_foreign_rows_cannot_supply_a_copy()
    {
        var row = new SavedRepoSymbol("Prüfen", "src/a.cs", 4);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(null, visible, row));
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(Result(row), visible, row));
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row with { }));
        var wrongOutline = visible with { FileScope = "src/b.cs" };
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(wrongOutline, wrongOutline, row));
        var exactOutline = visible with { FileScope = "src/a.cs" };
        Assert.Equal("src/a.cs:4", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(exactOutline, exactOutline, row));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SavedRepoSymbolSearchPolicy.MaximumIndexedLine + 1)]
    public void Unknown_or_invalid_saved_line_is_not_formatted(int? line)
    {
        var row = new SavedRepoSymbol("Sample", "src/a.cs", line);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Theory]
    [InlineData("/rooted.cs")]
    [InlineData("src/../file.cs")]
    [InlineData("src\\file.cs")]
    [InlineData("src/file.cs:123")]
    [InlineData("src/a\u2028b.cs")]
    public void Ambiguous_or_unsafe_paths_are_not_formatted(string path)
    {
        var row = new SavedRepoSymbol("Sample", path, 4);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Theory]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void Unicode_line_breaks_are_not_admitted_as_saved_query_name_or_file_text(string separator)
    {
        const string key = "fixture";
        string scope = SavedRepoSymbolSearchPolicy.ScopeTag(key);
        string name = "Sample" + separator + "Other";
        string path = "src/first" + separator + "second.cs";
        Assert.Null(SavedRepoSymbolSearchPolicy.NormalizeQuery(name));
        Assert.False(SavedRepoSymbolSearchPolicy.IsSafeName(name));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline(string.Empty, path));
        var ambiguousName = new SavedRepoSymbolSearchResult(scope, "indexed", [new(name, "src/a.cs", 1)], false);
        var ambiguousPath = new SavedRepoSymbolSearchResult(scope, "indexed", [new("Sample", path, 1)], false);
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(ambiguousName, key, "Sample"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(ambiguousPath, key, "Sample"));
    }

    [Fact]
    public void Non_ascii_single_line_symbols_still_confirm_without_normalization()
    {
        const string name = "Prüfen Résumé";
        const string path = "utf8/漢字.cs";
        const string key = "fixture";
        var row = new SavedRepoSymbol(name, path, 7);
        var visible = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key),
            "indexed", [row], false, path);
        Assert.Equal(name, SavedRepoSymbolSearchPolicy.NormalizeQuery(name));
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(visible, key, string.Empty, path));
        Assert.Equal(path + ":7", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Fact]
    public void Returning_to_match_list_reissues_a_new_display_identity()
    {
        const string key = "selected";
        var row = new SavedRepoSymbol("Target", "src/a.cs", 27);
        var original = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key), "indexed", [row], false);
        var restored = Assert.IsType<SavedRepoSymbolSearchResult>(
            SavedRepoSymbolSearchPolicy.RestoreMatchList(original, key, "Tar", row.RelativePath));
        Assert.Equal(original, restored);
        Assert.NotSame(original, restored);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(restored, original, row));
        Assert.Equal("src/a.cs:27", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(restored, restored, row));
    }

    [Theory]
    [InlineData("other-scope")]
    [InlineData("other-query")]
    [InlineData("other-file")]
    [InlineData("changed-case")]
    [InlineData("outline")]
    [InlineData("unavailable")]
    public void Returning_to_matches_never_uses_an_unconfirmed_scope_or_file(string defect)
    {
        const string key = "selected";
        const string path = "src/a.cs";
        var result = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key),
            "indexed", [new("Target", path, 27)], false);
        var input = defect switch
        {
            "outline" => result with { FileScope = path },
            "unavailable" => result with { Status = "unavailable" },
            _ => result
        };
        Assert.Null(SavedRepoSymbolSearchPolicy.RestoreMatchList(input,
            defect == "other-scope" ? "other" : key,
            defect == "other-query" ? "foreign" : "Tar",
            defect == "other-file" ? "src/b.cs" : defect == "changed-case" ? "src/A.cs" : path));
    }

    [Fact]
    public void Back_action_retires_on_query_change_and_only_repaints_previous_results()
    {
        const string file = "src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, file))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, file));
        int start = view.IndexOf("backToMatches.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("async Task ReadSavedAsync", start, StringComparison.Ordinal);
        string handler = view[start..end];
        Assert.Contains("!IsCurrent() || currentRead != null", handler);
        Assert.Contains("RestoreMatchList(prior.Result, key, prior.Query, prior.SelectedFile)", handler);
        Assert.Contains("RetireMatches();", handler);
        Assert.Contains("PublishResult(restored, null, prior.SelectedFile, matchesAttested: prior.Attested)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("RepoIndexClient", handler);
        int edited = view.IndexOf("input.TextChanged +=", StringComparison.Ordinal);
        int search = view.IndexOf("search.Click +=", edited, StringComparison.Ordinal);
        Assert.Contains("previousMatches = null", view[edited..search]);
    }

    [Fact]
    public void Enter_and_click_share_the_guarded_submission_for_each_saved_scope()
    {
        const string file = "src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, file))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, file));

        int gateStart = view.IndexOf("bool TryClaimSavedSearchEnter(", StringComparison.Ordinal);
        int gateEnd = view.IndexOf("input.TextChanged +=", StringComparison.Ordinal);
        Assert.True(gateStart >= 0 && gateEnd > gateStart);
        string gate = view[gateStart..gateEnd];
        Assert.Contains("e.KeyStatus.WasKeyDown", gate);
        Assert.Contains("!IsCurrent() || currentRead is not null || !action.IsEnabled", gate);
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(root), field)",
            gate.Replace("Microsoft.UI.Xaml.Input.", ""));
        foreach (string modifier in new[] { "Control", "Shift", "Menu", "LeftWindows", "RightWindows" })
            Assert.Contains("Down(Windows.System.VirtualKey." + modifier + ")", gate);
        Assert.True(gate.IndexOf("e.Handled = true;", StringComparison.Ordinal)
            > gate.IndexOf("VirtualKey.RightWindows", StringComparison.Ordinal));
        Assert.Contains("TryClaimSavedSearchEnter(e, lineInput, lineSearch)) await SubmitSavedLineWindowAsync();", view);

        AssertScopedSubmit("search", "input", "SubmitSavedMatchesAsync",
            "SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text)", "ReadSavedAsync(query, null)");
        string fileSubmit = AssertScopedSubmit("fileSearch", "fileInput", "SubmitSavedFileSearchAsync",
            "SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text)", "ReadSavedAsync(query, path, filterFile: true)");
        Assert.Contains("fileActions.Visibility == Visibility.Visible && activeFile is string path", fileSubmit);

        string AssertScopedSubmit(string button, string input, string method, string query, string read)
        {
            string click = button + ".Click += async (_, _) => await " + method + "();";
            Assert.Contains(click, view);
            int start = view.IndexOf(input + ".KeyDown +=", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int submit = view.IndexOf("async Task " + method + "()", start, StringComparison.Ordinal);
            Assert.True(submit > start);
            int scopeEnd = view.IndexOf("\n            }", submit, StringComparison.Ordinal);
            Assert.True(scopeEnd > submit);
            Assert.Contains("if (TryClaimSavedSearchEnter(e, " + input + ", " + button + ")) await "
                + method + "();", view[start..submit]);
            string scope = view[submit..scopeEnd];
            Assert.Contains(button + ".IsEnabled && IsCurrent() && currentRead is null", scope);
            Assert.Contains(query, scope);
            Assert.Contains(read, scope);
            return scope;
        }
    }

    private static SavedRepoSymbolSearchResult Result(SavedRepoSymbol row) => new("scope", "indexed", [row], false);
}
