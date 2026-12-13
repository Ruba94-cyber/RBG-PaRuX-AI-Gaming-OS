using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoExactFileSearchWiringTests
{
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
        Assert.Contains("graph.BrowseSavedSymbols(key, query, read.Token, request.ExactRelativePath, filterFile)", body);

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
