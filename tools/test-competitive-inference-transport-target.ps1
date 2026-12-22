[CmdletBinding()]
param(
    [string]$Source = (Join-Path $PSScriptRoot '../scripts/benchmark-competitive-inference.ps1'),
    [switch]$VerifyProductionCompiler
)
$ErrorActionPreference = 'Stop'
# Test the selected producer's exact workload definitions. An older
# comparator may still define them inline.
$workloadSource = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Source))) 'competitive-inference-workload.ps1'
if (Test-Path -LiteralPath $workloadSource -PathType Leaf) { . $workloadSource }
Set-StrictMode -Version Latest

# Compile the production transport without executing the campaign entrypoint.
# Every request below uses an in-memory handler; no listener or provider is used.
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ('Benchmark source parse failed: ' + $errors[0].Message) }
if ($VerifyProductionCompiler) {
    $compiler = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and
            $node.Extent.Text.StartsWith("if (-not ('PaRuXCompetitiveHttpBench'", [StringComparison]::Ordinal)
    }, $false)
    if ($null -eq $compiler -or ('PaRuXCompetitiveHttpBench' -as [type])) {
        throw 'Run this production compiler check in a fresh PowerShell process.'
    }
    . ([scriptblock]::Create($compiler.Extent.Text))
    if (-not ('PaRuXBenchmarkRequest' -as [type]) -or -not ('PaRuXCompetitiveHttpBench' -as [type])) {
        throw 'The benchmark transport did not compile.'
    }
    Write-Host 'PASS production transport compiler in a fresh shell. No request issued.'
    return
}
$literal = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Value.Contains('public sealed class PaRuXBenchResult')
}, $true)
if ($null -eq $literal) { throw 'Benchmark transport type not found.' }

$fixture = @'
public static class PaRuXCompetitiveTargetFixture
{
    private sealed class ProbeContent : HttpContent
    {
        private readonly string payload;
        public ProbeContent(string payload = "private redirect body") { this.payload = payload; }
        public int Reads { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext context)
        {
            Reads++;
            byte[] data = Encoding.UTF8.GetBytes(payload);
            return stream.WriteAsync(data, 0, data.Length);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class PendingStreamContent : HttpContent
    {
        private readonly TaskCompletionSource<Stream> source = new TaskCompletionSource<Stream>();
        public int Requests { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            Requests++;
            return source.Task;
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) =>
            CreateContentReadStreamAsync();

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext context) =>
            throw new InvalidOperationException("The response stream must not be materialized.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class PendingReadStream : MemoryStream
    {
        private readonly TaskCompletionSource<int> source = new TaskCompletionSource<int>();
        public int Reads { get; private set; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Reads++;
            return source.Task;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            Reads++;
            return new ValueTask<int>(source.Task);
        }
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage response;
        public FixtureHandler(HttpResponseMessage response) { this.response = response; }
        public string RequestedUri { get; private set; }
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            RequestedUri = request.RequestUri.AbsoluteUri;
            return Task.FromResult(response);
        }
    }

    private sealed class PreparedProbe : HttpMessageHandler
    {
        public string Body;
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Body = await request.Content.ReadAsStringAsync(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        }
    }

    public static bool PreparedFixtureUsesExactBody(string scenario)
    {
        const string fixture = "Public synthetic fixture è";
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fixture))).ToLowerInvariant();
        const string canonical = "{\"model\":\"fixture\",\"stream\":true,\"stream_options\":{\"include_usage\":true},"
            + "\"temperature\":0,\"max_tokens\":512,\"messages\":[{\"role\":\"user\",\"content\":\"Public synthetic fixture è\"}]}";
        string body = canonical;
        string expectedDigest = digest;
        switch (scenario)
        {
            case "escaped": body = canonical.Replace("è", "\\u00e8"); break;
            case "wrong-message": body = canonical.Replace("Public synthetic fixture", "Other synthetic fixture"); break;
            case "wrong-digest": expectedDigest = new string('f', 64); break;
            case "wrong-model": body = canonical.Replace("\"fixture\"", "\"another\""); break;
            case "wrong-output-cap": body = canonical.Replace("512", "128"); break;
            case "duplicate-messages": body = canonical.Insert(1, "\"messages\":[],"); break;
            case "extra-system": body = canonical.Replace("[{", "[{\"role\":\"system\",\"content\":\"a\"},{"); break;
            case "noncanonical-message": body = canonical.Replace("\"content\"", "\"Content\""); break;
            case "sampling-drift": body = canonical.Replace("\"temperature\":0", "\"temperature\":0.1"); break;
        }

