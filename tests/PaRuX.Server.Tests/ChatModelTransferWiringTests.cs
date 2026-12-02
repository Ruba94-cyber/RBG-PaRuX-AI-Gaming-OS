using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Portable wiring checks only. These do not launch the WinUI picker or simulate successful Core transfers.</summary>
public sealed class ChatModelTransferWiringTests
{
    [Fact]
    public void The_picker_presents_current_active_and_paused_jobs_with_accessible_shared_policy_actions()
    {
        string view = ReadView();
        string menu = Section(view, "private void AppendPickerHonestState", "private static bool PickerTransferAllowed");
        string policy = Section(view, "private static bool PickerTransferAllowed", "private async Task RunPickerTransferActionAsync");

        Assert.Contains("if (!_pickerDownloadStateKnown)", menu);
        Assert.Contains("Download status unavailable", menu);
        Assert.Contains("ModelDownloadStatusPolicy.IsActive", menu);
        Assert.Contains("is \"paused\" or \"failed\"", menu);
        Assert.Contains("ModelDownloadPresentationPolicy.DescribeStatus", menu);
        Assert.Contains("AutomationProperties.SetName(item, label + \": \" + job.FileName)", menu);
        Assert.Contains("await RunPickerTransferActionAsync(job, action)", menu);
        Assert.Contains("ShowModelHubDiscover", menu);
        Assert.Contains("ModelDownloadStatusPolicy.CanPause", policy);
        Assert.Contains("ModelDownloadStatusPolicy.CanResume", policy);
        Assert.Contains("!ModelDownloadResumeCatalog.IsSyntheticId(job.Id)", policy);
    }

    [Fact]
    public void Cancellation_requires_confirmation_then_fresh_identity_and_state_before_command()
    {
        string view = ReadView();
        string command = Section(view, "private async Task RunPickerTransferActionAsync", "private async Task BrowseAllLocalModelsAsync");

        AssertInOrder(command,
            "if (action == PickerTransferAction.Cancel)",
            "DefaultButton = ContentDialogButton.Close",
            "if (await confirm.ShowAsync() != ContentDialogResult.Primary || XamlRoot != root) return;",
            "await client.ListDownloadsAsync(cts.Token)",
            "string.Equals(j.Id, selected.Id, StringComparison.Ordinal)",
            "j.CreatedUtc == selected.CreatedUtc",
            "string.Equals(j.FileName, selected.FileName, StringComparison.Ordinal)",
            "string.Equals(j.Revision, selected.Revision, StringComparison.Ordinal)",
            "if (current == null || !PickerTransferAllowed(current, action))",
            "await client.CancelDownloadAsync(current.Id, cts.Token)");
        Assert.DoesNotContain("RemoveDownloadAsync", command);
        Assert.DoesNotContain("ApplyChatModelChoiceAsync", command);
        Assert.DoesNotContain("ModelSelector.Selected", command);
        Assert.DoesNotContain("ChatModelSelection", command);
    }

    [Fact]
    public void Commands_use_real_clients_and_refresh_even_if_the_result_is_unconfirmed()
    {
        string view = ReadView();
        string command = Section(view, "private async Task RunPickerTransferActionAsync", "private async Task BrowseAllLocalModelsAsync");
        string refresh = Section(view, "private async Task RefreshPickerContextAsync", "private MenuFlyoutItemBase BuildQuickModelItem");

        Assert.Contains("_pickerTransferGeneration++;", command);
        Assert.Contains("if (transferGeneration == _pickerTransferGeneration)", refresh);
        Assert.Contains("await client.PauseDownloadAsync(current.Id, cts.Token)", command);
        Assert.Contains("await client.StartDownloadAsync(new ModelDownloadRequest { ResumeFromDownloadId = current.Id }, cts.Token)", command);
        AssertInOrder(command, "switch (action)", "Could not confirm the download update", "finally",
            "SetPickerDownloads(await ReadPickerDownloadsAsync(cts.Token))", "BuildSimpleModeModelMenu()");
    }

    private static string ReadView()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current != null; current = current.Parent)
        {
            string path = Path.Combine(current.FullName, "src", "PaRuX.App", "Views", "ChatView.SimpleMode.cs");
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        throw new FileNotFoundException("Could not locate the repository's ChatView.SimpleMode.cs.");
    }

    private static string Section(string text, string start, string end)
    {
        int first = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, start);
        int last = text.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, end);
        return text[first..last];
    }

    private static void AssertInOrder(string text, params string[] required)
    {
        int offset = 0;
        foreach (string part in required)
        {
            int index = text.IndexOf(part, offset, StringComparison.Ordinal);
            Assert.True(index >= offset, part);
            offset = index + part.Length;
        }
    }
}
