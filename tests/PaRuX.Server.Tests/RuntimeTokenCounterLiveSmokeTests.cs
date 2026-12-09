using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>Opt-in diagnostic for an explicitly started, local llama-server fixture.
/// It neither starts a model nor substitutes for Windows managed-ownership or live MCP acceptance.</summary>
public sealed class RuntimeTokenCounterLiveSmokeTests(ITestOutputHelper output)
{
    internal const string PortVariable = "PARUX_LLAMA_SMOKE_PORT";
    internal const string KeyFileVariable = "PARUX_LLAMA_SMOKE_KEY_FILE";
    private const string Alias = "parux-fixture";

    public sealed class LiveNumericLoopbackFactAttribute : FactAttribute
    {
        public LiveNumericLoopbackFactAttribute()
        {
            if (Environment.GetEnvironmentVariable(PortVariable) is null ||
                Environment.GetEnvironmentVariable(KeyFileVariable) is null)
                Skip = "NOT RUN: requires an explicitly started authenticated loopback llama-server fixture.";
        }
    }

    [LiveNumericLoopbackFact]
    public async Task RealLlamaTokenizerAndRenderedPromptCountsMatchGeneration()
    {
        Assert.True(int.TryParse(Environment.GetEnvironmentVariable(PortVariable), NumberStyles.None,
            CultureInfo.InvariantCulture, out int port) && port is >= 1024 and <= 65535,
            "The live fixture needs an explicit nonprivileged local port.");
        string endpoint = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        string key = ReadFixtureKey();
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 32 * 1024
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(32));
        CancellationToken ct = deadline.Token;
        var counter = new RuntimeTokenCounter(http);
        string[] texts = ["A pear and an orange.", "Caffè e tè. The label reads λ and 42.", "One line.\nTwo lines.\nA third line."];
        var prepared = await counter.PrepareWithBasisAsync(endpoint, Alias, texts, ct, explicitModelPath: null);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);
        var observed = new List<int>();
        foreach (string text in texts)
        {
            using var response = await http.PostAsJsonAsync(endpoint + "/tokenize", new { content = text, with_pieces = false }, ct);
            response.EnsureSuccessStatusCode();
            using JsonDocument data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var tokens = data.RootElement.GetProperty("tokens").EnumerateArray().ToArray();
            Assert.NotEmpty(tokens);
            Assert.All(tokens, token => Assert.True(token.TryGetInt32(out int id) && id >= 0));
            Assert.Equal(tokens.Length + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, prepared.Count(text));
            observed.Add(tokens.Length);
        }
        output.WriteLine($"Tokenizer IDs: {string.Join(", ", observed)}; planning overhead: +{RuntimeTokenCounter.PerMessageTemplateOverheadTokens}.");

        var payload = JsonNode.Parse("""
            {"model":"parux-fixture","temperature":0,"max_tokens":5,"stream":false,
             "messages":[{"role":"system","content":"Answer very briefly."},{"role":"user","content":"Reply with the word pear."}]}
            """)!.AsObject();
        int? measured = await counter.CountRenderedChatPromptCoreAsync(endpoint, payload, ct);
        Assert.True(measured > 0, "The fixture must support the rendered chat input-token endpoint.");
        using var completion = await http.PostAsJsonAsync(endpoint + "/v1/chat/completions", payload, ct);
        completion.EnsureSuccessStatusCode();
        using JsonDocument result = JsonDocument.Parse(await completion.Content.ReadAsByteArrayAsync(ct));
        var usage = result.RootElement.GetProperty("usage");
        int prompt = usage.GetProperty("prompt_tokens").GetInt32();
        int generated = usage.GetProperty("completion_tokens").GetInt32();
        int total = usage.GetProperty("total_tokens").GetInt32();
        string? textResult = result.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        Assert.False(string.IsNullOrEmpty(textResult));
        Assert.InRange(generated, 1, 5);
        Assert.Equal(prompt + generated, total);
        Assert.Equal(prompt, measured);
        output.WriteLine($"Exact rendered/input count: {prompt}; generated: {generated}; total: {total}.");
    }

    internal static string ReadFixtureKey()
    {
        string? path = Environment.GetEnvironmentVariable(KeyFileVariable);
        Assert.True(path is not null && Path.IsPathFullyQualified(path), "Use a private fixture credential file.");
        using FileStream file = File.OpenRead(path!);
        Span<byte> data = stackalloc byte[257];
        int count = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        Assert.True(count is > 0 and <= 256, "The private fixture credential file is invalid.");
        string value = System.Text.Encoding.ASCII.GetString(data[..count]).Trim();
        Assert.True(value.Length is >= 16 and <= 128 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
            "The private fixture credential file is invalid.");
        return value;
    }
}
