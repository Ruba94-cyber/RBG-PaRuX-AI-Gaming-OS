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
        int begin = view.IndexOf("async Task SubmitSavedLineWindowAsync()", StringComparison.Ordinal);
        int end = view.IndexOf("backToMatches.Click +=", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string action = view[begin..end];
        Assert.Contains("prior.SelectedFile != path", action);
        Assert.Contains("ReferenceEquals(currentRead, read)", action);
        Assert.Contains("currentStart == start", action);
        Assert.Contains("ConfirmsLineWindow(response, key, path, start)", action);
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
        Assert.Contains("graph.BrowseSavedSymbols(key, query, read.Token, request.ExactRelativePath, filterFile, startLine)", body);

        string client = Between(Read("src/PaRuX.App/Services/RepoIndexClient.cs"),
            "internal async Task<(SavedRepoSymbolSearchResult? Result", "public Task<ContextPackDto>");
        Assert.Contains("\"" + route + "\" : \"/api/v1/repo-index/saved-symbols\"", client);
        Assert.Contains("return (null, true)", client);
        Assert.Contains("current.ProcessId != core.ProcessId", client);
        Assert.Contains("current.Token != core.Token", client);
        Assert.DoesNotContain("EnsureRunningAsync", client);
        int send = client.IndexOf("Http.SendAsync(", StringComparison.Ordinal);
        Assert.True(send >= 0);
        Assert.Equal(send, client.LastIndexOf("Http.SendAsync(", StringComparison.Ordinal));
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