        bool accepted = scenario == "canonical" || scenario == "escaped";
        var handler = new PreparedProbe();
        using (var client = new HttpClient(handler))
        {
            try
            {
                var prepared = PaRuXBenchmarkRequest.PrepareScheduled(body, fixture, expectedDigest, "fixture", 512);
                var result = PaRuXCompetitiveHttpBench.RunPrepared(client, "http://fixture.invalid/v1/chat/completions",
                    prepared, 1, 5, 8192, "fixture", null);
                return accepted && handler.Requests == 1 && handler.Body == body && result.Length == 1
                    && result[0].PromptContentSha256 == digest && !result[0].Success;
            }
            catch (InvalidDataException ex)
            {
                return !accepted && handler.Requests == 0 && !ex.Message.Contains("Public synthetic", StringComparison.Ordinal);
            }
        }
    }

    public static bool ProductionDisablesRedirects()
    {
        var factory = typeof(PaRuXCompetitiveHttpBench).GetMethod("CreateDirectHandler",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        if (factory == null) return false;
        using (var handler = (HttpClientHandler)factory.Invoke(null, null))
            return !handler.AllowAutoRedirect;
    }

    public static bool RefusesRedirect(int code)
    {
        var body = new ProbeContent();
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)code) { Content = body };
        response.Headers.Location = new Uri("https://redirect.invalid/private-target");
        var result = Invoke(response);
        return !result.Success && !result.Comparable && !result.VisibleTimingComplete
            && result.ResponseModelEvidence == "missing" && result.WinnerCompletionTokens == 0
            && result.Error == "HTTP " + code + ": benchmark redirect not followed"
            && result.InconclusiveReason == "configured benchmark target returned a redirect; no alternate target was contacted"
            && body.Reads == 0;
    }

    public static bool RefusesErrorWithoutReadingBody(int code)
    {
        var body = new ProbeContent();
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)code) { Content = body };
        var result = Invoke(response);
        return !result.Success && !result.Comparable && !result.VisibleTimingComplete
            && result.ResponseModelEvidence == "missing" && result.WinnerCompletionTokens == 0
            && result.Error == "HTTP " + code + ": benchmark request failed"
            && result.InconclusiveReason == "configured benchmark target returned an HTTP error"
            && body.Reads == 0;
    }

    private const string ExactFrames =
            "data: {\"model\":\"fixture\",\"choices\":[{\"delta\":{\"content\":\"1\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\",2\"}}]}\n\n" +
            "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":3,\"total_tokens\":43," +
            "\"prompt_tokens_details\":{\"cached_tokens\":0}}}\n\n";

    public static bool DiagnosticsStaySeparate(string mode)
    {
        const string extension = "event: private-meter\ndata: {\"completion_tokens\":2147483648," +
            "\"prompt_tokens\":2147483648,\"reasoning_tokens\":2147483648,\"finish_reason\":\"length\"," +
            "\"reasoning_content\":\"fixture\",\"content\":\"unrelated\"}\n\n";
        string body;
        switch (mode)
        {
            case "strict": body = ExactFrames + extension; break;
            case "strict-finite":
                body = ExactFrames + extension.Replace("2147483648", "17");
                break;
            case "canonical-overflow":
                body = ExactFrames.Replace("\"completion_tokens\":3", "\"completion_tokens\":2147483648");
                break;
            case "canonical-reasoning-overflow":
                body = ExactFrames.Replace("\"cached_tokens\":0}}", "\"cached_tokens\":0}," +
                    "\"completion_tokens_details\":{\"reasoning_tokens\":2147483648}}");
                break;
            case "canonical-fraction":
                body = ExactFrames.Replace("\"completion_tokens\":3", "\"completion_tokens\":3.9");
                break;
            case "legacy-known":
                body = ExactFrames.Replace("\"model\":\"fixture\",", "");
                break;
            case "legacy-missing":
                body = ExactFrames.Substring(0, ExactFrames.LastIndexOf("data:", StringComparison.Ordinal));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        var content = new ProbeContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var result = Invoke(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        if (!result.Success || result.Error != null) return false;
        if (mode == "strict" || mode == "strict-finite")
            return HasComparableReceipt(result) && result.Comparable && result.FinishReason == "stop"
                && result.PromptTokens == 40 && result.CompletionTokens == 3 && result.TokenSource == "openai-usage"
                && result.OutputCharacters == 3 && !result.ReasoningObserved && result.ReasoningTokens == 0
                && result.TtftMs == result.WinnerFirstVisibleMs;
        if (result.VisibleTimingComplete || result.WinnerCompletionTokens != 0
            || result.WinnerCachedPromptTokens.HasValue || result.VerifiedFirstVisiblePrefixUtf8Bytes.HasValue)
            return false;
        if (mode == "legacy-known")
            return result.Comparable && result.TokenSource == "openai-usage"
                && result.PromptTokens == 40 && result.CompletionTokens == 3;
        if (mode == "canonical-reasoning-overflow")
            return !result.Comparable && result.InconclusiveReason == "legacy reasoning token count was outside the diagnostic range";
        return !result.Comparable && result.TokenSource != "openai-usage"
            && result.PromptTokens == 0 && result.CompletionTokens == 0;
    }

    private sealed class SplitStream : MemoryStream
    {
        private readonly byte[] tail;
        private readonly Task gate;
        private int tailPosition;
        public SplitStream(string head, string tail, Task gate) : base(Encoding.UTF8.GetBytes(head))
        {
            this.tail = Encoding.UTF8.GetBytes(tail);
            this.gate = gate;
        }

        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            int headCount = base.Read(buffer.Span);
            return headCount > 0 ? new ValueTask<int>(headCount) : ReadTailAsync(buffer, token);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        private async ValueTask<int> ReadTailAsync(Memory<byte> buffer, CancellationToken token)
        {
            await gate.WaitAsync(token);
            int count = Math.Min(buffer.Length, tail.Length - tailPosition);
            tail.AsMemory(tailPosition, count).CopyTo(buffer);
            tailPosition += count;
            return count;
        }
    }

    private sealed class BatchOverlapFixture : HttpMessageHandler
    {
        private readonly string scenario;
        private readonly TaskCompletionSource release =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;
        public BatchOverlapFixture(string scenario) { this.scenario = scenario; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri.AbsoluteUri != "https://fixture.invalid/v1/chat/completions")
                throw new InvalidOperationException("Unexpected fixture request.");
            int slot = Interlocked.Increment(ref Requests);
            if (slot > 1) release.TrySetResult();
            HttpContent content;
            if (slot > 1 || scenario == "sequential")
                content = new StringContent(ExactFrames, Encoding.UTF8, "text/event-stream");
            else
            {
                int boundary = scenario == "trailer-only"
                    ? ExactFrames.IndexOf("data: {\"choices\":[],\"usage\":", StringComparison.Ordinal)
                    : 0;
                content = new StreamContent(new SplitStream(ExactFrames.Substring(0, boundary),
                    ExactFrames.Substring(boundary), release.Task));
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    public static bool ObservesActualClientBatchOverlap(string scenario, bool expectOverlap)
    {
        const string prompt = "Public fixture.";
        const string body = "{\"model\":\"fixture\",\"stream\":true,\"stream_options\":{\"include_usage\":true},"
            + "\"temperature\":0,\"max_tokens\":512,\"messages\":[{\"role\":\"user\",\"content\":\"Public fixture.\"}]}";
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
        var prepared = PaRuXBenchmarkRequest.PrepareScheduled(body, prompt, digest, "fixture", 512);
        var handler = new BatchOverlapFixture(scenario);
        using var client = new HttpClient(handler);
        var rows = PaRuXCompetitiveHttpBench.RunPrepared(client, "https://fixture.invalid/v1/chat/completions",
            prepared, 2, 5, 40, "fixture", "1,2");
        if (handler.Requests != 2 || rows.Length != 2 || !rows.All(HasComparableReceipt)) return false;

        object Observation(PaRuXBenchResult row, string property) =>
            typeof(PaRuXBenchResult).GetProperty(property)?.GetValue(row);
        object batch = Observation(rows[0], "ClientBatchId");
        object extent = Observation(rows[0], "ClientBatchElapsedTicks");
        if (!(batch is string id) || string.IsNullOrEmpty(id) || !(extent is long elapsed) || elapsed <= 0 ||
            !Equals(batch, Observation(rows[1], "ClientBatchId")) || !Equals(extent, Observation(rows[1], "ClientBatchElapsedTicks")))
            return false;
        long latest = 0, earliestEnd = elapsed;
        foreach (var row in rows)
        {
            if (!(Observation(row, "ClientDispatchOffsetTicks") is long dispatch) ||
                !(Observation(row, "ClientLastVisibleOffsetTicks") is long visibleEnd) ||
                dispatch < 0 || visibleEnd <= dispatch || visibleEnd > elapsed)
                return false;
            latest = Math.Max(latest, dispatch);
            earliestEnd = Math.Min(earliestEnd, visibleEnd);
        }
        return (latest < earliestEnd) == expectOverlap;
    }

    private const int ResponseBudget = 4 * 1024 * 1024;

    private sealed class UnknownLengthProbeStream : MemoryStream
    {
        public UnknownLengthProbeStream(byte[] body) : base(body) { }
        public override bool CanSeek => false;
        public int Received { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            int read = base.Read(buffer.Span);
            Received += read;
            return new ValueTask<int>(read);
        }
    }

    private static bool BudgetRefused(PaRuXBenchResult result) =>
        !result.Success && !result.Comparable && !result.VisibleTimingComplete
        && result.WinnerCompletionTokens == 0
        && result.InconclusiveReason == "configured benchmark target exceeded the response byte budget"
        && result.Error == "Benchmark response exceeded 4194304 bytes.";

    public static bool DeclaredOversizeIsNeverRead()
    {
        var content = new ProbeContent(ExactFrames);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        content.Headers.ContentLength = ResponseBudget + 1;
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        return BudgetRefused(Invoke(response)) && content.Reads == 0;
    }

    public static bool UnknownLengthHasExactEnd(int extra)
    {
        byte[] body = new byte[ResponseBudget + extra];
        Array.Fill(body, (byte)'x');
        byte[] frames = Encoding.UTF8.GetBytes(ExactFrames);
        frames.CopyTo(body, 0);
        // A trailing unterminated SSE comment never changes the receipt.
        body[frames.Length] = (byte)':';
        using (var stream = new UnknownLengthProbeStream(body))
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            var result = Invoke(response);
            return extra == 0
                ? stream.Received == ResponseBudget && HasComparableReceipt(result)
                : stream.Received == ResponseBudget + 1 && BudgetRefused(result);
        }
    }

    public static bool ChecksEventStreamMediaType(string[] values, bool accepted)
    {
        var content = new ProbeContent(ExactFrames);
        foreach (string value in values)
            if (!content.Headers.TryAddWithoutValidation("Content-Type", value))
                throw new InvalidOperationException("The fixture could not set the raw header value.");
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        var result = Invoke(response);
        if (!accepted)
            return content.Reads == 0 && !result.Success && !result.Comparable
                && !result.VisibleTimingComplete && result.WinnerCompletionTokens == 0
                && result.InconclusiveReason == "configured benchmark target did not declare one event-stream response";
        return content.Reads == 1 && HasComparableReceipt(result);
    }

    public static bool ChecksStreamFraming(string name, bool accepted)
    {
        var content = new ProbeContent(ExactFrames);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        switch (name)
        {
            case "identity": content.Headers.TryAddWithoutValidation("Content-Encoding", "identity"); break;
            case "gzip": content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip"); break;
            case "multiple-identity":
                content.Headers.TryAddWithoutValidation("Content-Encoding", new[] { "identity", "identity" });
                break;
            case "chunked": response.Headers.TryAddWithoutValidation("Transfer-Encoding", "chunked"); break;
            case "chunked-and-length":
                response.Headers.TryAddWithoutValidation("Transfer-Encoding", "chunked");
                content.Headers.ContentLength = Encoding.UTF8.GetByteCount(ExactFrames);
                break;
            case "mixed-transfer": response.Headers.TryAddWithoutValidation("Transfer-Encoding", "gzip, chunked"); break;
            case "empty-transfer": response.Headers.TryAddWithoutValidation("Transfer-Encoding", ""); break;
            default: throw new InvalidOperationException("Unrecognized fixture.");
        }
        var result = Invoke(response);
        return accepted ? content.Reads == 1 && HasComparableReceipt(result)
            : content.Reads == 0 && !result.Success && !result.Comparable
                && !result.VisibleTimingComplete && result.WinnerCompletionTokens == 0
                && result.InconclusiveReason == "configured benchmark target declared incompatible stream framing";
    }

    public static bool RetainsDirectReceipt()
    {
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent(ExactFrames, Encoding.UTF8, "text/event-stream") };
        return HasComparableReceipt(Invoke(response));
    }

    private static bool HasComparableReceipt(PaRuXBenchResult result)
    {
        return result.Success && result.Comparable && result.VisibleTimingComplete && result.ExactVisibleOutput
            && result.ResponseModelEvidence == "matched" && result.WinnerFinishReason == "stop"
            && result.WinnerPromptTokens == 40 && result.WinnerCompletionTokens == 3
            && result.WinnerCachedPromptTokens == 0
            && result.VerifiedFirstVisiblePrefixUtf8Bytes == 1;
    }

    public static bool RetainsOnlyDiagnosticReceiptForSingleVisibleFrame()
    {
        const string frames =
            "data: {\"model\":\"fixture\",\"choices\":[{\"delta\":{\"content\":\"1,2\"}}]}\n\n" +
            "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":3,\"total_tokens\":43," +
            "\"prompt_tokens_details\":{\"cached_tokens\":0}}}\n\n";
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
        var result = Invoke(response);
        return result.Success && result.Comparable && result.ExactVisibleOutput
            && result.WinnerCompletionTokens == 3 && result.VerifiedFirstVisiblePrefixUtf8Bytes == null;
    }

    public static bool ChecksBodyEncoding(string mode, bool expected)
    {
        const string frames =
            "data: {\"model\":\"fixture\",\"metadata\":\"caffè\",\"choices\":[{\"delta\":{\"content\":\"1\"}}]}\r\n\r\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\",2\"},\"finish_reason\":\"stop\"}]}\r\n\r\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":3,\"total_tokens\":43," +
            "\"prompt_tokens_details\":{\"cached_tokens\":0}}}\r\n\r\n" +
            "data: [DONE]\r\n\r\n";
        byte[] body = Encoding.UTF8.GetBytes(frames);
        switch (mode)
        {
            case "utf8-bom":
                body = Encoding.UTF8.GetPreamble().Concat(body).ToArray();
                break;
            case "bad-metadata":
                int firstByte = Array.IndexOf(body, (byte)0xC3);
                if (firstByte < 0) throw new InvalidOperationException("The multibyte fixture is missing.");
                body[firstByte] = 0xFF;
                break;
            case "bad-tail":
                body = body.Concat(Encoding.UTF8.GetBytes(": diagnostic ")).Concat(new byte[] { 0xEF, 0xBB }).ToArray();
                break;
            case "utf16-bom":
                body = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(frames)).ToArray();
                break;
            case "utf8":
                break;
            default:
                throw new InvalidOperationException("Unrecognized fixture.");
        }
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var result = Invoke(response);
        return expected
            ? result.Success && result.VisibleTimingComplete && result.ExactVisibleOutput
                && result.WinnerCachedPromptTokens == 0 && result.WinnerCompletionTokens == 3
            : !result.Success && !result.VisibleTimingComplete && !result.Comparable && result.WinnerCompletionTokens == 0;
    }

    public static bool RefusesNonWholeSuccess(int statusCode, bool contentRange)
    {
        var content = new ProbeContent();
        if (contentRange)
            content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-19/200");
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)statusCode) { Content = content };
        var result = Invoke(response);
        return content.Reads == 0 && !result.Success && !result.Comparable
            && !result.VisibleTimingComplete && result.WinnerCompletionTokens == 0
            && result.InconclusiveReason == "configured benchmark target did not return a whole HTTP 200 response";
    }

    public static bool ChecksDeclaredLength(string mode, bool expected)
    {
        var content = new ProbeContent(ExactFrames);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        long count = Encoding.UTF8.GetByteCount(ExactFrames);
        switch (mode)
        {
            case "short": content.Headers.ContentLength = count - 1; break;
            case "long": content.Headers.ContentLength = count + 1; break;
            case "exact": content.Headers.ContentLength = count; break;
            case "invalid": content.Headers.TryAddWithoutValidation("Content-Length", "invalid"); break;
            case "duplicate":
                content.Headers.TryAddWithoutValidation("Content-Length", new[] { count.ToString(), count.ToString() });
                break;
            case "missing": break;
            default: throw new InvalidOperationException("Unrecognized fixture.");
        }
        var result = Invoke(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        if (expected) return HasComparableReceipt(result);
        return !result.Success && !result.Comparable && !result.VisibleTimingComplete
            && result.WinnerCompletionTokens == 0
            && (mode != "invalid" && mode != "duplicate" || content.Reads == 0);
    }

    public static bool ContentStreamAcquisitionIsBounded()
    {
        var content = new PendingStreamContent();
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        return DeadlineRefuses(response) && content.Requests == 1;
    }

    public static bool ContentLineReadIsBounded()
    {
        var stream = new PendingReadStream();
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return DeadlineRefuses(response) && stream.Reads == 1;
    }

    private static bool DeadlineRefuses(HttpResponseMessage response)
    {
        Task<PaRuXBenchResult> run = InvokeAsync(response, 1);
        // Keep the broken baseline replay bounded even when content never completes.
        if (Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(4))).GetAwaiter().GetResult() != run)
        {
            response.Dispose();
            return false;
        }
        var result = run.GetAwaiter().GetResult();
        return !result.Success && !result.Comparable && !result.VisibleTimingComplete
            && result.WinnerCompletionTokens == 0 && result.Error == "Timed out/cancelled after 1 seconds.";
    }

    private static PaRuXBenchResult Invoke(HttpResponseMessage response) =>
        InvokeAsync(response, 30).GetAwaiter().GetResult();

    private static async Task<PaRuXBenchResult> InvokeAsync(HttpResponseMessage response, int timeoutSeconds)
    {
        const string target = "https://fixture.invalid/v1/chat/completions";
        var fixture = new FixtureHandler(response);
        using (var client = new HttpClient(fixture))
        {
            var method = typeof(PaRuXCompetitiveHttpBench).GetMethod("RunOne",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            object[] args = { client, target, "{}", timeoutSeconds, 40, "fixture", "1,2" };
            if (method.GetParameters().Length == 8) args = args.Append(Stopwatch.GetTimestamp()).ToArray();
            var task = (Task<PaRuXBenchResult>)method.Invoke(null, args);
            var result = await task.ConfigureAwait(false);
            if (fixture.Requests != 1 || fixture.RequestedUri != target)
                throw new InvalidOperationException("The benchmark did not use the single exact requested target.");
            return result;
        }
    }
}
'@

