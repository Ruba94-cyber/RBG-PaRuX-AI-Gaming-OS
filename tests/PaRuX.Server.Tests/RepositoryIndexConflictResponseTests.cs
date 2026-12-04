using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepositoryIndexConflictResponseTests
{
    [Theory]
    [InlineData("witness", "repository_index_projection_protected", "Keep the existing index")]
    [InlineData("sync", "semantic_index_fresh_intent_reserved", "Keep its registration")]
    [InlineData("registration", "semantic_index_fresh_intent_reserved", "Keep its registration")]
    public async Task Protected_repository_conflicts_have_stable_redacted_http_bodies(
        string failure, string code, string guidance)
    {
        const string scope = "repo-index:/fixture/private-scope::";
        const string uri = "https://fixture.invalid/private-repository";
        const string token = "fixture-token-private";
        Exception exception = failure switch
        {
            "witness" => new RepoIndexService.ProtectedRepoProjectionException(),
            "sync" => new SemanticIndexV2Service.FreshIntentOwnsLegacySyncException(),
            _ => new SemanticIndexV2Service.FreshIntentOwnsRegistrationException()
        };
        exception.Data["Scope"] = scope;
        exception.Data["RepositoryUri"] = uri;
        exception.Data["Token"] = token;
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/fixture/private-scope";
        context.Request.QueryString = QueryString.Create("repository", uri);
        context.Request.Headers["X-PaRuX-Token"] = token;
        context.Response.Body = body;

        IResult result = Assert.IsAssignableFrom<IResult>(ProductV2Endpoints.RepositoryIndexConflict(exception));
        await result.ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        string response = Encoding.UTF8.GetString(body.ToArray());
        using var json = JsonDocument.Parse(response);
        Assert.Equal(2, json.RootElement.EnumerateObject().Count());
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        Assert.Contains(guidance, json.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(scope, response, StringComparison.Ordinal);
        Assert.DoesNotContain("private-scope", response, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, response, StringComparison.Ordinal);
        Assert.DoesNotContain(token, response, StringComparison.Ordinal);
    }

    [Fact]
    public void Unrelated_io_cancellation_and_superseded_sync_are_not_mapped_by_the_protection_filter()
    {
        Assert.Null(ProductV2Endpoints.RepositoryIndexConflict(new IOException("ordinary IO")));
        Assert.Null(ProductV2Endpoints.RepositoryIndexConflict(new OperationCanceledException()));
        Assert.Null(ProductV2Endpoints.RepositoryIndexConflict(new SemanticIndexV2Service.SyncSupersededException()));
    }
}
