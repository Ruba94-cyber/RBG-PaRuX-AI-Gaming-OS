using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserDevToolsNavigationResultPolicyTests
{
    [Theory]
    [InlineData("""{"frameId":"C0FFEE"}""", false, true)]
    [InlineData("""{"frameId":"C0FFEE"}""", true, false)]
    [InlineData("""{"frameId":"C0FFEE","errorText":"net::ERR_BLOCKED_BY_CLIENT"}""", false, false)]
    [InlineData("""{"errorText":"net::ERR_CONNECTION_REFUSED"}""", false, false)]
    [InlineData("""{"frameId":"C0FFEE","isDownload":true}""", false, false)]
    [InlineData("""{"frameId":"C0FFEE","isDownload":false}""", false, true)]
    [InlineData("""[]""", false, false)]
    public void Blocked_redirect_and_failed_navigation_are_not_recorded_as_success(
        string reply, bool blockedRequest, bool expected)
    {
        using JsonDocument doc = JsonDocument.Parse(reply);
        Assert.Equal(expected,
            BrowserDevToolsNavigationResultPolicy.IsSuccessful(doc.RootElement, blockedRequest));
    }

    [Theory]
    [InlineData("""{"frameId":"opaque-Ω:x/2","extension":{"unknown":true}}""", false, "Acknowledged")]
    [InlineData("""{"frameId":"opaque","loaderId":"loader"}""", false, "Acknowledged")]
    [InlineData("""{"frameId":"opaque","isDownload":false}""", false, "Acknowledged")]
    [InlineData("""{"frameId":"opaque","errorText":"SYNTHETIC-PRIVATE-ERROR"}""", false, "BrowserErrorReported")]
    [InlineData("""{"frameId":"opaque","errorText":"SYNTHETIC-PRIVATE-ERROR","isDownload":true}""", false, "DownloadReported")]
    [InlineData("""{"isDownload":true}""", false, "DownloadReported")]
    [InlineData("""{"frameId":"opaque","isDownload":true}""", true, "LocalGuardEventObserved")]
    [InlineData("""{}""", true, "LocalGuardEventObserved")]
    [InlineData("""{}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":null}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"   "}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"data\u0000"}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"first","frameId":"second"}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"first","FrameId":"second"}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"opaque","errorText":null}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"opaque","errorText":""}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"opaque","ErrorText":"SYNTHETIC-PRIVATE-ERROR"}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"opaque","isDownload":"false"}""", false, "Unconfirmed")]
    [InlineData("""{"frameId":"opaque","loaderId":0}""", false, "Unconfirmed")]
    public void Navigation_evidence_is_typed_bounded_and_redacted(string body, bool guardEvent, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        var outcome = BrowserDevToolsNavigationResultPolicy.Observe(document.RootElement, guardEvent);
        Assert.Equal(expected, outcome.ToString());
        string? reason = BrowserDevToolsNavigationResultPolicy.Explain(outcome);
        Assert.Equal(expected == "Acknowledged", reason is null);
        if (reason is not null)
        {
            Assert.DoesNotContain("SYNTHETIC-PRIVATE-ERROR", reason);
            Assert.DoesNotContain("opaque", reason);
        }
    }

    [Theory]
    [InlineData("frameId", 256, "Acknowledged")]
    [InlineData("frameId", 257, "Unconfirmed")]
    [InlineData("loaderId", 257, "Unconfirmed")]
    [InlineData("errorText", 2048, "BrowserErrorReported")]
    [InlineData("errorText", 2049, "Unconfirmed")]
    public void Relevant_fields_have_explicit_limits(string key, int length, string expected)
    {
        var entry = new Dictionary<string, string> { ["frameId"] = "page", [key] = new string('a', length) };
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(entry));
        Assert.Equal(expected, BrowserDevToolsNavigationResultPolicy.Observe(document.RootElement, false).ToString());
    }
}
