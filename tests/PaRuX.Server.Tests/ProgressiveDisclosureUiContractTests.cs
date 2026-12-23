using System;
using System.IO;
using Xunit;
using System.Xml.Linq;

namespace PaRuX.Server.Tests;

public sealed class ProgressiveDisclosureUiContractTests
{
    [Fact]
    public void Tool_creation_forms_keep_actions_but_hide_advanced_editors_by_default()
    {
        string source = ReadSource("ToolsAutomationView.cs");
        Assert.Contains("Header = T(\"Add an MCP server\", \"Aggiungi un server MCP\")", source, StringComparison.Ordinal);
        Assert.Contains("Header = T(\"New automation\", \"Nuova automazione\")", source, StringComparison.Ordinal);
        Assert.Contains("Header = T(\"New workflow template\", \"Nuovo modello di workflow\")", source, StringComparison.Ordinal);
        Assert.Contains("Header = T(\"Advanced trigger configuration (JSON)\", \"Configurazione avanzata del trigger (JSON)\")", source, StringComparison.Ordinal);
        Assert.Contains("Header = T(\"Edit workflow steps (JSON)\", \"Modifica i passaggi del workflow (JSON)\")", source, StringComparison.Ordinal);
        Assert.Contains("IsExpanded = false", source, StringComparison.Ordinal);
        Assert.Contains("await AddMcpAsync()", source, StringComparison.Ordinal);
        Assert.Contains("await CreateAutomationAsync()", source, StringComparison.Ordinal);
        Assert.Contains("await CreateWorkflowAsync()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Skill_rows_show_the_core_status_reason_so_a_quarantined_skill_is_visibly_quarantined()
    {
        string source = ReadSource("ToolsAutomationView.cs");
        Assert.Contains("skill.StatusReason", source, StringComparison.Ordinal);
        Assert.Contains("Tools_Skill_StatusReason_", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Media_details_are_preserved_without_long_file_paths_in_cards()
    {
        string source = ReadSource("MediaGalleryView.cs");
        Assert.Contains("private async Task ShowDetailsAsync(MediaGalleryItem item, Button origin, int pageRevision)", source, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_ViewDetails_", source, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_FullPrompt_", source, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_Path_", source, StringComparison.Ordinal);
        Assert.Contains("Text = item.FormattedDetails", source, StringComparison.Ordinal);
        Assert.Contains("await HandleDeleteWithConfirmationAsync(item)", source, StringComparison.Ordinal);
        Assert.Contains("IsReadOnly = true", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_routing_keeps_primary_controls_and_optional_specialist_tools()
    {
        string source = ReadSource("ModelRoutingPanel.cs");
        Assert.Contains("ModelRouting_Role_ComboBox", source, StringComparison.Ordinal);
        Assert.Contains("ModelRouting_Candidates_Expander", source, StringComparison.Ordinal);
        Assert.Contains("ModelRouting_Capabilities_Expander", source, StringComparison.Ordinal);
        Assert.Contains("ModelRouting_Arena_Expander", source, StringComparison.Ordinal);
        Assert.Contains("ModelRouting_BackendRace_Expander", source, StringComparison.Ordinal);
        Assert.Contains("await ApplyPolicyAsync()", source, StringComparison.Ordinal);
        Assert.Contains("await ForceSelectedAsync()", source, StringComparison.Ordinal);
        Assert.Contains("await SetSelectedAsRoleDefaultAsync()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Operational_evidence_and_artifact_history_remain_discoverable()
    {
        string runtime = ReadSource("RuntimeManagerView.Suggestions.cs");
        string dashboard = ReadSource("ObservabilityView.cs");
        string projects = ReadSource("ProjectsWorkspaceView.cs");
        string updates = ReadSource("UpdateManagerView.cs");
        Assert.Contains("ShowSuggestionDetailsAsync(suggestion)", runtime, StringComparison.Ordinal);
        Assert.Contains("RuntimeManager_Suggestion_Detail_Evidence_Label", runtime, StringComparison.Ordinal);
        Assert.Contains("Observability_Metric_", dashboard, StringComparison.Ordinal);
        Assert.Contains("Observability_Benchmark_", dashboard, StringComparison.Ordinal);
        Assert.Contains("Projects_AllArtifacts_Expander", projects, StringComparison.Ordinal);
        Assert.Contains("Projects_Versions_Expander", projects, StringComparison.Ordinal);
        Assert.Contains("ModelHubRowPresentation.CompactManualLabel", updates, StringComparison.Ordinal);
        Assert.Contains("model.Quantization", updates, StringComparison.Ordinal);
        Assert.Contains("model.RepoId", updates, StringComparison.Ordinal);
    }

    [Fact]
    public void Narrow_layouts_do_not_use_one_overflowing_row_for_all_primary_filters()
    {
        string gallery = ReadSource("MediaGalleryView.cs");
        string routing = ReadSource("ModelRoutingPanel.cs");
        string runtime = ReadSource("RuntimeManagerView.cs");

        // 9342d25fe: the filters sit in a panel that stacks them when their measured widths do not fit.
        Assert.Contains("var filterBar = new StackPanel", gallery, StringComparison.Ordinal);
        Assert.Contains("filterBar.Children.Add(_searchBox)", gallery, StringComparison.Ordinal);
        Assert.Contains("var filterActions = new MediaOutputActionPanel();", gallery, StringComparison.Ordinal);
        Assert.Contains("filterActions.Children.Add(_filterCombo)", gallery, StringComparison.Ordinal);
        Assert.Contains("filterActions.Children.Add(_sortCombo)", gallery, StringComparison.Ordinal);
        Assert.Contains("_filterCombo.MinWidth = 0", gallery, StringComparison.Ordinal);
        Assert.Contains("_sortCombo.MinWidth = 0", gallery, StringComparison.Ordinal);
        Assert.Contains("_oneRow = MediaGalleryActionLayout.FitsSingleRow(", ReadSource("MediaOutputActionPanel.cs"), StringComparison.Ordinal);
        Assert.Contains("var roleRow = new StackPanel", routing, StringComparison.Ordinal);
        Assert.Contains("var policyRow = new StackPanel", routing, StringComparison.Ordinal);
        Assert.Contains("var defaultsActions = new StackPanel", routing, StringComparison.Ordinal);
        Assert.Contains("RuntimeManager_ContextOptions_Expander", runtime, StringComparison.Ordinal);
    }

    [Fact]
    public void Gallery_cards_stack_thumbnails_and_actions_at_compact_window_widths()
    {
        string gallery = ReadSource("MediaGalleryView.cs");
        Assert.Contains("grid.SizeChanged +=", gallery, StringComparison.Ordinal);
        Assert.Contains("args.NewSize.Width < 620", gallery, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(contentPanel, compact ? 1 : 0)", gallery, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(contentPanel, compact ? 0 : 1)", gallery, StringComparison.Ordinal);
        // 4845dc7d9: card actions use the measured stacking panel instead of a width breakpoint.
        Assert.Contains("var actions = new MediaOutputActionPanel", gallery, StringComparison.Ordinal);
        Assert.Contains("contentPanel.Children.Add(actions)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_Open_", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_Delete_", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_ReuseEdit_", gallery, StringComparison.Ordinal);
    }

    [Fact]
    public void Quantization_picker_does_not_force_an_oversized_control_on_narrow_windows()
    {
        string modelHub = ReadSource("ModelHubView.Compact.cs");
        Assert.Contains("MinWidth = 0, // Let WinUI size the picker", modelHub, StringComparison.Ordinal);
        Assert.Contains("ModelHub_VariantPicker_ComboBox", modelHub, StringComparison.Ordinal);
        Assert.Contains("ModelHub_QuantizationDialog", modelHub, StringComparison.Ordinal);
        Assert.Contains("dialog.IsPrimaryButtonEnabled", modelHub, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_Hub_variant_review_exposes_a_named_picker_and_exact_selection_in_a_scrollable_body()
    {
        string view = ReadSource("ModelHubView.Compact.cs");
        int start = view.IndexOf("private async Task ReviewSearchVariantsAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string review = view[start..];

        Assert.Contains("AutomationProperties.SetName(picker, T(", review, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(item, label)", review, StringComparison.Ordinal);
        Assert.Contains("var selectedVariant = new TextBlock { TextWrapping = TextWrapping.Wrap", review, StringComparison.Ordinal);
        Assert.Contains("body.Children.Add(selectedVariant)", review, StringComparison.Ordinal);
        Assert.Contains("string? label = item?.Content as string", review, StringComparison.Ordinal);
        Assert.Contains("var reviewScroll = new ScrollViewer", review, StringComparison.Ordinal);
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", review, StringComparison.Ordinal);
        Assert.Contains("VerticalScrollBarVisibility = ScrollBarVisibility.Auto", review, StringComparison.Ordinal);
        Assert.Contains("Content = reviewScroll", review, StringComparison.Ordinal);
        Assert.Contains("picker.SelectionChanged += (_, _) => UpdateSelectionReview()", review, StringComparison.Ordinal);
        Assert.Contains("dialog.Opened += (_, _) => picker.Focus(FocusState.Programmatic)", review, StringComparison.Ordinal);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = selected?.Complete == true", review, StringComparison.Ordinal);
        int confirmed = review.IndexOf("if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;", StringComparison.Ordinal);
        Assert.True(confirmed >= 0 && confirmed < review.IndexOf("await ChooseQuantChoiceAsync(repo.RepoId, selectedChoice, selectedRepositoryRevision: selectedRepositoryRevision)", StringComparison.Ordinal));
    }

    [Fact]
    public void Settings_search_finds_ui_labels_without_duplicating_settings_or_refreshing_all_categories()
    {
        string xamlPath = Path.Combine(FindRepositoryRoot(), "src", "PaRuX.App", "Views", "SettingsView.xaml");
        XDocument document = XDocument.Load(xamlPath);
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement search = Assert.Single(document.Descendants(ui + "AutoSuggestBox")
            .Where(item => (string?)item.Attribute(x + "Name") == "SettingsSearchBox"));
        Assert.Equal("SettingsSearchBox_TextChanged", (string?)search.Attribute("TextChanged"));
        Assert.Equal("SettingsSearchBox_QuerySubmitted", (string?)search.Attribute("QuerySubmitted"));
        Assert.Equal("SettingsSearchBox_SuggestionChosen", (string?)search.Attribute("SuggestionChosen"));
        Assert.Single(document.Descendants(ui + "TextBlock")
            .Where(item => (string?)item.Attribute(x + "Name") == "SettingsSearchFeedback"));

        string code = ReadSource("SettingsView.xaml.cs");
        Assert.Contains("AppendSearchLabels(section, labels, 0)", code, StringComparison.Ordinal);
        Assert.Contains("SettingsCategories", code, StringComparison.Ordinal);
        Assert.Contains("SettingsSearchBox.ItemsSource = null", code, StringComparison.Ordinal);
        Assert.Contains("No matching settings. Try a shorter term.", code, StringComparison.Ordinal);
        Assert.Contains("sender.Text = selected;", code, StringComparison.Ordinal);
        Assert.Contains("SelectSettingsCategory(category)", code, StringComparison.Ordinal);
        Assert.Contains("RefreshVisibleSettingsCategory()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_cancellation_is_visible_only_for_an_active_job()
    {
        string code = ReadSource("CreateWorkspaceView.cs");
        Assert.Contains("Visibility = Visibility.Collapsed", code, StringComparison.Ordinal);
        Assert.Contains("private void UpdateCancelJobVisibility()", code, StringComparison.Ordinal);
        Assert.Contains("_operations.IsBusy ? Visibility.Visible : Visibility.Collapsed", code, StringComparison.Ordinal);
        Assert.Contains("Create_Cancel_Active_Job_Button", code, StringComparison.Ordinal);
        Assert.Contains("_cancelActiveJobButton.Click += (_, _) => CancelActive()", code, StringComparison.Ordinal);
        Assert.Contains("UpdateCancelJobVisibility();", code, StringComparison.Ordinal);
        Assert.Contains("SetRunButtonsEnabled(false)", code, StringComparison.Ordinal);
        Assert.Contains("SetRunButtonsEnabled(true)", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Routing_model_details_keep_quantization_and_evidence_without_cluttering_candidate_rows()
    {
        string code = ReadSource("ModelRoutingPanel.cs");
        Assert.Contains("ModelRouting_CandidateDetails_Button", code, StringComparison.Ordinal);
        Assert.Contains("ModelRouting_CandidateDetails_Dialog", code, StringComparison.Ordinal);
        Assert.Contains("ShowSelectedCandidateDetailsAsync()", code, StringComparison.Ordinal);
        Assert.Contains("AddDetail(\"Quantization\"", code, StringComparison.Ordinal);
        Assert.Contains("AddDetail(\"Capability evidence\"", code, StringComparison.Ordinal);
        Assert.Contains("ModelHubRowPresentation.CompactManualLabel", code, StringComparison.Ordinal);
        string rows = code.Split("private void RenderCandidates()", StringSplitOptions.None)[1]
            .Split("private async Task ShowSelectedCandidateDetailsAsync()", StringSplitOptions.None)[0];
        Assert.DoesNotContain("candidate.IntelligenceEvidence", rows, StringComparison.Ordinal);
    }

    private static string ReadSource(string name) =>
        File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "PaRuX.App", "Views", name));

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        if (directory == null)
        {
            directory = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
                directory = directory.Parent;
        }
        if (directory == null)
            throw new DirectoryNotFoundException("Could not locate PaRuX.sln.");
        return directory.FullName;
    }
}
