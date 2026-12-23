using System;
using System.IO;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateWorkflowLoraKeyboardSearchTests
{
    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, false, false, true, false)]
    public void Only_plain_unhandled_nonrepeating_enter_is_a_search_key(
        bool enter, bool handled, bool repeat, bool modified, bool expected) =>
        Assert.Equal(expected, CreateWorkflowLoraPresenter.IsPlainSearchEnter(enter, handled, repeat, modified));

    [Theory]
    [InlineData(true, 4L, 7L, "original", false, true)]
    [InlineData(false, 4L, 7L, "original", false, false)]
    [InlineData(true, 6L, 7L, "original", false, false)]
    [InlineData(true, 4L, 9L, "original", false, false)]
    [InlineData(true, 4L, 7L, "changed", false, false)]
    [InlineData(true, 4L, 7L, "original", true, false)]
    public void Retired_mode_input_or_kind_cannot_publish_the_old_search(
        bool live, long modeVisit, long inputVisit, string query, bool includeNsfw, bool expected) =>
        Assert.Equal(expected, CreateWorkflowLoraPresenter.IsCurrentSearchInput(live, modeVisit, 4, inputVisit, 7,
            query, "original", includeNsfw, false));

    [Fact]
    public void Live_workflow_keyboard_entry_matches_the_focused_input_and_existing_search_button()
    {
        string source = ReadView();
        Assert.Contains("_loraSearch.KeyDown += async (sender, e) => await HandleLoraSearchEnterAsync(sender, e, search)", source);
        Assert.Contains("AutomationProperties.SetName(_loraSearch", source);
        Assert.Contains("_selectedMode == \"Workflows\"", source);
        Assert.Contains("Visibility == Visibility.Visible", source);
        Assert.Contains("ReferenceEquals(sender, _loraSearch)", source);
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(root), _loraSearch)", source);
        Assert.Contains("searchButton.IsLoaded || !searchButton.IsEnabled", source);
        Assert.Contains("string.IsNullOrWhiteSpace(_loraSearch.Text)", source);
        Assert.Contains("e.Handled, e.KeyStatus.WasKeyDown", source);
        Assert.Contains("VirtualKey.LeftWindows", source);
        Assert.Contains("VirtualKey.RightWindows", source);
        Assert.Contains("e.Handled = true;\n            await SearchLorasAsync();", source);
    }

    [Fact]
    public void Button_and_keyboard_share_one_flight_around_the_existing_read_only_query()
    {
        string source = ReadView();
        Assert.Contains("search.Click += async (_, _) => await SearchLorasAsync();", source);
        int start = source.IndexOf("private async Task SearchLorasAsync()", StringComparison.Ordinal);
        int end = source.IndexOf("private async Task InstallLoraAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string method = source[start..end];
        Assert.Contains("if (!IsLoraSearchReady()) return;", method);
        Assert.Contains("_activeLoraSearch = search;", method);
        Assert.Contains("await SendAsync(HttpMethod.Get,", method);
        Assert.Contains("finally { if (ReferenceEquals(_activeLoraSearch, search)) _activeLoraSearch = null; }", method);
        Assert.DoesNotContain("HttpMethod.Post", method);
    }

    [Fact]
    public void Search_completion_uses_exact_input_and_never_publishes_provider_error_text()
    {
        string source = ReadView();
        int start = source.IndexOf("private async Task SearchLorasAsync()", StringComparison.Ordinal);
        int end = source.IndexOf("private async Task InstallLoraAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string method = source[start..end];
        Assert.Contains("if (q.Length == 0) { _loraStatus.Text = T(\"Enter a search first.", method);
        Assert.Contains("_createModeVisit, modeVisit, _loraSearchInputVisit, inputVisit, _loraSearch.Text.Trim(), q", method);
        Assert.Contains("search.IsCancellationRequested && CurrentInput()", method);
        Assert.Contains("null, search.Token);\n                if (!Current()) return;", method);
        Assert.Contains("if (Current()) _loraStatus.Text = Unavailable();", method);
        Assert.DoesNotContain("ex.Message", method);
        Assert.DoesNotContain("ErrorOf(", method);
    }

    [Fact]
    public void Workflow_visibility_unload_and_form_events_retire_search_evidence()
    {
        Assert.Contains("_loraSearch.TextChanged += (_, _) => RetireLoraSearch();", ReadView());
        Assert.Contains("_loraNsfw.Checked += (_, _) => RetireLoraSearch();", ReadView());
        Assert.Contains("_loraNsfw.Unchecked += (_, _) => RetireLoraSearch();", ReadView());
        Assert.Contains("_activeLoraSearch?.Cancel();", ReadView());
        Assert.Contains("_createLoaded = false;\n                RetireImageDraft();\n                RetireInpaintStampControls();\n                Interlocked.Increment(ref _musicReviewVisit);\n                RetireLoraSearch();", ReadView("CreateWorkspaceView.cs"));
        Assert.Contains("Visibility != Visibility.Visible)\n            {\n                RetireImageDraft();\n                Interlocked.Increment(ref _musicReviewVisit);\n                RetireLoraSearch();", ReadView("CreateWorkspaceView.cs"));
        Assert.Contains("_selectedMode == \"Workflows\" && selected != \"Workflows\") RetireLoraSearch();",
            ReadView("CreateWorkspaceView.Tabs.cs"));
    }

    private static string ReadView(string name = "CreateWorkspaceView.WorkflowLora.cs")
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", name);
            if (File.Exists(path)) return File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        throw new FileNotFoundException("Create workflow view source not found.");
    }
}
