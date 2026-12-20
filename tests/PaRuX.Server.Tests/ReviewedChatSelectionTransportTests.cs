using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedChatSelectionTransportTests
{
    private const string Token = "1234567890123456789012345678901234567890123456789012345678901234";

    [Theory]
    [InlineData(true, "whole", true)]
    [InlineData(false, "whole", true)]
    [InlineData(true, "no-length", true)]
    [InlineData(false, "no-length", true)]
    [InlineData(true, "accepted", false)]
    [InlineData(false, "accepted", false)]
    [InlineData(true, "partial", false)]
    [InlineData(false, "partial", false)]
    [InlineData(true, "raw-range", false)]
    [InlineData(false, "raw-range", false)]
    [InlineData(true, "short", false)]
    [InlineData(false, "long", false)]
    [InlineData(true, "duplicate-length", false)]
    [InlineData(false, "comma-length", false)]
    [InlineData(true, "bad-length", false)]
    [InlineData(false, "wrong-type", false)]
    [InlineData(true, "encoded", false)]
    [InlineData(false, "trailing", false)]
    [InlineData(true, "overflow", false)]
    [InlineData(false, "empty", false)]
    [InlineData(true, "duplicate-field", false)]
    [InlineData(false, "duplicate-field", false)]
    [InlineData(true, "aliased-field", false)]
    [InlineData(false, "contradictory-preference", false)]
    [InlineData(false, "missing-preference", false)]
    [InlineData(true, "cancel", false)]
    [InlineData(false, "cancel", false)]
    public async Task Capture_and_commit_observation_require_one_whole_exact_200_body(bool capture, string scenario, bool accepted)
    {
        int maximum = capture ? CandidateManualChatReview.MaximumIntentObservationBytes
            : CandidateManualChatReview.MaximumIntentWriteReceiptBytes;
        string properties = "\"intent\":\"" + Token + "\"";
        if (!capture && scenario != "missing-preference") properties += ",\"preference\":"
            + (scenario == "contradictory-preference"
                ? "{\"mode\":\"manual\",\"mode\":\"auto\"}"
                : "{\"mode\":\"manual\",\"manualModelFileName\":\"x.gguf\",\"selector\":\"parux-manual:x.gguf\"}");
        if (scenario == "duplicate-field") properties += ",\"intent\":\"" + Token + "\"";
        if (scenario == "aliased-field") properties += ",\"Intent\":\"" + Token + "\"";
        string body = scenario == "empty" ? "" : "{" + properties + "}";
        if (scenario == "trailing") body += " {}";
        if (scenario == "overflow") body += new string(' ', maximum);
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        using var reply = new HttpResponseMessage(scenario switch
        {
            "accepted" => HttpStatusCode.Accepted,
            "partial" => HttpStatusCode.PartialContent,
            _ => HttpStatusCode.OK
        }) { Content = new ByteArrayContent(bytes) };
        reply.Content.Headers.ContentType = new MediaTypeHeaderValue(scenario == "wrong-type" ? "text/plain" : "application/json");
        switch (scenario)
        {
            case "raw-range": reply.Content.Headers.TryAddWithoutValidation("Content-Range", "malformed"); break;
            case "encoded": reply.Content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip"); break;
            case "short": reply.Content.Headers.ContentLength = bytes.Length - 1; break;
            case "long": reply.Content.Headers.ContentLength = bytes.Length + 1; break;
            case "duplicate-length":
                reply.Content.Headers.TryAddWithoutValidation("Content-Length", [bytes.Length.ToString(), bytes.Length.ToString()]);
                break;
            case "comma-length": reply.Content.Headers.TryAddWithoutValidation("Content-Length", $"{bytes.Length}, {bytes.Length}"); break;
            case "bad-length": reply.Content.Headers.TryAddWithoutValidation("Content-Length", "+76"); break;
            case "no-length": break;
            default: reply.Content.Headers.ContentLength = bytes.Length; break;
        }

        var ct = new CancellationToken(scenario == "cancel");
        async Task<string> Read() => capture
            ? (await CandidateManualChatReview.ReadSelectionIntentReplyAsync<ReviewedChatSelectionIntent>(reply, maximum, ct)).Intent
            : (await CandidateManualChatReview.ReadSelectionIntentReplyAsync<ReviewedChatSelectionReceipt>(reply, maximum, ct)).Intent;
        if (accepted)
            Assert.Equal(Token, await Read());
        else
        {
            Exception? error = await Record.ExceptionAsync(Read);
            Assert.True(error is InvalidDataException or System.Text.Json.JsonException or OperationCanceledException);
        }
    }
}
