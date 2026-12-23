using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaProviderDurationTests
{
    private const string Pair = """" "timings":{"prompt_ms":0,"predicted_ms":1.123456} """";
    private const string BufferedChoice = """{"message":{"role":"assistant","content":"visible"},"finish_reason":"stop","index":0}""";
    private const string Partial = """{"id":"turn-1","model":"native","choices":[{"index":0,"delta":{"content":"visible"}}]}""";
    private const string Stop = """{"id":"turn-1","model":"native","choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""";
    private const string Usage = """{"id":"turn-1","model":"native","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}""";
    private static readonly MethodInfo Pump = typeof(LocalApiServerService).GetMethod(
        "PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false, "stop", Pair, 1_123_456L)]
    [InlineData(true, "stop", Pair, 1_123_456L)]
    [InlineData(false, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":9223372036854.775807} """", long.MaxValue)]
    [InlineData(false, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":9223372036854.775808} """", null)]
    [InlineData(true, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":-0.01} """", null)]
    [InlineData(true, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":1e300} """", null)]
    [InlineData(false, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":"1"} """", null)]
    [InlineData(false, "stop", """" "timings":{"prompt_ms":0} """", null)]
    [InlineData(true, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":1,"Predicted_ms":1} """", null)]
    [InlineData(false, "stop", Pair + "," + Pair, null)]
    [InlineData(true, "stop", """" "timings":{"prompt_ms":0,"predicted_ms":1,"bad\ud800":1} """", null)]
    [InlineData(true, "stop", "", null)]
    [InlineData(false, "length", Pair, null)]
    public void Buffered_projects_only_the_exact_successful_provider_pair(
        bool generate, string reason, string durationFields, long? decode)
    {
        string body = "{\"choices\":[" + BufferedChoice.Replace("stop", reason, StringComparison.Ordinal) + "]"
            + (durationFields.Length == 0 ? "" : "," + durationFields) + "}";
        using var native = JsonDocument.Parse(OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            "parux-chat", "now", body, generate, false, false, null, null, OllamaStructuredFormat.None));
        Assert.Equal("visible", Content(native.RootElement, generate));
        AssertMetrics(native.RootElement, decode);
    }

    [Theory]
    [InlineData(false, "stop", true, 1_123_456L)]
    [InlineData(true, "stop", true, 1_123_456L)]
    [InlineData(false, "usage", true, 1_123_456L)]
    [InlineData(true, "usage", true, 1_123_456L)]
    [InlineData(true, "usage", false, null)]
    [InlineData(false, "stop", false, null)]
    [InlineData(true, "early", true, null)]
    [InlineData(false, "missing", true, null)]
    [InlineData(true, "no-stop", true, null)]
    [InlineData(false, "wrong-id", true, null)]
    [InlineData(true, "wrong-model", true, null)]
    [InlineData(false, "missing-id", true, null)]
    [InlineData(true, "duplicate-timing", true, null)]
    [InlineData(false, "double-location", true, null)]
    [InlineData(true, "another-choice", true, null)]
    [InlineData(false, "overflow", true, null)]
    [InlineData(true, "timings-not-json-object", true, null)]
    [InlineData(false, "late-timing-only", true, null)]
    [InlineData(true, "late-malformed-timing-only", true, null)]
    [InlineData(false, "later-usage", true, null)]
    [InlineData(true, "extra-usage-before-timed", true, null)]
    [InlineData(true, "stop-then-one-usage", true, 1_123_456L)]
    public async Task Stream_publishes_only_the_same_completion_final_pair(
        bool generate, string shape, bool done, long? decode)
    {
        string first = shape == "early" ? Add(Partial, Pair) : Partial;
        string stop = shape is "stop" or "double-location" or "another-choice"
            or "late-timing-only" or "late-malformed-timing-only" or "stop-then-one-usage"
            ? Add(Stop, Pair) : Stop;
        if (shape == "no-stop") stop = Stop.Replace("stop", "length", StringComparison.Ordinal);
        string? usage = shape switch
        {
            "usage" or "no-stop" or "double-location" or "later-usage" => Add(Usage, Pair),
            "stop-then-one-usage" or "extra-usage-before-timed" => Usage,
            "late-timing-only" => Add("""{"id":"turn-1","model":"native","choices":[]}""", Pair),
            "late-malformed-timing-only" => """{"id":"turn-1","model":"native","timings":{"prompt_ms":0,"predicted_ms":"wrong"}}""",
            "wrong-id" => Add(Usage.Replace("turn-1", "turn-2", StringComparison.Ordinal), Pair),
            "wrong-model" => Add(Usage.Replace("native", "other", StringComparison.Ordinal), Pair),
            "missing-id" => Add(Usage.Replace("\"id\":\"turn-1\",", "", StringComparison.Ordinal), Pair),
            "duplicate-timing" => Add(Usage, Pair + "," + Pair),
            "overflow" => Add(Usage, """" "timings":{"prompt_ms":0,"predicted_ms":9999999999999} """"),
            "timings-not-json-object" => Add(Usage, """" "timings":[] """"),
            "another-choice" => Stop,
            _ => null
        };
        string wire = Event(first) + Event(stop) + (usage is null ? "" : Event(usage))
            + (shape == "later-usage" ? Event(Usage)
                : shape == "extra-usage-before-timed" ? Event(Add(Usage, Pair)) : "")
            + (done ? Event("[DONE]") : "");
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "parux-chat", generate);
        using var input = new StringContent(wire, Encoding.UTF8, "text/event-stream");
        await (Task)Pump.Invoke(null, new object[] { input, translator, "parux-chat", true, CancellationToken.None })!;
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var visible = JsonDocument.Parse(lines[0]);
        Assert.Equal("visible", Content(visible.RootElement, generate));
        AssertMetrics(visible.RootElement, null);
        using var final = JsonDocument.Parse(lines[1]);
        Assert.True(final.RootElement.GetProperty("done").GetBoolean());
        AssertMetrics(final.RootElement, decode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Native_handler_returns_durations_to_chat_and_generate_clients(bool generate, bool stream)
    {
        var route = typeof(OllamaCompatibilityEndpoints).GetMethod("AnswerAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var transport = new InertCompletion(stream);
        using var provider = new HttpClient(transport);
        var runtime = new LocalRuntimeService(new HostingEnvironment { EnvironmentName = "Testing" },
            new LocalAiProcessManager(), new ExternalTextProviderService());
        var gateway = new LocalApiServerService(runtime, new FakeRoleRouter { Succeed = true }, provider, ownsRuntime: () => true);
        using var destination = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = destination;
        string request = JsonSerializer.Serialize(generate
            ? (object)new { model = "parux-main", prompt = "First", stream }
            : new { model = "parux-main", messages = new[] { new { role = "user", content = "First" } }, stream });

        var clock = new SteppingClock();
        var duration = OllamaRequestDuration.Start(clock);
        clock.Now += 2_500;
        await Assert.IsAssignableFrom<Task>(route.Invoke(null,
            [request, context.Response, gateway, generate, CancellationToken.None, duration]));

        Assert.Equal(1, transport.Calls);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        string[] lines = Encoding.UTF8.GetString(destination.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(stream ? 2 : 1, lines.Length);
        using var answer = JsonDocument.Parse(lines[0]);
        Assert.Equal("visible", Content(answer.RootElement, generate));
        using var final = JsonDocument.Parse(lines[^1]);
        // The handler's own elapsed time is reported on the confirmed terminal only,
        // never on an earlier streamed frame and never as a load duration.
        if (stream) AssertMetrics(answer.RootElement, null);
        AssertMetrics(final.RootElement, 1_123_456, total: 2_500_000);
    }

    private sealed class SteppingClock : TimeProvider
    {
        internal long Now = 1;
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => Now;
    }

    private sealed class InertCompletion(bool stream) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            string wire = stream
                ? Event(Partial) + Event(Stop) + Event(Add(Usage, Pair)) + Event("[DONE]")
                : "{\"choices\":[" + BufferedChoice + "]," + Pair + "}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wire, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
            });
        }
    }

    private static string Content(JsonElement frame, bool generate) => generate
        ? frame.GetProperty("response").GetString()!
        : frame.GetProperty("message").GetProperty("content").GetString()!;
    private static string Add(string json, string fields) => json[..^1] + "," + fields + "}";
    private static string Event(string json) => "data: " + json + "\n\n";

    private static void AssertMetrics(JsonElement frame, long? decode, long? total = null)
    {
        if (total is long elapsed) Assert.Equal(elapsed, frame.GetProperty("total_duration").GetInt64());
        else Assert.False(frame.TryGetProperty("total_duration", out _));
        Assert.False(frame.TryGetProperty("load_duration", out _));
        if (decode is long expected)
        {
            Assert.Equal(0L, frame.GetProperty("prompt_eval_duration").GetInt64());
            Assert.Equal(expected, frame.GetProperty("eval_duration").GetInt64());
        }
        else
        {
            Assert.False(frame.TryGetProperty("prompt_eval_duration", out _));
            Assert.False(frame.TryGetProperty("eval_duration", out _));
        }
    }
}
