using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserOfflineLifetimeBindingTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Only_offline_admission_requires_positive_job_evidence(bool internetEnabled, bool observed, bool admitted)
    {
        Exception? error = Record.Exception(() => BrowserOfflineEgressPolicy.RequireLifetimeBinding(internetEnabled, observed));
        if (admitted) Assert.Null(error);
        else Assert.IsType<InvalidOperationException>(error);
    }

    [Fact]
    public void Offline_preflight_and_assignment_gate_precede_any_private_control_connection()
    {
        string browser = Read("BrowserDevToolsService.cs");
        int start = browser.IndexOf("_internetEnabledAtLaunch = internetEnabled;", StringComparison.Ordinal);
        int end = browser.IndexOf("_readerTask = ReadLoopAsync", start, StringComparison.Ordinal);
        var startup = browser[start..end];
        InOrder(startup, "if (!internetEnabled)", "ChildProcessJob.IsAvailable", "FindFreeLoopbackPort()",
            "BrowserOfflineEgressSink.Start()", "Process.Start(info)", "ChildProcessJob.Assign(_browser)",
            "BrowserOfflineEgressPolicy.RequireLifetimeBinding(internetEnabled, jobBound)",
            "ConnectedPeerAttestation.TryCaptureIdentity", "WaitForPageWebSocketAsync", "_socket.ConnectAsync");
        int stopStart = browser.IndexOf("private async Task StopBrowserAsync", StringComparison.Ordinal);
        int stopEnd = browser.IndexOf("public async ValueTask DisposeAsync", stopStart, StringComparison.Ordinal);
        InOrder(browser[stopStart..stopEnd], "FinishBrowserShutdownAsync(ct)", "_egressSink?.Dispose()");
        Assert.Contains("StopCoreAsync(cleanup.Token)", browser[end..]);
        Assert.Contains("IsAvailable => Handle != IntPtr.Zero", Read("ChildProcessJob.cs"));
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", name);
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string candidate = Path.Combine(root.FullName, path);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        throw new InvalidOperationException("Missing source contract fixture.");
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int next = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(next >= 0, "Missing or out-of-order: " + snippet);
            position = next + snippet.Length;
        }
    }
}
