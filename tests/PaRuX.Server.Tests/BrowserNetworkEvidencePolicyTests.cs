using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserNetworkEvidencePolicyTests
{
    [Theory]
    [InlineData("https://example.org/path?access_token=SECRET123#private", "https://example.org/path")]
    [InlineData("http://user:pass@localhost:5173/config?a=b", "http://localhost:5173/config")]
    [InlineData("ws://127.0.0.1:4000/socket?session=123", "ws://127.0.0.1:4000/socket")]
    public void Network_events_never_forward_embedded_credentials_or_query_tokens(
        string url, string expected)
    {
        string safe = BrowserNetworkEvidencePolicy.DisplayUrl(url);
        Assert.Equal(expected, safe);
        Assert.DoesNotContain("SECRET123", safe);
        Assert.DoesNotContain("pass@", safe);
        Assert.DoesNotContain("session=123", safe);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("file:///C:/Users/private.txt")]
    [InlineData("javascript:alert(1)")]
    public void Nonweb_protocols_are_not_rendered_as_model_network_evidence(string url)
    {
        Assert.StartsWith("(", BrowserNetworkEvidencePolicy.DisplayUrl(url));
    }

    [Theory]
    [InlineData("""{"headers":{"Authorization":"fixture-private-value"}}""")]
    [InlineData("""{"response":[{"headers":{"Authorization":"fixture-private-value"}}]}""")]
    [InlineData("""{"response":{"url":{"value":"fixture-private-value"}}}""")]
    [InlineData("""{"response":{"url":"https://example.org/\uD800","headers":{"Authorization":"fixture-private-value"}}}""")]
    public void Malformed_response_metadata_never_falls_back_to_the_raw_event(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        string rendered = BrowserNetworkEvidencePolicy.RenderResponseEvent(document.RootElement);
        Assert.Equal("[network] (event parameters unavailable)", rendered);
        Assert.DoesNotContain("fixture-private-value", rendered);
    }

    [Fact]
    public void Valid_network_evidence_retains_status_path_and_safe_mime_but_no_private_fields()
    {
        using JsonDocument document = JsonDocument.Parse("""
        {"response":{"url":"https://user:pass@example.org/service?key=fixture-private-value#not-for-evidence",
                      "status":204.0,"mimeType":"application/problem+json",
                      "headers":{"Authorization":"fixture-private-value"},"payload":"private content"}}
        """);
        string rendered = BrowserNetworkEvidencePolicy.RenderResponseEvent(document.RootElement);
        Assert.Equal("[network 204] https://example.org/service (application/problem+json)", rendered);
    }

    [Theory]
    [InlineData("image/png; a=fixture-private-value")]
    [InlineData("application/json/fixture-private-value")]
    [InlineData("text/plain\r\nfixture-private-value")]
    public void Malformed_mime_and_invalid_status_are_omitted_from_otherwise_valid_evidence(string mime)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            response = new { url = "https://example.org/service", status = 900, mimeType = mime }
        }));
        Assert.Equal("[network] https://example.org/service",
            BrowserNetworkEvidencePolicy.RenderResponseEvent(document.RootElement));
    }

    [Fact]
    public void Empty_capture_does_not_imply_that_no_network_traffic_occurred()
    {
        Assert.Equal("Partial developer-browser response and local policy observations. This is not a complete network trace or proof of OS-level egress confinement.\n"
            + "(no browser responses or policy events captured)", BrowserNetworkEvidencePolicy.RenderCapture([]));
    }

    [Fact]
    public void Uncontrolled_target_observation_never_asserts_native_shutdown_or_blocked_traffic()
    {
        string capture = BrowserNetworkEvidencePolicy.RenderCapture(
            [BrowserNetworkEvidencePolicy.UncontrolledTarget, BrowserNetworkEvidencePolicy.UncontrolledTargetShutdownUnconfirmed]);
        Assert.Contains("response and local policy observations", capture);
        Assert.Contains("target detected; browser exit not verified", capture);
        Assert.Contains("shutdown could not be confirmed", capture);
        Assert.DoesNotContain("terminated", capture, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("traffic blocked", capture, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Capture_keeps_the_last_160_sanitized_rows_in_order_with_the_same_scope_label()
    {
        string[] rows = Enumerable.Range(1, 161).Select(index => $"[network 200] https://example.org/{index}").ToArray();
        string[] capture = BrowserNetworkEvidencePolicy.RenderCapture(rows).Split('\n');

        Assert.Equal(161, capture.Length);
        Assert.Equal(BrowserNetworkEvidencePolicy.RenderCapture([]).Split('\n')[0], capture[0]);
        Assert.Equal(rows[1..], capture[1..]);
    }

    [Fact]
    public void Long_network_urls_are_bounded()
    {
        Assert.True(BrowserNetworkEvidencePolicy.DisplayUrl(
            "https://example.org/" + new string('x', 3_000)).Length <= 251);
    }
}
