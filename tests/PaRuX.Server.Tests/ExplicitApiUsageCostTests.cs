using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExplicitApiUsageCostTests
{
    private const string ProviderId = "openai-compatible";
    private const string TaskId = "task-usage-1";
    private const string Model = "fixture-model";
    private const string ApiKey = "test-key-material";
    private static readonly Uri Endpoint = new("https://api.example.org/v1");

    private sealed class CannedResponseHandler(string responseJson) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Action<HttpResponseMessage>? ConfigureResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
            ConfigureResponse?.Invoke(response);
            return Task.FromResult(response);
        }
    }

    private sealed record TaskFixture(
        ExplicitApiTaskGrants Grants,
        ExplicitApiTaskRunner Runner,
        CannedResponseHandler Handler,
        HttpClient Client,
        JsonElement Messages,
        string GrantToken,
        decimal PricePerToken,
        int MaxOutputTokens,
        decimal ApprovedBudget);

    private static TaskFixture CreateTask(
        string responseJson, decimal pricePerToken, int maxOutputTokens, decimal approvedBudget = 100m)
    {
        JsonElement messages = JsonSerializer.SerializeToElement(
            new[] { new { role = "user", content = "fixture prompt" } });
        var grants = new ExplicitApiTaskGrants();
        string grantToken = grants.Issue(
            ExplicitApiTaskBinding.Create(
                ProviderId, Endpoint, ApiKey, Model, TaskId,
                ExplicitApiTaskBinding.PayloadSha256Of(messages), pricePerToken, maxOutputTokens),
            TimeSpan.FromMinutes(1), approvedBudget);
        var handler = new CannedResponseHandler(responseJson);
        var client = new HttpClient(handler);
        return new TaskFixture(
            grants, new ExplicitApiTaskRunner(grants, new ExplicitApiInferenceTransport(client)),
            handler, client, messages, grantToken, pricePerToken, maxOutputTokens, approvedBudget);
    }

    private static ExplicitApiConsent Consent() => new(
        UserSelectedRemoteForTask: true, ProviderAllowedForTask: true, DataDisclosureApproved: true);

    private static Task<ExplicitApiTaskResult> CompleteAsync(TaskFixture fixture) =>
        fixture.Runner.CompleteAsync(
            fixture.GrantToken, ProviderId, TaskId, Endpoint, ApiKey, Model,
            fixture.Messages, fixture.MaxOutputTokens, fixture.PricePerToken,
            fixture.ApprovedBudget, Consent(), CancellationToken.None);

    private static string CompletionJson(string rootFields, string usageJson) =>
        "{" + rootFields + "\"choices\":[{\"message\":{\"content\":\"done\"}}],\"usage\":" + usageJson + "}";

    [Fact]
    public async Task ReportedPromptAndCompletionTokensForExactModelProduceDecimalActualCost()
    {
        const decimal pricePerToken = 0.00000017m;
        var fixture = CreateTask(
            CompletionJson(""" "model":"fixture-model", """, """{"prompt_tokens":1234,"completion_tokens":5678}"""),
            pricePerToken, maxOutputTokens: 20_000);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.Equal("done", result.Text);
        Assert.Equal("usage_reported", result.AuditRecord.UsageStatus);
        Assert.Equal(1234L, result.AuditRecord.PromptTokens);
        Assert.Equal(5678L, result.AuditRecord.CompletionTokens);
        Assert.Equal(0.00117504m, result.AuditRecord.ActualCost);
        Assert.Empty(result.AuditRecord.Flags);
    }

    [Fact]
    public async Task MissingUsageReturnsUsageUnreportedAndTheWorstCaseEstimate()
    {
        const decimal pricePerToken = 0.01m;
        const int maxOutputTokens = 128;
        var fixture = CreateTask(
            """{"choices":[{"message":{"content":"done"}}]}""",
            pricePerToken, maxOutputTokens);
        using var client = fixture.Client;
        decimal expectedEstimate =
            (Encoding.UTF8.GetByteCount(fixture.Messages.GetRawText()) + maxOutputTokens) * pricePerToken;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.Equal("usage_unreported", result.AuditRecord.UsageStatus);
        Assert.Null(result.AuditRecord.ActualCost);
        Assert.Equal(expectedEstimate, result.AuditRecord.WorstCaseEstimate);
        Assert.NotEqual(0m, result.AuditRecord.WorstCaseEstimate);
    }

    [Theory]
    [InlineData("", """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8,"total_tokens":19}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"other-model", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"Fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"fixture-model","model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "Model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":null, """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"\ud800", """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8,"\ud800":1}""")]
    [InlineData(""" "Usage":{"prompt_tokens":100,"completion_tokens":80}, """, """{"prompt_tokens":12,"completion_tokens":8}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"Prompt_Tokens":20,"completion_tokens":8}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8,"Completion_Tokens":1}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8,"Total_Tokens":1}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":0,"total_tokens":12}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":0}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":0,"completion_tokens":0,"total_tokens":0}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":0,"completion_tokens":8,"total_tokens":8}""")]
    [InlineData(""" "model":"fixture-model", """, """{"prompt_tokens":0,"completion_tokens":8}""")]
    public async Task AmbiguousProviderCountsDoNotBecomeActualCost(string rootFields, string usageJson)
    {
        const decimal pricePerToken = 0.01m;
        const int maxOutputTokens = 128;
        var fixture = CreateTask(
            CompletionJson(rootFields, usageJson),
            pricePerToken, maxOutputTokens);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.Equal("done", result.Text);
        Assert.Equal("usage_unreported", result.AuditRecord.UsageStatus);
        Assert.Null(result.AuditRecord.PromptTokens);
        Assert.Null(result.AuditRecord.CompletionTokens);
        Assert.Null(result.AuditRecord.ActualCost);
        Assert.Equal((Encoding.UTF8.GetByteCount(fixture.Messages.GetRawText()) + maxOutputTokens) * pricePerToken,
            result.AuditRecord.WorstCaseEstimate);
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Theory]
    [InlineData("", "", true, "")]
    [InlineData("", """ "index":0, """, true, "")]
    [InlineData("", """ "index":1, """, false, "")]
    [InlineData("", """ "index":"0", """, false, "")]
    [InlineData("", """ "index":0,"index":0, """, false, "")]
    [InlineData("", """ "Index":0, """, false, "")]
    [InlineData(""" "Choices":[], """, "", false, "")]
    [InlineData(""" "choices":[], """, "", false, "")]
    [InlineData("", "", false, """,{"index":1,"message":{"content":"alternate"}}""")]
    public async Task Only_one_primary_choice_can_report_actual_cost_without_discarding_text(
        string parallelChoices, string index, bool expectedUsage, string alternate)
    {
        string response = """{"model":"fixture-model",""" + parallelChoices + "\"choices\":[{"
            + index + "\"message\":{\"content\":\"done\"}}" + alternate
            + """],"usage":{"prompt_tokens":12,"completion_tokens":8}}""";
        var fixture = CreateTask(response, pricePerToken: 0.01m, maxOutputTokens: 128);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);
        Assert.Equal("done", result.Text);
        Assert.Equal(expectedUsage ? 0.20m : null, result.AuditRecord.ActualCost);
        Assert.Equal(expectedUsage ? "usage_reported" : "usage_unreported", result.AuditRecord.UsageStatus);
        Assert.True(result.AuditRecord.WorstCaseEstimate > 0m);
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Theory]
    [InlineData("accepted", false)]
    [InlineData("partial", false)]
    [InlineData("range", false)]
    [InlineData("malformed-range", false)]
    [InlineData("short-declaration", false)]
    [InlineData("long-declaration", false)]
    [InlineData("malformed-declaration", false)]
    [InlineData("duplicate-declaration", false)]
    [InlineData("matching-declaration", true)]
    public async Task Paid_usage_requires_whole_http_response(string framing, bool exact)
    {
        string payload = CompletionJson(""" "model":"fixture-model", """, """{"prompt_tokens":12,"completion_tokens":8}""");
        var fixture = CreateTask(payload, pricePerToken: 0.01m, maxOutputTokens: 128);
        using var client = fixture.Client;
        int bytes = Encoding.UTF8.GetByteCount(payload);
        fixture.Handler.ConfigureResponse = response =>
        {
            switch (framing)
            {
                case "accepted": response.StatusCode = HttpStatusCode.Accepted; break;
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "range": response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-127/128"); break;
                case "malformed-range": response.Content.Headers.TryAddWithoutValidation("Content-Range", "invalid"); break;
                case "short-declaration": response.Content.Headers.ContentLength = bytes - 1; break;
                case "long-declaration": response.Content.Headers.ContentLength = bytes + 1; break;
                case "malformed-declaration": response.Content.Headers.TryAddWithoutValidation("Content-Length", "invalid"); break;
                case "duplicate-declaration": response.Content.Headers.TryAddWithoutValidation("Content-Length", new[] { bytes.ToString(), bytes.ToString() }); break;
                case "matching-declaration": response.Content.Headers.ContentLength = bytes; break;
            }
        };

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.Equal("done", result.Text);
        Assert.Equal(exact ? 0.20m : null, result.AuditRecord.ActualCost);
        Assert.Equal(exact ? 12L : null, result.AuditRecord.PromptTokens);
        Assert.Equal(exact ? 8L : null, result.AuditRecord.CompletionTokens);
        Assert.Equal(exact ? "usage_reported" : "usage_unreported", result.AuditRecord.UsageStatus);
        Assert.Equal((Encoding.UTF8.GetByteCount(fixture.Messages.GetRawText()) + 128) * 0.01m,
            result.AuditRecord.WorstCaseEstimate);
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Fact]
    public async Task ActualCostAboveEstimateIsFlaggedWithoutAutomaticRetry()
    {
        var fixture = CreateTask(
            """{"model":"fixture-model","choices":[{"message":{"content":"done"}}],"usage":{"prompt_tokens":500,"completion_tokens":1000}}""",
            pricePerToken: 0.01m, maxOutputTokens: 1);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.True(result.AuditRecord.ActualCost.HasValue);
        Assert.True(result.AuditRecord.ActualCost.Value > result.AuditRecord.WorstCaseEstimate);
        Assert.Contains(ExplicitApiTaskAuditRecord.CostExceededEstimate, result.AuditRecord.Flags);
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Fact]
    public async Task LongCountersAtMaximumAdmittedPriceDoNotOverflowTheCostAudit()
    {
        var fixture = CreateTask(CompletionJson(""" "model":"fixture-model", """,
            """{"prompt_tokens":9223372036854775807,"completion_tokens":9223372036854775807}"""),
            pricePerToken: ExplicitApiInferenceTransport.MaxPricePerToken,
            maxOutputTokens: 1, approvedBudget: 1_000_000m);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);

        Assert.Equal("done", result.Text);
        Assert.Equal(18_446_744_073_709_551_614_000m, result.AuditRecord.ActualCost);
        Assert.Contains(ExplicitApiTaskAuditRecord.CostExceededEstimate, result.AuditRecord.Flags);
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Fact]
    public async Task AuditKeepsProviderHostWithoutApiKeyAndGrantRemainsSingleUse()
    {
        var fixture = CreateTask(
            """{"choices":[{"message":{"content":"done"}}],"usage":{"prompt_tokens":12,"completion_tokens":8}}""",
            pricePerToken: 0.001m, maxOutputTokens: 128);
        using var client = fixture.Client;

        ExplicitApiTaskResult result = await CompleteAsync(fixture);
        string serializedAudit = JsonSerializer.Serialize(result.AuditRecord);

        Assert.Equal("api.example.org", result.AuditRecord.ProviderHost);
        Assert.DoesNotContain(ApiKey, serializedAudit, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompleteAsync(fixture));
        Assert.Equal(1, fixture.Handler.Calls);
    }
}
