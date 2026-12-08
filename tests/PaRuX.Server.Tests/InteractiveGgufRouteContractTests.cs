using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InteractiveGgufRouteContractTests
{
    [Fact]
    public void Settings_listed_gguf_and_hub_capability_gguf_do_not_use_the_legacy_transfer()
    {
        string settings = Read("SettingsView.xaml.cs");
        string settingsSearch = SliceFrom(settings, "private async Task RunModelSearchAsync(string query)");
        Assert.Contains("foreach (ModelFileOption file in repo.GgufFiles)", settingsSearch, StringComparison.Ordinal);
        Assert.Contains("ConfirmAndStartRepositoryDownloadAsync", settingsSearch, StringComparison.Ordinal);
        Assert.Contains("StartOfficialGgufDownloadAsync(download", settingsSearch, StringComparison.Ordinal);
        Assert.DoesNotContain("StartDownloadAsync(download", settingsSearch, StringComparison.Ordinal);

        string capability = SliceFrom(Read("ModelHubView.cs"), "private async Task OnCapabilityAcquireDownloadClickedAsync()");
        Assert.Contains("ConfirmAndStartRepositoryDownloadAsync", capability, StringComparison.Ordinal);
        int gguf = capability.IndexOf("proposal.FileName.EndsWith(\".gguf\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal);
        int official = capability.IndexOf("StartOfficialGgufDownloadAsync(download", StringComparison.Ordinal);
        int other = capability.IndexOf("StartDownloadAsync(download", StringComparison.Ordinal);
        Assert.True(gguf >= 0 && gguf < official && official < other);
        Assert.Contains("else", capability[official..other], StringComparison.Ordinal);
    }

    private static string SliceFrom(string source, string anchor)
    {
        int start = source.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("\n        private ", start + anchor.Length, StringComparison.Ordinal);
        return end < 0 ? source[start..] : source[start..end];
    }

    private static string Read(string file)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path != null; path = path.Parent)
        {
            string target = Path.Combine(path.FullName, "src", "PaRuX.App", "Views", file);
            if (File.Exists(target)) return File.ReadAllText(target);
        }
        throw new FileNotFoundException("The source file required for the desktop download contract was not found.");
    }
}
