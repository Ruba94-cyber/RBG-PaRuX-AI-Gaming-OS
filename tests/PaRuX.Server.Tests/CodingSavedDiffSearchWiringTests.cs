using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffSearchWiringTests
{
    [Fact]
    public void File_scoped_search_can_return_to_all_files_without_reusing_stale_results()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        int start = view.IndexOf("private static Expander BuildSavedDiffChangedSearch(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string search = view[start..end];
        int clear = search.IndexOf("widen.IsEnabled = false;", StringComparison.Ordinal);
        int show = search.IndexOf("if (found is not null && fileScope.SelectedIndex > 0 && fileScope.Items.Count > 2)", StringComparison.Ordinal);
        int empty = search.IndexOf("else if (found.Total == 0)", StringComparison.Ordinal);
        int click = search.IndexOf("widen.Click +=", StringComparison.Ordinal);
        int deselect = search.IndexOf("fileScope.SelectedIndex = 0;", StringComparison.Ordinal);
        int rerun = search.IndexOf("if (fileScope.SelectedIndex == 0) FindMatches(origin, originIndex, originScope, showContext);", StringComparison.Ordinal);
        Assert.True(clear >= 0 && show > clear && empty > show && click > empty && deselect > click && rerun > deselect);
        Assert.Contains("widen.Visibility = Visibility.Collapsed;", search[clear..show]);
        Assert.Contains("!OwnsPanel() || !panel.IsExpanded || !widen.IsEnabled", search[click..deselect]);
        Assert.Contains("found is null || fileScope.SelectedIndex <= 0 || fileScope.Items.Count <= 2", search[click..deselect]);
        Assert.Contains("var origin = found;", search[click..deselect]);
        Assert.Contains("bool showContext = contextView.Visibility == Visibility.Visible;", search[click..deselect]);
        Assert.Contains("snapshot.LocateWidenedMatch(found, origin, originIndex, originScope)", search);
        Assert.Contains("if (showContext) contextView.Visibility = Visibility.Visible;", search);
        Assert.Contains("fileScope.SelectionChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
    }

    [Fact]
    public void Direct_match_navigation_requires_the_current_expanded_search_and_clears_input_with_results()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        int start = view.IndexOf("private static Expander BuildSavedDiffChangedSearch(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string search = view[start..end];
        int clear = search.IndexOf("matchNumber.Text = string.Empty;", StringComparison.Ordinal);
        int click = search.IndexOf("jump.Click +=", StringComparison.Ordinal);
        int navigate = search.IndexOf("found?.GoToMatch(matchNumber.Text)", StringComparison.Ordinal);
        int render = search.IndexOf("RenderMatch();", Math.Max(navigate, 0), StringComparison.Ordinal);
        Assert.True(clear >= 0 && click > clear && navigate > click && render > navigate);
        Assert.Contains("!OwnsPanel() || !panel.IsExpanded || !jump.IsEnabled", search[click..navigate]);
        Assert.Contains("found = target.Page;\n                selected = target.Index;", search[navigate..render]);
        Assert.Contains("jumpControls.Visibility = found.Total > 1 ?", search);
    }

    [Fact]
    public void All_saved_lines_is_opt_in_and_scans_only_the_exact_current_file_scope()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        int picker = view.IndexOf("private static Expander BuildSavedDiffChangedSearch(", StringComparison.Ordinal);
        int saved = view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        string search = view[picker..saved];
        int option = search.IndexOf("side.Items.Add(T(\"All saved lines", StringComparison.Ordinal);
        int changedDefault = search.IndexOf("side.SelectedIndex = 0;", StringComparison.Ordinal);
        int owned = search.IndexOf("if (!OwnsPanel() || !panel.IsExpanded || !find.IsEnabled) return;", StringComparison.Ordinal);
        int match = search.IndexOf("else if (allLines) found = snapshot.SearchAllLines(query.Text, fileScope.SelectedIndex, ignoreCase.IsChecked == true);", StringComparison.Ordinal);
        Assert.True(option >= 0 && changedDefault > option && owned > changedDefault && match > owned);
        Assert.Contains("bool allLines = side.SelectedIndex == 4;", search);
        Assert.Contains("No saved line matches this text.", search);
    }

    [Fact]
    public void Existing_match_navigation_can_cross_a_page_without_changing_query_or_retiring_context()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        int move = view.IndexOf("void MoveMatch(bool forward)", StringComparison.Ordinal);
        Assert.True(move >= 0);
        int surrounding = view.IndexOf("contextButton.Click", move, StringComparison.Ordinal);
        Assert.True(move >= 0 && surrounding > move);
        string navigation = view[move..surrounding];
        int guard = navigation.IndexOf("if (!OwnsPanel() || !panel.IsExpanded", StringComparison.Ordinal);
        int page = navigation.IndexOf("found.AdjacentPage(forward)", StringComparison.Ordinal);
        int display = navigation.IndexOf("RenderMatch();", StringComparison.Ordinal);
        Assert.True(guard >= 0 && page > guard && display > page);
        Assert.Contains("selected = forward ? 0 : page.Results.Count - 1;", navigation);
        Assert.Contains("MoveMatch(forward: true);", navigation);
        Assert.Contains("MoveMatch(forward: false);", navigation);
        Assert.DoesNotContain("FindMatches()", navigation);
        Assert.DoesNotContain("ClearMatchContext()", navigation);
        Assert.Contains("int ordinal = found.FirstOffset + selected + 1;", view);
    }

    [Fact]
    public void Saved_search_is_only_a_current_local_projection_of_the_verified_original()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        int picker = view.IndexOf("private static Expander BuildSavedDiffChangedSearch(", StringComparison.Ordinal);
        int saved = view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        Assert.True(picker >= 0 && saved > picker);
        string search = view[picker..saved];
        int guard = search.IndexOf("if (!OwnsPanel() || !panel.IsExpanded", StringComparison.Ordinal);
        int match = search.IndexOf("snapshot.SearchChangedLines(query.Text, selectedSide.Value, fileScope.SelectedIndex, ignoreCase.IsChecked == true)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && match > guard);
        Assert.Contains("query.TextChanged", search);
        Assert.Contains("ignoreCase.Checked += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
        Assert.Contains("ignoreCase.Unchecked += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
        Assert.Contains("side.SelectedIndex = 0;", search);
        Assert.Contains("side.Items.Add(T(\"Saved context only", search);
        Assert.Contains("if (contextOnly) found = snapshot.SearchContextLines(query.Text, fileScope.SelectedIndex, ignoreCase.IsChecked == true)", search);
        Assert.Contains("match.OldContextLine is int oldContext", search);
        Assert.Contains("old line {oldContext}, new line {match.Line}", search);
        Assert.Contains("side.SelectionChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
        Assert.Contains("fileScope.SelectionChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
        Assert.Contains("if (current()) return true;", search);
        Assert.Contains("previous.Click", search);
        Assert.Contains("next.Click", search);
        Assert.Contains("IsTextSelectionEnabled = false", search);
        Assert.Contains("found.MatchingFiles.Count > 1", search);
        Assert.Contains("matchingFiles.Items.Clear()", search);
        int narrow = search.IndexOf("narrow.Click", StringComparison.Ordinal);
        int selectScope = search.IndexOf("fileScope.SelectedIndex = exactScope;", narrow, StringComparison.Ordinal);
        Assert.True(narrow >= 0 && selectScope > narrow);
        Assert.Contains("!OwnsPanel() || !panel.IsExpanded || fileScope.SelectedIndex != 0", search[narrow..selectScope]);
        Assert.Contains("origin.MatchingFileScope(matchingFiles.SelectedIndex, fileScope.SelectedIndex, fileScope.Items.Count)",
            search[narrow..selectScope]);
        Assert.Contains("found is not { } origin", search[narrow..selectScope]);
        int sole = search.IndexOf("found.MatchingFileScope(-1, fileScope.SelectedIndex, fileScope.Items.Count) is not null", StringComparison.Ordinal);
        int several = search.IndexOf("found.MatchingFiles.Count > 1", StringComparison.Ordinal);
        Assert.True(sole > match && several > sole);
        Assert.Contains("Show the matching file", search[sole..several]);
        Assert.Contains("narrow.IsEnabled = true;", search[sole..several]);
        Assert.DoesNotContain("matchingFiles.Items.Add", search[sole..several]);
        Assert.Contains("if (fileScope.SelectedIndex == exactScope) FindMatches(origin, originIndex, originScope: 0, showContext);", search[selectScope..]);
        Assert.Contains("snapshot.LocateNarrowedMatch(found, origin, originIndex, fileScope.SelectedIndex)", search);
        int context = search.IndexOf("contextButton.Click", StringComparison.Ordinal);
        int toggleResolve = search.IndexOf("RenderMatchContext(found.Results[selected]);", context, StringComparison.Ordinal);
        Assert.True(context >= 0 && toggleResolve > context);
        Assert.Contains("!OwnsPanel() || !panel.IsExpanded || found is null", search[context..toggleResolve]);
        int render = search.IndexOf("void RenderMatch()", StringComparison.Ordinal);
        int events = search.IndexOf("query.TextChanged +=", render, StringComparison.Ordinal);
        Assert.Contains("var match = found.Results[selected];", search[render..events]);
        Assert.Contains("if (contextView.Visibility == Visibility.Visible) RenderMatchContext(match);", search[render..events]);
        Assert.Contains("snapshot.ReadMatchContext(match)", search[toggleResolve..]);
        Assert.Contains("ClearMatchContext();", search[search.IndexOf("void ClearResults()", StringComparison.Ordinal)..render]);
        int openHunk = search.IndexOf("reviewHunk.Click +=", StringComparison.Ordinal);
        int contextRendering = search.IndexOf("void RenderMatchContext(", openHunk, StringComparison.Ordinal);
        string exactMatchJump = search[openHunk..contextRendering];
        Assert.Contains("!OwnsPanel() || !panel.IsLoaded || !panel.IsExpanded || !reviewHunk.IsLoaded", exactMatchJump);
        Assert.Contains("snapshot.OpenContainingSearchHunk(match, scope)", exactMatchJump);
        Assert.Contains("ReferenceEquals(found, page)", exactMatchJump);
        Assert.Contains("ReferenceEquals(match, page.Results[selected])", exactMatchJump);
        Assert.Contains("fileScope.SelectedIndex != scope", exactMatchJump);
        Assert.Contains("openHunk(hunk);", exactMatchJump);
        Assert.DoesNotContain("fileScope.SelectedIndex =", exactMatchJump);
        Assert.DoesNotContain("FindMatches(", exactMatchJump);
        Assert.Contains("panel.Collapsed += (_, _) => { if (OwnsPanel()) ClearResults(); };", search);
        Assert.DoesNotContain("readOnly.Text", search);
        Assert.DoesNotContain("Clipboard", search);
        Assert.DoesNotContain("OpenAsync", search);
        Assert.DoesNotContain("ApplyAsync", search);
        Assert.DoesNotContain("await ", search);
        int accepted = view.IndexOf("string.Equals(expectedDiff, exact, StringComparison.Ordinal)", saved, StringComparison.Ordinal);
        int capture = view.IndexOf("CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)", saved, StringComparison.Ordinal);
        int use = view.IndexOf("BuildSavedDiffChangedSearch(snapshot, fileScope, OwnsReview, RetireReview,", saved, StringComparison.Ordinal);
        Assert.True(accepted >= 0 && capture > accepted && use > capture);
        Assert.Contains("exact => openHunk(exact, true)", view[use..]);
        Assert.Contains("exact => openHunk(exact, false)", view[use..]);
    }
}
