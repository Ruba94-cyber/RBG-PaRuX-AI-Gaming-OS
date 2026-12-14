using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoutedAgentCompletionTests
{
    private static readonly string DefaultPath = Path.GetFullPath("fixtures/default.gguf");
    private static readonly string DraftPath = Path.GetFullPath("fixtures/draft.gguf");
    private static readonly ExpectedPeerIdentity Peer = new(1234, 5678, Path.GetFullPath("llama-server.exe"));

    private static TextLaunchBinding Pool() => new(Peer, null,
        [new(DefaultPath, "pool-default", 1024, true) { ManualPinned = true }, new(DraftPath, "pool-draft", 1024, true)]);

    private static TextLaunchBinding Single(string path, string alias) => new(Peer,
        TextLaunchDescriptor.Create("text-vulkan", ["--model", path, "--alias", alias], null).Descriptor!);

    private const string Reply = """{"choices":[{"message":{"content":"Local draft only."}}]}""";

    private sealed class RecordingProvider(string fields) : HttpMessageHandler
    {
        public List<string> Aliases { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/v1/chat/completions", request.RequestUri!.AbsolutePath);
            using JsonDocument json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Aliases.Add(json.RootElement.GetProperty("model").GetString()!);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(Reply.Insert(1, fields), Encoding.UTF8, "application/json")
            };
        }
    }

    private static Task<CompletionResult> Run(string? path, TextLaunchBinding? launch,
        Func<TextLaunchBinding?> readLaunch, RecordingProvider provider, Action? retireAfterResponse = null)
    {
        return LlamaServerCompletionClient.CompleteOnRoutedLaunchAsync(path, launch, readLaunch, () => true,
            async (_, alias, stillCurrent, ct) =>
            {
                Assert.True(stillCurrent());
                using var client = new HttpClient(provider, disposeHandler: false);
                CompletionResult result = await LlamaServerCompletionClient.SendAsync(client, "http://127.0.0.1:1234",
                    alias, "Summarize craft materials.", "Write a draft about paper.", null, false,
                    requireModelEcho: true, ct);
                retireAfterResponse?.Invoke();
                return result;
            }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true, false, "pool-draft")]
    [InlineData(true, true, "pool-default")]
    [InlineData(false, false, "single-draft")]
    public async Task Uses_the_exact_selected_model_even_when_the_resident_default_differs(
        bool pool, bool selectDefault, string alias)
    {
        var launch = pool ? Pool() : Single(DraftPath, "single-draft");
        using var provider = new RecordingProvider($$""" "model": "{{alias}}", "error": null, """);
        CompletionResult result = await Run(selectDefault ? DefaultPath : DraftPath, launch, () => launch, provider);
        Assert.True(result.Success);
        Assert.Equal("Local draft only.", result.Content);
        Assert.Equal(alias, Assert.Single(provider.Aliases));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("missing")]
    [InlineData("other-file")]
    [InlineData("ambiguous")]
    [InlineData("unknown")]
    [InlineData("after")]
    public async Task Refuses_wrong_or_replaced_launch_without_falling_back(string scenario)
    {
        TextLaunchBinding launch = Pool();
        TextLaunchBinding? current = scenario switch
        {
            "before" => Pool(),  // Same entries, different publication.
            "missing" => null,
            _ => launch
        };
        if (scenario == "ambiguous")
        {
            launch = new(Peer, null, [new(DraftPath, "one", 0, true), new(DraftPath, "two", 0, false)]);
            current = launch;
        }
        if (scenario == "unknown")
        {
            launch = new(Peer, null);
            current = launch;
        }
        using var provider = new RecordingProvider(""" "model": "pool-draft", """);
        CompletionResult result = await Run(scenario == "other-file" ? Path.GetFullPath("fixtures/other.gguf") : DraftPath,
            launch, () => current, provider, scenario == "after" ? () => current = Pool() : null);
        Assert.False(result.Success);
        Assert.Null(result.Content);
        Assert.Equal(scenario == "after" ? 1 : 0, provider.Aliases.Count);
    }

    [Fact]
    public async Task Refuses_oversized_routed_reply_even_when_the_alias_matches()
    {
        var launch = Pool();
        using var provider = new RecordingProvider(
            "\"model\":\"pool-draft\",\"padding\":\"" + new string('x', 256 * 1024) + "\",");
        CompletionResult result = await Run(DraftPath, launch, () => launch, provider);
        Assert.False(result.Success);
        Assert.Null(result.Content);
        Assert.Equal("pool-draft", Assert.Single(provider.Aliases));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""" "model": "pool-default", """)]
    [InlineData(""" "model": "pool-draft", "Model": "pool-default", """)]
    [InlineData(""" "model": "pool-draft", "error": {"message":"no"}, """)]
    public async Task Refuses_unconfirmed_provider_reply_without_retry(string replyFields)
    {
        var launch = Pool();
        using var provider = new RecordingProvider(replyFields);
        CompletionResult result = await Run(DraftPath, launch, () => launch, provider);
        Assert.False(result.Success);
        Assert.Null(result.Content);
        Assert.Equal("pool-draft", Assert.Single(provider.Aliases));
    }
}
