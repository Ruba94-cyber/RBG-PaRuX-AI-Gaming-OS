using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Server;
using PaRuX.Server.Orchestration;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>Real provider through the Core Ollama transport in a private test host.
/// Route selection is explicitly supplied by the fixture; managed ownership and native
/// SDK/device acceptance are separate gates.</summary>
public sealed class OllamaRealRuntimeSmokeTests(ITestOutputHelper output)
{
    [RuntimeTokenCounterLiveSmokeTests.LiveNumericLoopbackFact]
    public async Task RealLlamaGenerationCrossesBufferedAndStreamedOllamaRoutes()
    {
        Assert.True(int.TryParse(Environment.GetEnvironmentVariable(RuntimeTokenCounterLiveSmokeTests.PortVariable),
            NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1024 and <= 65535,
            "The live fixture needs an explicit nonprivileged local port.");
        using var portScope = LocalAiPaths.UseTextPortForTests(port);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 32 * 1024
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            RuntimeTokenCounterLiveSmokeTests.ReadFixtureKey());

        var router = new FakeRoleRouter { Succeed = true };
        using var root = new ApiSecurityTests.PaRuXFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IRoleRouter>();
            services.AddSingleton<IRoleRouter>(router);
            services.RemoveAll<LocalApiServerService>();
            services.AddSingleton(services => new LocalApiServerService(
                services.GetRequiredService<LocalRuntimeService>(), router, http, ownsRuntime: () => true));
        }));

        using var client = factory.CreateClient();
        client.MaxResponseContentBufferSize = 32 * 1024;
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(32));
        string fixturePrompt = "Reply with the word pear.";
        var messages = new[] { new { role = "user", content = fixturePrompt } };
        var options = new { num_predict = 5, temperature = 0 };
        CancellationToken ct = deadline.Token;

        using var buffered = await client.PostAsJsonAsync("/api/chat",
            new { model = "parux-main", messages, options, stream = false }, ct);
        buffered.EnsureSuccessStatusCode();
        using JsonDocument result = JsonDocument.Parse(await buffered.Content.ReadAsByteArrayAsync(ct));
        var one = result.RootElement;
        Assert.True(one.GetProperty("done").GetBoolean());
        Assert.Equal("parux-main", one.GetProperty("model").GetString());
        Assert.False(string.IsNullOrEmpty(one.GetProperty("message").GetProperty("content").GetString()));
        int prompt = one.GetProperty("prompt_eval_count").GetInt32();
        int completion = one.GetProperty("eval_count").GetInt32();
        Assert.True(prompt > 0);
        Assert.InRange(completion, 1, 5);

        using var streamed = await client.PostAsJsonAsync("/api/chat",
            new { model = "parux-main", messages, options, stream = true }, ct);
        streamed.EnsureSuccessStatusCode();
        Assert.Equal("application/x-ndjson", streamed.Content.Headers.ContentType?.MediaType);
        string ndjson = await streamed.Content.ReadAsStringAsync(ct);
        string[] lines = ndjson.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.InRange(lines.Length, 2, 20);
        bool visibleOutput = false;
        for (int i = 0; i < lines.Length - 1; i++)
        {
            using JsonDocument chunk = JsonDocument.Parse(lines[i]);
            Assert.False(chunk.RootElement.GetProperty("done").GetBoolean());
            Assert.Equal("parux-main", chunk.RootElement.GetProperty("model").GetString());
            visibleOutput |= !string.IsNullOrEmpty(chunk.RootElement.GetProperty("message").GetProperty("content").GetString());
        }
        Assert.True(visibleOutput, "The real fixture must yield visible content before native completion.");

        using JsonDocument finished = JsonDocument.Parse(lines[^1]);
        var end = finished.RootElement;
        Assert.True(end.GetProperty("done").GetBoolean());
        Assert.Equal("parux-main", end.GetProperty("model").GetString());
        Assert.Equal(prompt, end.GetProperty("prompt_eval_count").GetInt32());
        Assert.InRange(end.GetProperty("eval_count").GetInt32(), 1, 5);
        output.WriteLine($"Buffered input/output: {prompt}/{completion}; streamed exact input/output: {end.GetProperty("prompt_eval_count").GetInt32()}/{end.GetProperty("eval_count").GetInt32()}.");
    }
}