Add-Type -Language CSharp -TypeDefinition ($literal.Value + "`n" + $fixture)

$cases = [ordered]@{
    'production handler does not follow redirects' = (
        $literal.Value.Contains('new HttpClient(CreateDirectHandler())') -and
        [PaRuXCompetitiveTargetFixture]::ProductionDisablesRedirects())
    '301 is inconclusive, and not read' = [PaRuXCompetitiveTargetFixture]::RefusesRedirect(301)
    '302 is inconclusive, and not read' = [PaRuXCompetitiveTargetFixture]::RefusesRedirect(302)
    '303 is inconclusive, and not read' = [PaRuXCompetitiveTargetFixture]::RefusesRedirect(303)
    '307 is inconclusive, and not read' = [PaRuXCompetitiveTargetFixture]::RefusesRedirect(307)
    '308 is inconclusive, and not read' = [PaRuXCompetitiveTargetFixture]::RefusesRedirect(308)
    '400 cannot read or expose the failed response body' = [PaRuXCompetitiveTargetFixture]::RefusesErrorWithoutReadingBody(400)
    '429 cannot read or expose the failed response body' = [PaRuXCompetitiveTargetFixture]::RefusesErrorWithoutReadingBody(429)
    '503 cannot read or expose the failed response body' = [PaRuXCompetitiveTargetFixture]::RefusesErrorWithoutReadingBody(503)
    '206 cannot supply a whole benchmark receipt' = [PaRuXCompetitiveTargetFixture]::RefusesNonWholeSuccess(206, $false)
    '202 cannot supply a whole benchmark receipt' = [PaRuXCompetitiveTargetFixture]::RefusesNonWholeSuccess(202, $false)
    '200 with Content-Range cannot supply a whole benchmark receipt' = [PaRuXCompetitiveTargetFixture]::RefusesNonWholeSuccess(200, $true)
    'success-body stream acquisition cannot outlive the benchmark deadline' = [PaRuXCompetitiveTargetFixture]::ContentStreamAcquisitionIsBounded()
    'a stalled success-body line cannot certify a win' = [PaRuXCompetitiveTargetFixture]::ContentLineReadIsBounded()
    'body length: short' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('short', $false)
    'body length: long' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('long', $false)
    'body length: exact' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('exact', $true)
    'body length: invalid' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('invalid', $false)
    'body length: duplicate' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('duplicate', $false)
    'body length: missing' = [PaRuXCompetitiveTargetFixture]::ChecksDeclaredLength('missing', $true)
    'overflowing extension diagnostics cannot contaminate the strict receipt' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('strict')
    'finite extension diagnostics cannot contaminate the strict receipt' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('strict-finite')
    'true canonical output count overflow is not a benchmark receipt' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('canonical-overflow')
    'true canonical reasoning overflow cannot certify or become a zero diagnostic' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('canonical-reasoning-overflow')
    'true fractional output count is not an integer diagnostic' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('canonical-fraction')
    'normal legacy counts remain diagnostic-only' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('legacy-known')
    'missing legacy counts remain unavailable' = [PaRuXCompetitiveTargetFixture]::DiagnosticsStaySeparate('legacy-missing')
    'direct exact receipt remains comparable' = [PaRuXCompetitiveTargetFixture]::RetainsDirectReceipt()
    'the real scheduler records a genuinely common client work window' = [PaRuXCompetitiveTargetFixture]::ObservesActualClientBatchOverlap('overlapping', $true)
    'completed asynchronous tasks alone do not witness concurrent work' = [PaRuXCompetitiveTargetFixture]::ObservesActualClientBatchOverlap('sequential', $false)
    'an overlapping usage trailer is outside the visible-work interval' = [PaRuXCompetitiveTargetFixture]::ObservesActualClientBatchOverlap('trailer-only', $false)
    'single accepted output frame retains diagnostics without a prefix witness' = [PaRuXCompetitiveTargetFixture]::RetainsOnlyDiagnosticReceiptForSingleVisibleFrame()
    'declared oversized success body is never read' = [PaRuXCompetitiveTargetFixture]::DeclaredOversizeIsNeverRead()
    'unknown-length success remains comparable at the exact byte limit' = [PaRuXCompetitiveTargetFixture]::UnknownLengthHasExactEnd(0)
    'unknown-length oversized tail cannot certify a winner' = [PaRuXCompetitiveTargetFixture]::UnknownLengthHasExactEnd(1024)
    'mixed-case event stream with a media parameter stays comparable' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('Text/Event-Stream; charset=utf-8'), $true)
    'missing media type cannot certify an otherwise exact stream' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@(), $false)
    'JSON media type cannot certify an otherwise exact stream' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('application/json'), $false)
    'duplicate identical media types cannot certify an otherwise exact stream' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream', 'text/event-stream'), $false)
    'combined media types cannot certify an otherwise exact stream' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream, application/json'), $false)
    'absent charset and an unrelated parameter remain comparable' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream; profile=test'), $true)
    'one quoted case-insensitive UTF-8 charset remains comparable' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream; charset="UTF-8"'), $true)
    'announced UTF-16 cannot qualify an otherwise canonical ASCII answer' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream; charset=utf-16'), $false)
    'contradictory charsets cannot qualify an otherwise canonical ASCII answer' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream; charset=utf-8; Charset=utf-16'), $false)
    'repeated UTF-8 charset does not attest one encoding' = [PaRuXCompetitiveTargetFixture]::ChecksEventStreamMediaType(@('text/event-stream; charset=utf-8; charset=utf-8'), $false)
    'explicit identity coding remains comparable' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('identity', $true)
    'announced gzip cannot qualify bytes decoded as raw UTF-8' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('gzip', $false)
    'multiple identity codings remain unconfirmed' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('multiple-identity', $false)
    'ordinary dechunked stream remains comparable' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('chunked', $true)
    'contradictory transfer and content length cannot qualify a stream' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('chunked-and-length', $false)
    'alternative transfer coding cannot qualify raw UTF-8' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('mixed-transfer', $false)
    'an empty transfer declaration is not ordinary omitted framing' = [PaRuXCompetitiveTargetFixture]::ChecksStreamFraming('empty-transfer', $false)
    'canonical UTF-8 body remains comparable' = [PaRuXCompetitiveTargetFixture]::ChecksBodyEncoding('utf8', $true)
    'UTF-8 preamble stays compatible' = [PaRuXCompetitiveTargetFixture]::ChecksBodyEncoding('utf8-bom', $true)
    'corrupt UTF-8 in ignored metadata cannot certify a win' = [PaRuXCompetitiveTargetFixture]::ChecksBodyEncoding('bad-metadata', $false)
    'incomplete UTF-8 after terminal marker cannot certify a win' = [PaRuXCompetitiveTargetFixture]::ChecksBodyEncoding('bad-tail', $false)
    'UTF-16 preamble cannot switch benchmark response encoding' = [PaRuXCompetitiveTargetFixture]::ChecksBodyEncoding('utf16-bom', $false)
}
# Exercise the exact PowerShell renderer and schedule, not just manually assembled JSON.
$requestInputs = @('New-RequestBody','Get-FrozenPromptDigests','New-ContextPrompt','Get-ContextPromptShape','Get-ReferenceSequenceLength')
foreach ($fn in $ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $requestInputs
}, $false)) { . ([scriptblock]::Create($fn.Extent.Text)) }
$MaxOutputTokens = 512
$plannedDigests = Get-FrozenPromptDigests @(8192, 16384) $MaxOutputTokens
$scheduledPrompt = New-ContextPrompt 8192 (Get-ReferenceSequenceLength $MaxOutputTokens)
$leftPrepared = [PaRuXBenchmarkRequest]::PrepareScheduled(
    (New-RequestBody 'left-model' $scheduledPrompt), $scheduledPrompt, $plannedDigests[8192], 'left-model', $MaxOutputTokens)
