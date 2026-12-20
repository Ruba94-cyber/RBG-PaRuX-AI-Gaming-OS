using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchStopWireReceiptTests
{
    private static readonly Guid Run = new("00aa6569-674c-4cb7-9e44-d2d82c233ce0");
    private const string Body = """{"runId":"00aa6569-674c-4cb7-9e44-d2d82c233ce0","status":"requested"}""";

    [Fact]
    public async Task Accepts_only_same_run_on_a_complete_accepted_receipt()
    {
        using var response = Reply(202, Body);
        var receipt = await GoalResearchStopReceiptReader.ReadAsync(response, Run, default);
        Assert.Equal(Run, receipt.RunId);
        Assert.Equal("requested", receipt.Status);
    }

    [Theory]
    [InlineData(200, "status")]
    [InlineData(201, "status")]
    [InlineData(206, "status")]
    [InlineData(202, "foreign")]
    [InlineData(202, "empty expected")]
    [InlineData(202, "duplicate")]
    [InlineData(202, "duplicate status")]
    [InlineData(202, "case alias")]
    [InlineData(202, "terminal")]
    [InlineData(202, "extra")]
    [InlineData(202, "omitted")]
    [InlineData(202, "type")]
    [InlineData(202, "oversize")]
    public async Task Other_or_contradictory_receipts_never_confirm_stop(int status, string change)
    {
        string body = change switch
        {
            "foreign" => Body.Replace("00aa6569", "00aa6579", StringComparison.Ordinal),
            "duplicate" => Body.Replace("\"runId\"","\"runId\":\"00000000-0000-0000-0000-000000000000\",\"runId\"", StringComparison.Ordinal),
            "duplicate status" => Body.Replace("\"status\"", "\"status\":\"requested\",\"status\"", StringComparison.Ordinal),
            "case alias" => Body.Replace("\"runId\"", "\"RunId\"", StringComparison.Ordinal),
            "terminal" => Body.Replace("requested", "ended", StringComparison.Ordinal),
            "extra" => Body.Replace("}", ",\"error\":\"unavailable\"}", StringComparison.Ordinal),
            "omitted" => """{"status":"requested"}""",
            "oversize" => Body + new string(' ', 1024),
            _ => Body
        };
        using var response = Reply(status, body, change == "type" ? "text/plain" : "application/json");
        await Assert.ThrowsAsync<InvalidDataException>(() => GoalResearchStopReceiptReader.ReadAsync(
            response, change == "empty expected" ? Guid.Empty : Run, default));
    }

    [Theory]
    [InlineData("bytes 0-68/69")]
    [InlineData("not a range")]
    public async Task A_receipt_with_any_content_range_cannot_confirm_stop(string raw)
    {
        using var response = Reply(202, Body);
        Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", raw));
        await Assert.ThrowsAsync<InvalidDataException>(() => GoalResearchStopReceiptReader.ReadAsync(response, Run, default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task The_bytes_read_must_agree_with_the_declared_length(int difference)
    {
        using var response = Reply(202, Body);
        response.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(Body) + difference;
        await Assert.ThrowsAsync<InvalidDataException>(() => GoalResearchStopReceiptReader.ReadAsync(response, Run, default));
    }

    [Fact]
    public async Task Retired_observation_cannot_return_a_valid_receipt()
    {
        using var response = Reply(202, Body);
        using var retired = new CancellationTokenSource();
        retired.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GoalResearchStopReceiptReader.ReadAsync(response, Run, retired.Token));
    }

    [Fact]
    public async Task Retirement_during_body_read_cannot_confirm_stop_even_when_the_stream_completes()
    {
        using var retired = new CancellationTokenSource();
        using var stream = new HeldBody(Body);
        using var response = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("application/json");
        Task result = GoalResearchStopReceiptReader.ReadAsync(response, Run, retired.Token);
        await stream.ReadEntered.Task;
        retired.Cancel();
        stream.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
    }

    private sealed class HeldBody(string body) : MemoryStream(Encoding.UTF8.GetBytes(body))
    {
        internal readonly TaskCompletionSource ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadEntered.TrySetResult();
            await Release.Task;
            return await base.ReadAsync(buffer, CancellationToken.None);
        }
    }

    [Fact]
    public void Desktop_stop_uses_only_the_exact_reader_and_keeps_both_original_peer_fences()
    {
        string source = ReadClient();
        int start = source.IndexOf("internal Task<StopGoalResearchRunReceipt> StopGoalResearchRunReviewedAsync", StringComparison.Ordinal);
        int transport = source.IndexOf("private static async Task<T> SendReviewedScheduleAsync<T>", StringComparison.Ordinal);
        int end = source.IndexOf("public Task DeleteAsync", transport, StringComparison.Ordinal);
        Assert.True(start >= 0 && transport > start && end > transport);
        Assert.Contains("new StopGoalResearchRunRequest(runId), ct", source[start..transport]);
        Assert.Contains("GoalResearchStopReceiptReader.ReadAsync(response, runId, token)", source[start..transport]);
        Assert.Contains("readResponse: readResponse", source[transport..end]);
        Assert.Equal(2, source[transport..end].Split("RequireReviewedSchedulePeer(peer);", StringSplitOptions.None).Length - 1);
    }

    private static HttpResponseMessage Reply(int status, string body, string type = "application/json")
        => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static string ReadClient()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "WorkflowClient.cs");
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("Workflow transport source not found.");
    }
}
