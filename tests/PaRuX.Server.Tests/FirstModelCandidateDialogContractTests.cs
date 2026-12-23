using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelCandidateDialogContractTests
{
    [Fact]
    public void Every_candidate_action_requires_the_exact_live_advice_before_selection_or_handoff()
    {
        string main = Read("OnboardingView.FirstModel.cs");
        int begin = main.IndexOf("private async void FirstModelOther_Click", StringComparison.Ordinal);
        int end = main.IndexOf("private static List<FirstModelCapabilityGroup>", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string view = main[begin..end];
        int click = view.IndexOf("choose.Click +=", StringComparison.Ordinal);
        // 236ffee5b put the read-only Vision refusal in front of the same stale-advice guard.
        int guard = view.IndexOf("if (IsReadOnlyVisionCandidate() || retired || !IsLoaded", click, StringComparison.Ordinal);
        int handoff = view.IndexOf("FindModelRequested?.Invoke", click, StringComparison.Ordinal);
        int selection = view.IndexOf("_explicitlySelectedFirstModel = reviewed", click, StringComparison.Ordinal);
        Assert.True(click >= 0 && guard > click && handoff > guard && selection > guard);
        Assert.Contains("int adviceEpoch = _firstModelAdviceEpoch;", view[..click], StringComparison.Ordinal);
        Assert.Contains("if (!e.Cancel) retired = true;", view[..click], StringComparison.Ordinal);
        string fence = view[guard..handoff];
        Assert.Contains("!ReferenceEquals(XamlRoot, adviceRoot)", fence, StringComparison.Ordinal);
        Assert.Contains("adviceEpoch != _firstModelAdviceEpoch", fence, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(_modelAdvice, advice)", fence, StringComparison.Ordinal);
        Assert.Contains("return;", fence, StringComparison.Ordinal);
        Assert.Contains("retired = true;", fence, StringComparison.Ordinal);
        Assert.Contains("ResolveReviewedSelection(advice, reviewed).IsExplicit", view[guard..selection], StringComparison.Ordinal);
        Assert.Contains("finally { retired = true; }", view[selection..], StringComparison.Ordinal);

        string lifetime = Read("OnboardingView.xaml.cs");
        int unload = lifetime.IndexOf("Unloaded +=", StringComparison.Ordinal);
        int cancel = lifetime.IndexOf("_firstModelDiscoveryCts?.Cancel();", unload, StringComparison.Ordinal);
        Assert.True(unload >= 0 && cancel > unload);
        Assert.Contains("_firstModelAdviceEpoch++;", lifetime[unload..cancel], StringComparison.Ordinal);
    }

    private static string Read(string file)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", file);
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) && File.Exists(path))
                return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
