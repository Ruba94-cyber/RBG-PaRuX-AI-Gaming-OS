using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AgentTaskReceiptViewContractTests
{
    [Fact]
    public void Late_completed_task_list_cannot_replace_the_latest_observation()
    {
        string source = ReadTaskRefresh();
        int opened = source.IndexOf("Interlocked.Increment(ref _agentTasksViewRevision)", StringComparison.Ordinal);
        int requested = source.IndexOf("await AgentOrchestratorClient.Current.ListAsync", StringComparison.Ordinal);
        int current = source.LastIndexOf("if (revision != Interlocked.Read(ref _agentTasksViewRevision)) return;", StringComparison.Ordinal);
        int rendered = source.IndexOf("AgentTasksList.Children.Add(BuildAgentTaskCard(task))", StringComparison.Ordinal);
        Assert.True(opened >= 0 && opened < requested && requested < current && current < rendered);
    }

    [Fact]
    public void Failed_current_task_observation_removes_old_receipt_cards_without_claiming_a_task_outcome()
    {
        string source = ReadTaskRefresh();
        int rejected = source.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        int current = source.IndexOf("if (revision != Interlocked.Read(ref _agentTasksViewRevision)) return;", StringComparison.Ordinal);
        int cleared = source.IndexOf("AgentTasksList.Children.Clear();", StringComparison.Ordinal);
        int status = source.IndexOf("Could not read the current tasks.", StringComparison.Ordinal);
        int rendered = source.IndexOf("AgentTasksList.Children.Add(BuildAgentTaskCard(task))", StringComparison.Ordinal);
        Assert.True(rejected >= 0 && rejected < current && current < cleared && cleared < status && status < rendered);
        Assert.DoesNotContain("ex.Message", source);
    }

    [Fact]
    public void Refresh_retires_already_displayed_receipt_positive_before_waiting_for_new_tasks()
    {
        string refresh = ReadTaskRefresh();
        int revision = refresh.IndexOf("Interlocked.Increment(ref _agentTasksViewRevision)", StringComparison.Ordinal);
        int retire = refresh.IndexOf("RetireDisplayedAgentReceiptReviews();", StringComparison.Ordinal);
        int request = refresh.IndexOf("await AgentOrchestratorClient.Current.ListAsync", StringComparison.Ordinal);
        Assert.True(revision >= 0 && revision < retire && retire < request);

        string source = ReadTaskView();
        int registered = source.IndexOf("_retireAgentReceiptPresentation.Add(card, () =>", StringComparison.Ordinal);
        int click = registered < 0 ? -1 : source.IndexOf("verifyActions.Click +=", registered, StringComparison.Ordinal);
        Assert.True(registered >= 0 && click > registered);
        string retirement = source[registered..click];
        Assert.Contains("Current local signature not confirmed", retirement, StringComparison.Ordinal);
        Assert.Contains("actionEvidence.Text = string.Empty;", retirement, StringComparison.Ordinal);
        Assert.Contains("verifyActions.IsEnabled = false;", retirement, StringComparison.Ordinal);
        Assert.DoesNotContain("CheckAsync", retirement, StringComparison.Ordinal);
    }

    private static string ReadTaskRefresh()
    {
        string source = ReadTaskView();
        int start = source.IndexOf("private async Task RefreshAgentTasksAsync()", StringComparison.Ordinal);
        int end = source.IndexOf("private void RefreshAgentTasks_Click(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        return source[start..end];
    }

    private static string ReadTaskView()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
