using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoExactFileSearchWiringTests
{
    [Fact]
    public void Line_window_uses_only_exact_visible_file_and_distinct_attested_owner_route()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root!.FullName, path));
        string view = Read("src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs");
        int begin = view.IndexOf("async Task SubmitSavedLineWindowAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("backToMatches.Click +=", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string action = view[begin..end];
        Assert.Contains("prior.SelectedFile != path", action);
        Assert.Contains("ReferenceEquals(currentRead, read)", action);
        Assert.Contains("currentStart == start", action);
        Assert.Contains("ConfirmsLineWindow(response, key, path, start, cursor)", action);
        Assert.DoesNotContain("BrowseSavedSymbolsAsync", action);
        string client = Read("src/PaRuX.App/Services/RepoIndexClient.cs");
        int clientStart = client.IndexOf("BrowseSavedLineWindowAsync(", StringComparison.Ordinal);
        int clientEnd = client.IndexOf("public Task<ContextPackDto> BuildContextAsync", clientStart, StringComparison.Ordinal);
        Assert.True(clientStart >= 0 && clientEnd > clientStart);
        string transport = client[clientStart..clientEnd];
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", transport);
        Assert.Contains("core == PaRuXServerController.TryReadReviewedCoreIdentity()", transport);
        Assert.Contains("/api/v1/repo-index/saved-symbols/line-window", transport);
        Assert.DoesNotContain("EnsureStarted", transport);
        string routes = Read("src/PaRuX.Server/Program.cs");
        int routeStart = routes.IndexOf("app.MapPost(\"/api/v1/repo-index/saved-symbols/line-window", StringComparison.Ordinal);
        int routeEnd = routes.IndexOf("static IResult ReadSavedRepoSymbols", routeStart, StringComparison.Ordinal);
        Assert.True(routeStart >= 0 && routeEnd > routeStart);
        Assert.Contains("RequireDesktopOwner()", routes[routeStart..routeEnd]);
        Assert.Contains("startLine: request.StartLine", routes[routeStart..routeEnd]);
    }

    [Fact]
    public void Filtered_read_uses_its_own_owner_route_and_never_uses_an_older_broader_search()
    {
        const string route = "/api/v1/repo-index/saved-symbols/file-search";
        string host = Read("src/PaRuX.Server/Program.cs");
        string registration = Between(host, "app.MapPost(\"" + route, "static IResult ReadSavedRepoSymbols(");
        Assert.Contains("filterFile: true)).RequireDesktopOwner()", registration);
        string body = Between(host, "static IResult ReadSavedRepoSymbols(", "app.MapPost(\"/api/v1/artifacts\"");
        Assert.Contains("CorporateMode.IsActive", body);
        Assert.Contains("runtime.GamingCancellationToken", body);
        Assert.Contains("IsExactFileSearch(request.Query, request.ExactRelativePath)", body);
        Assert.Contains("graph.BrowseSavedSymbols(key, query, read.Token, request.ExactRelativePath, filterFile, startLine, cursor)", body);

        string transport = Read("src/PaRuX.App/Services/RepoIndexClient.cs");
        string exact = Between(transport, "BrowseAttestedSavedFileAsync(", "BrowseSavedLineWindowAsync(");
        Assert.Contains("\"" + route + "\" : \"/api/v1/repo-index/saved-symbols\"", exact);
        Assert.Contains("new SavedRepoSymbolSearchRequest(repositoryPath, query, exactRelativePath)", exact);
        Assert.Contains("BrowseAttestedSavedIndexAsync", exact);
        Assert.DoesNotContain("GetCurrentBootstrap", exact);

        string legacy = Between(transport, "BrowseSavedSymbolsAsync(", "BrowseAttestedSavedMatchesAsync(");
        Assert.Contains("return (null, true)", legacy);
        Assert.Contains("current.ProcessId != core.ProcessId", legacy);
        Assert.Contains("current.Token != core.Token", legacy);
        Assert.DoesNotContain("exactRelativePath", legacy);
        Assert.DoesNotContain("file-search", legacy);

        string reads = Between(transport, "BrowseSavedSymbolsAsync(", "public Task<ContextPackDto>");
        Assert.DoesNotContain("EnsureRunningAsync", reads);
        int send = reads.IndexOf("Http.SendAsync(", StringComparison.Ordinal);
        Assert.True(send >= 0);
        Assert.Equal(send, reads.LastIndexOf("Http.SendAsync(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("same", true, true)]
    [InlineData("same", false, false)]
    [InlineData("old-source", true, false)]
    [InlineData("not-running", true, false)]
    [InlineData("same-address-new-process", true, false)]
    [InlineData("same-pid-restarted", true, false)]
    [InlineData("changed-token", true, false)]
    [InlineData("changed-image", true, false)]
    public void Exact_file_navigation_never_promotes_a_legacy_or_replaced_peer(string variant, bool attested, bool allowed)
    {
        var peer = new PaRuX.Services.WorkflowQueueIdentity(new Uri("http://127.0.0.1:4123/"),
            "fixture-only", 10, 20, 30, "fixture-core", "fixture-bootstrap");
        var current = variant switch
        {
            "not-running" => null,
            "same-address-new-process" => peer with { ProcessId = 11 },
            "same-pid-restarted" => peer with { ProcessStartUtcTicks = 99 },
            "changed-token" => peer with { OwnerToken = "other-fixture" },
            "changed-image" => peer with { ImagePath = "other-fixture-core" },
            _ => peer with { }
        };
        Assert.Equal(allowed, PaRuX.Services.SavedRepoSymbolPeerScope.CanUseExactFile(
            attested, variant == "old-source" ? null : peer, current));
    }

    [Fact]
    public void Dependent_file_views_bracket_exact_reads_and_disable_their_actions_when_the_peer_changes()
    {
        string view = Read("src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs");
        string reads = Between(view, "async Task ReadSavedAsync(", "orderOutline.Click +=");
        int guard = reads.IndexOf("!OwnsExactFileCore(filterFile ? previousMatches?.Attested == true : visibleMatchesAttested)", StringComparison.Ordinal);
        int exact = reads.IndexOf("BrowseAttestedSavedFileAsync(repository, query, exactPath, filterFile, lineCore!, read.Token)", StringComparison.Ordinal);
        int after = reads.IndexOf("((exactPath is not null || attestMatches) && !OwnsExactFileCore(true))", StringComparison.Ordinal);
        int publish = reads.IndexOf("PublishResult(response, exactPath,", StringComparison.Ordinal);
        Assert.True(guard >= 0 && exact > guard && after > exact && publish > after);
        Assert.Contains("BrowseSavedSymbolsAsync(repository, query, read.Token);", reads);
        Assert.DoesNotContain("BrowseSavedSymbolsAsync(repository, query, read.Token, exactPath", reads);

        Assert.Contains("!OwnsExactFileCore(prior.Attested)", Between(view, "backToMatches.Click +=", "void RefreshBackToOutline()"));
        Assert.Contains("!OwnsExactFileCore(prior.Attested)", Between(view, "backToOutline.Click +=", "async Task ReadSavedAsync("));
        Assert.Contains("response.FileScope is not null && !OwnsExactFileCore", view);
        Assert.Contains("matchedPaths.Length != 0 && visibleMatchesAttested", view);
    }

    [Fact]
    public void Filter_edits_retire_in_flight_requests_and_copy_rows_from_the_old_query()
    {
        string view = Read("src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs");
        string edit = Between(view, "fileInput.TextChanged +=", "fileSearch.Click +=");
        Assert.Contains("currentRead?.Cancel()", edit);
        Assert.Contains("currentRead = null", edit);
        Assert.Contains("RetireMatches()", edit);
        string read = Between(view, "async Task ReadSavedAsync(", "void PublishResult(");
        Assert.Contains("prior.SelectedFile != exactPath", read);
        Assert.Contains("ReferenceEquals(currentRead, read)", read);
        Assert.Contains("NormalizeQuery(fileInput.Text) == query", read);
        Assert.Contains("if (!OwnsRead()) return;", read);
        Assert.Contains("ConfirmsResult(response, key, query, exactPath, filterFile)", read);
    }

    [Theory]
    [InlineData(1, null, 101)]
    [InlineData(42, 1, 142)]
    [InlineData(101, 1, 201)]
    [InlineData(195, 95, 295)]
    [InlineData(PaRuX.Contracts.SavedRepoSymbolSearchPolicy.MaximumIndexedLine, PaRuX.Contracts.SavedRepoSymbolSearchPolicy.MaximumIndexedLine - 100, null)]
    public void Adjacent_windows_advance_only_from_the_exact_reviewed_scope(int start, int? previous, int? next)
    {
        const string key = "test-repo";
        const string path = "src/file.cs";
        var response = new PaRuX.Contracts.SavedRepoSymbolSearchResult(
            PaRuX.Contracts.SavedRepoSymbolSearchPolicy.ScopeTag(key), "indexed", [], false, path)
        {
            LineWindow = PaRuX.Contracts.SavedRepoSymbolSearchPolicy.WindowForStart(start)
        };
        static int? Read(PaRuX.Contracts.SavedRepoSymbolSearchResult? shown,
            PaRuX.Contracts.SavedRepoSymbolSearchResult captured, string exactPath, bool forward) =>
            PaRuX.Contracts.SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(
                shown, captured, key, exactPath, forward)?.StartLine;

        Assert.Equal(previous, Read(response, response, path, false));
        Assert.Equal(next, Read(response, response, path, true));
        Assert.Null(Read(response with { }, response, path, true));
        Assert.Null(Read(response, response, "src/other.cs", true));
        var replaced = response with { Status = "not_indexed" };
        Assert.Null(Read(replaced, replaced, path, true));
        var malformed = response with { LineWindow = new(start, start) };
        Assert.Null(Read(malformed, malformed, path, true));
    }

    [Fact]
    public void Adjacent_window_button_uses_the_existing_reviewed_read_and_retires_with_its_result()
    {
        string view = Read("src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs");
        string action = Between(view, "void PresentSavedLineMove(", "void RestoreSearchButtons()");
        Assert.Contains("!lineNavigation.Children.Contains(button)", action);
        Assert.Contains("activeFile != exactPath", action);
        Assert.Contains("lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()", action);
        Assert.Contains("visibleResult, response, key, exactPath, forward) != target", action);
        Assert.Contains("await SubmitSavedLineWindowAsync();", action);
        Assert.DoesNotContain("RepoIndexClient", action);
        Assert.Contains("lineNavigation.Children.Clear();", Between(view, "void RetireMatches()", "void RetireFileSearch()"));
    }

    [Fact]
    public void Crowded_line_pages_are_tied_to_the_exact_display_and_existing_attested_route()
    {
        string view = Read("src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs");
        string action = Between(view, "void PresentSavedLineMove(", "void RestoreSearchButtons()");
        Assert.Contains("!lineNavigation.Children.Contains(more)", action);
        Assert.Contains("AdjacentIndexedLinePage(", action);
        Assert.Contains("lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()", action);
        Assert.Contains("SubmitSavedLineWindowAsync(cursor: cursor, cursorPage: response)", action);
        string read = Between(view, "async Task SubmitSavedLineWindowAsync(", "backToMatches.Click +=");
        Assert.Contains("visibleResult, cursorPage, key, path, forward: !cursor.Before) != cursor", read);
        Assert.Contains("ReferenceEquals(currentRead, read)", read);
        Assert.Contains("ConfirmsLineWindow(response, key, path, start, cursor)", read);

        string client = Read("src/PaRuX.App/Services/RepoIndexClient.cs");
        Assert.Contains("new SavedRepoSymbolLineWindowRequest(repositoryPath, exactRelativePath, startLine, cursor)", client);
        string server = Read("src/PaRuX.Server/Program.cs");
        string route = Between(server, "app.MapPost(\"/api/v1/repo-index/saved-symbols/line-window\"", "static IResult ReadSavedRepoSymbols");
        Assert.Contains("startLine: request.StartLine, cursor: request.Cursor)).RequireDesktopOwner()", route);
    }

    private static string Between(string text, string first, string last)
    {
        int begin = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(begin >= 0, first);
        int end = text.IndexOf(last, begin, StringComparison.Ordinal);
        Assert.True(end > begin, last);
        return text[begin..end];
    }

    private static string Read(string relative)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, relative));
    }
}