$rightPrepared = [PaRuXBenchmarkRequest]::PrepareScheduled(
    (New-RequestBody 'right-model' $scheduledPrompt), $scheduledPrompt, $plannedDigests[8192], 'right-model', $MaxOutputTokens)
$cases['both real payload renderers preserve the exact frozen scheduled content separately from model ID'] = (
    $leftPrepared.PromptContentSha256 -ceq $plannedDigests[8192] -and
    $rightPrepared.PromptContentSha256 -ceq $plannedDigests[8192] -and
    $plannedDigests[16384] -cne $plannedDigests[8192])
foreach ($fixture in @('canonical','escaped','wrong-message','wrong-digest','wrong-model','wrong-output-cap',
    'duplicate-messages','extra-system','noncanonical-message','sampling-drift')) {
    $cases["frozen request fixture: $fixture"] = [PaRuXCompetitiveTargetFixture]::PreparedFixtureUsesExactBody($fixture)
}
$failures = 0
foreach ($case in $cases.GetEnumerator()) {
    if ($case.Value) { Write-Host ('PASS ' + $case.Key) }
    else { Write-Host ('FAIL ' + $case.Key); $failures++ }
}
Write-Host ("Competitive inference target: {0} passed, {1} failed." -f ($cases.Count - $failures), $failures)
if ($failures -ne 0) { exit 1 }
