using System.Net;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HuggingFaceGeneralChatPipelineTests
{
    [Theory]
    [InlineData("feature-extraction", false)]
    [InlineData("sentence-similarity", false)]
    [InlineData("text-ranking", false)]
    [InlineData("text-generation", true)]
    [InlineData("text2text-generation", true)]
    [InlineData("conversational", true)]
    [InlineData("future-task", true)]
    public async Task Official_metadata_keeps_the_exact_declaration_and_globally_visible_publisher_pin(string pipeline, bool chat)
    {
        using var http = new HttpClient(new FixtureHandler($""" "pipeline_tag":"{pipeline}", """));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        ModelDiscoveryCandidate row = Assert.Single(await provider.DiscoverExplicitAsync(["org/model"], default));
        Assert.Equal(pipeline, row.DeclaredPipelineTag);
        Assert.True(row.PublicUngatedVerified);
        Assert.Equal(new string('b', 64), row.DeclaredSha256);
        Assert.Equal(chat, GeneralChatPublisherPipeline.AllowsGeneralChat(row.DeclaredPipelineTag));
    }

    [Theory]
    [InlineData(""" "Pipeline_Tag":"feature-extraction", """)]
    [InlineData(""" "pipeline_tag":"feature-extraction","Pipeline_Tag":"text-generation", """)]
    [InlineData(""" "pipeline_tag":"feature-extraction","pipeline_tag":"text-generation", """)]
    [InlineData(""" "pipeline_tag":"FEATURE-EXTRACTION", """)]
    [InlineData(""" "pipeline_tag":" feature-extraction ", """)]
    [InlineData(""" "pipeline_tag":[], """)]
    public async Task Noncanonical_public_feed_cannot_hide_task_metadata_as_omitted(string fragment)
    {
        using var http = new HttpClient(new FixtureHandler(fragment));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        ModelDiscoveryFetchException refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
            () => provider.DiscoverExplicitAsync(["org/model"], default));
        Assert.Contains(refusal.Code, new[] { "invalid_feed", "invalid_repository_details" });
        var independent = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal("org/independent", independent.RepoId);
        Assert.Null(independent.DeclaredPipelineTag);
        Assert.True(GeneralChatPublisherPipeline.AllowsGeneralChat(independent.DeclaredPipelineTag));
    }

    [Fact]
    public async Task Legacy_omission_and_explicit_null_keep_their_distinct_provider_contracts()
    {
        using var http = new HttpClient(new FixtureHandler(""" "pipeline_tag":null, """));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
            () => provider.DiscoverExplicitAsync(["org/model"], default));
        Assert.Equal("invalid_repository_details", refusal.Code);
        var omitted = Assert.Single(await provider.DiscoverExplicitAsync(["org/independent"], default));
        Assert.Null(omitted.DeclaredPipelineTag);

        var broad = await provider.DiscoverAsync(default);
        Assert.Equal(2, broad.Count);
        Assert.All(broad, row =>
        {
            Assert.Null(row.DeclaredPipelineTag);
            Assert.True(GeneralChatPublisherPipeline.AllowsGeneralChat(row.DeclaredPipelineTag));
            Assert.Contains("trending", row.DiscoveryCohorts);
        });
    }

    [Fact]
    public void Known_task_refusal_reaches_the_existing_explanation_without_retry_or_uncertainty()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([root.FullName, "src", .. parts]));

        string wire = Read("PaRuX.Server", "CandidateColdDiagnosticWire.cs");
        Assert.Contains("Results.Conflict(new { error = GeneralChatPublisherPipeline.EvaluationRefusal })", wire);
        string client = Read("PaRuX.App", "Services", "ModelDownloadClient.cs");
        Assert.Contains("or GeneralChatPublisherPipeline.EvaluationRefusal", client);
        string simple = Read("PaRuX.App", "Services", "SimpleCandidateEvaluation.cs");
        Assert.Contains("or GeneralChatPublisherPipeline.EvaluationRefusal))\n            return new(null, reply.Error);",
            simple.Replace("\r\n", "\n", StringComparison.Ordinal));
        string cold = Read("PaRuX.App", "Services", "ColdCandidateDiagnostic.cs");
        Assert.Contains("or GeneralChatPublisherPipeline.EvaluationRefusal", cold);
        string view = Read("PaRuX.App", "Views", "ModelHubView.cs");
        Assert.Contains("No evaluation started: the publisher's declared task for this model is not compatible with General Chat.", view);
    }

    private sealed class FixtureHandler(string fragment) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(path switch
                {
                    "/api/models" => """[{"id":"org/model"},{"id":"org/independent"}]""",
                    "/api/models/org/model" => Details("org/model", fragment),
                    "/api/models/org/independent" => Details("org/independent", ""),
                    _ => throw new InvalidOperationException("Unexpected canned route.")
                }, Encoding.UTF8, "application/json")
            });
        }

        private static string Details(string repository, string fields) => $$$"""
            {"id":"{{{repository}}}",{{{fields}}}"sha":"{{{new string('a', 40)}}}","private":false,"gated":false,
             "cardData":{"license":"MIT"},"siblings":[{"rfilename":"model.gguf","size":1234,
             "lfs":{"sha256":"{{{new string('b', 64)}}}","size":1234}}]}
            """;
    }
}
