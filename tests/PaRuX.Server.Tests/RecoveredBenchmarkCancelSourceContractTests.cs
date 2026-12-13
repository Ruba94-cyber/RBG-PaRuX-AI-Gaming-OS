using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecoveredBenchmarkCancelSourceContractTests
{
    [Fact]
    public void Recovered_control_requires_a_current_active_run_for_the_same_model_card()
    {
        string source = ReadSettings();
        string refresh = Between(source, "private async Task RefreshModelBenchmarksAsync()",
            "private bool CanReviewModelBenchmarks()");
        string capture = Between(source, "private static RecoveredBenchmarkCancellation? CaptureRecoveredBenchmark(",
            "private async Task CancelRecoveredBenchmarkAsync(");
        Assert.Contains("visit != _benchmarkReviewVisit || request != _benchmarkRefreshRequest", refresh);
        Assert.Contains("!cardRetired && CanReviewModelBenchmarks() && visit == _benchmarkReviewVisit", refresh);
        Assert.Contains("ReferenceEquals(ModelBenchmarksList, list) && list.Children.Contains(card)", refresh);
        Assert.Contains("if (!OwnsCard() || !cancelRun.IsEnabled) return;", refresh);
        Assert.Contains("CancelRecoveredBenchmarkAsync(recovered, cancelRun, status, OwnsCard)", refresh);
        Assert.Contains("Status: \"queued\" or \"running\", CompletedUtc: null", capture);
        Assert.Contains("Guid.TryParseExact(run.Id, \"N\"", capture);
        Assert.Contains("string.Equals(run.ModelPath, model.ModelPath, StringComparison.OrdinalIgnoreCase)", capture);
        Assert.Contains("return new(run.Id, model.ModelPath);", capture);
    }

    [Fact]
    public void Explicit_cancel_waits_for_the_same_live_run_and_rechecks_before_its_only_dispatch()
    {
        string action = Action();
        InOrder(action,
            "if (!ownsCard() || !_recoveredBenchmarkCancels.Add(reviewed.RunId)) return;",
            "button.IsEnabled = false;",
            "await ModelDownloadClient.Current.GetBenchmarkAsync(reviewed.RunId, CancellationToken.None)",
            "if (!ownsCard()) return;",
            "live.Id != reviewed.RunId",
            "string.Equals(live.ModelPath, reviewed.ModelPath, StringComparison.OrdinalIgnoreCase)",
            "live.Status is not (\"queued\" or \"running\") || live.CompletedUtc.HasValue",
            "return;",
            "submitted = true;",
            "await ModelDownloadClient.Current.CancelBenchmarkAsync(reviewed.RunId, CancellationToken.None)");
        Assert.Equal(1, action.Split("CancelBenchmarkAsync(", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Receipt_does_not_claim_that_a_run_has_stopped_or_publish_in_a_replaced_card()
    {
        string action = Action();
        InOrder(action,
            "await ModelDownloadClient.Current.CancelBenchmarkAsync",
            "if (ownsCard())",
            "Cancellation requested. Refresh to confirm the final status.",
            "catch (Exception ex)",
            "if (ownsCard())",
            "Cancellation could not be confirmed. Refresh before trying again.",
            "The active benchmark could not be confirmed. Refresh its status.",
            "finally { _recoveredBenchmarkCancels.Remove(reviewed.RunId); }");
    }

    private static string Action() =>
        Between(ReadSettings(), "private async Task CancelRecoveredBenchmarkAsync(",
            "private async Task RunModelBenchmarkAsync(");

    private static string Between(string source, string first, string next)
    {
        int start = source.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing source member {first}");
        int end = source.IndexOf(next, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing following source member {next}");
        return source[start..end];
    }

    private static void InOrder(string source, params string[] pieces)
    {
        int offset = 0;
        foreach (string piece in pieces)
        {
            int index = source.IndexOf(piece, offset, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Missing ordered step {piece}");
            offset = index + piece.Length;
        }
    }

    private static string ReadSettings()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
