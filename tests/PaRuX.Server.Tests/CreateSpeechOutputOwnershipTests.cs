using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateSpeechOutputOwnershipTests
{
    [Fact]
    public void Speech_response_rechecks_cancellation_and_the_same_visit_before_publishing_any_result()
    {
        const string path = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        string method = source.Split("private async Task SynthesizeAsync()", StringSplitOptions.None)[1]
            .Split("private bool IsCurrentTranscriptionVisit", StringSplitOptions.None)[0];

        int capture = method.IndexOf("long visit = _sttVisit;", StringComparison.Ordinal);
        int call = method.IndexOf("SynthesizeStreamToArtifactAsync(", StringComparison.Ordinal);
        int cancelled = method.IndexOf("ticket.Token.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        int visit = method.IndexOf("if (!OwnsSpeechVisit()) return;", StringComparison.Ordinal);
        int report = method.IndexOf("_ttsStatus.Text = SpeechTimingPresenter.FormatTtfa", StringComparison.Ordinal);
        int timeline = method.IndexOf("OfferSpeechTimeline(result.Timeline, visit);", StringComparison.Ordinal);
        int output = method.IndexOf("_lastOutput.Text =", StringComparison.Ordinal);
        Assert.True(capture >= 0 && capture < call && call < cancelled && cancelled < visit && visit < report && report < timeline && timeline < output);
        Assert.Contains("bool OwnsSpeechVisit() => IsCurrentTranscriptionVisit(visit);", method);
        Assert.Contains("if (OwnsSpeechVisit()) _ttsStatus.Text = outcome;", method);
        Assert.Contains("finally { FinishOperation(ticket, OwnsSpeechVisit() ? outcome : null); }", method);
    }
}
