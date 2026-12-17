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
        Assert.Equal("[browser response] (event parameters unavailable)", rendered);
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
        Assert.Equal("[browser response 204] https://example.org/service (application/problem+json) [browser source unconfirmed]", rendered);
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
        Assert.Equal("[browser response] https://example.org/service [browser source unconfirmed]",
            BrowserNetworkEvidencePolicy.RenderResponseEvent(document.RootElement));
    }

    [Theory]
    [InlineData("", "browser source unconfirmed")]
    [InlineData(""","fromDiskCache":false,"fromServiceWorker":false""", "browser source unconfirmed")]
    [InlineData(""","fromDiskCache":true""", "browser reports disk cache")]
    [InlineData(""","fromPrefetchCache":true""", "browser reports prefetch cache")]
    [InlineData(",\"fromServiceWorker\":true,\"serviceWorkerResponseSource\":\"network\"", "browser reports service worker")]
    [InlineData(""","fromDiskCache":true,"fromServiceWorker":true""", "browser reports multiple response sources")]
    [InlineData(""","fromDiskCache":"true","fromServiceWorker":true""", "browser source unconfirmed")]
    [InlineData(""","FromDiskCache":true""", "browser source unconfirmed")]
    [InlineData(""","fromDiskCache":true,"fromDiskCach\u0065":false""", "browser source unconfirmed")]
    [InlineData(""","fromDiskCache":null""", "browser source unconfirmed")]
    public void Only_typed_browser_source_flags_are_described_without_a_wire_verdict(string fields, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(
            """{"response":{"url":"https://example.org/service","status":200""" + fields + "}}");
        string row = BrowserNetworkEvidencePolicy.RenderResponseEvent(document.RootElement);
        Assert.Equal($"[browser response 200] https://example.org/service [{expected}]", row);
        string capture = BrowserNetworkEvidencePolicy.RenderCapture([row]);
        Assert.Contains("do not verify whether traffic went over the wire", capture);
        Assert.Contains("not a complete network trace or proof of OS-level egress confinement", capture);
    }

    [Fact]
    public void Empty_capture_does_not_imply_that_no_network_traffic_occurred()
    {
        Assert.Equal("Partial developer-browser response and local policy observations. Reported response sources do not verify whether traffic went over the wire. This is not a complete network trace or proof of OS-level egress confinement.\n"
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
    public void Retired_control_errors_confirm_only_the_app_boundary()
    {
        var error = new BrowserControlRetiredException();
        Assert.Contains("PaRuX retired this developer-browser control session", error.Message);
        Assert.Contains("Browser exit and network blocking were not verified.", error.Message);
        Assert.DoesNotContain("terminated", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("child target blocked", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Uncontrolled_target_uses_the_fixed_retirement_error_at_all_CDP_command_boundaries()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Services/BrowserDevToolsService.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string service = File.ReadAllText(Path.Combine(root.FullName, relative));
        int command = service.IndexOf("private async Task<JsonElement> SendCommandAsync", StringComparison.Ordinal);
        int commandRetired = service.IndexOf("throw new BrowserControlRetiredException();", command, StringComparison.Ordinal);
        int completion = service.IndexOf("JsonElement outcome = await tcs.Task.WaitAsync", command, StringComparison.Ordinal);
        int completionRetired = service.IndexOf("throw new BrowserControlRetiredException();", completion, StringComparison.Ordinal);
        int latch = service.IndexOf("Interlocked.Exchange(ref _uncontrolledChildTargetDetected, 1)", completion, StringComparison.Ordinal);
        int pendingRetired = service.IndexOf("pending.TrySetException(new BrowserControlRetiredException());", latch, StringComparison.Ordinal);
        int cleanup = service.IndexOf("_browser.Kill(entireProcessTree: true);", pendingRetired, StringComparison.Ordinal);
        Assert.True(command >= 0 && command < commandRetired && commandRetired < completion);
        Assert.True(completion < completionRetired && completionRetired < latch && latch < pendingRetired && pendingRetired < cleanup);
        Assert.DoesNotContain("child target blocked", service, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session was terminated", service, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Capture_keeps_the_last_160_sanitized_rows_in_order_with_the_same_scope_label()
    {
        string[] rows = Enumerable.Range(1, 161).Select(index => $"[browser response 200] https://example.org/{index}").ToArray();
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
