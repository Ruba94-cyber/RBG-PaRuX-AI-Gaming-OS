using System.Net.Http.Json;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Document search and chat-with-documents in the Corporate edition (PARUX_CORPORATE=1), against the real app and Core with an
/// isolated data root. Documents are synthetic and written here; folders are registered through the Core API because the native
/// folder picker is outside UI automation. No language model runs: the answers under test are the ones the Core gives without one.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class DocumentSearchUiTests
{
    private static readonly IReadOnlyDictionary<string, string> Corporate = new Dictionary<string, string> { ["PARUX_CORPORATE"] = "1" };

    internal sealed class Core : IDisposable
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly string _endpoint;
        public Core(UiTestApplication app)
        {
            string path = Path.Combine(app.DataRoot, "server", "bootstrap.json");
            string? endpoint = null, token = null;
            UiWait.For(() =>
            {
                if (!File.Exists(path)) return false;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                endpoint = doc.RootElement.GetProperty("endpoint").GetString();
                token = doc.RootElement.GetProperty("token").GetString();
                return _http.GetAsync(endpoint!.TrimEnd('/') + "/api/v1/health").GetAwaiter().GetResult().IsSuccessStatusCode;
            }, "the PaRuX Core", TimeSpan.FromSeconds(90));
            _endpoint = endpoint!.TrimEnd('/');
            _http.DefaultRequestHeaders.Add("X-PaRuX-Token", token);
        }
        public string AddFolder(string folder)
        {
            using HttpResponseMessage r = _http.PostAsJsonAsync(_endpoint + "/api/v1/rag/sources", new { folderPath = folder }).GetAwaiter().GetResult();
            string body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.True(r.IsSuccessStatusCode, body);
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("id").GetString()!;
        }
        public void IndexAndWait(string id)
        {
            using HttpResponseMessage r = _http.PostAsync(_endpoint + "/api/v1/knowledge/sources/" + id + "/index", null).GetAwaiter().GetResult();
            Assert.True(r.IsSuccessStatusCode, (int)r.StatusCode + " " + r.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            UiWait.For(() =>
            {
                using JsonDocument doc = JsonDocument.Parse(_http.GetStringAsync(_endpoint + "/api/v1/knowledge/sources/" + id + "/status").GetAwaiter().GetResult());
                return doc.RootElement.TryGetProperty("job", out JsonElement job) && job.ValueKind == JsonValueKind.Object && job.GetProperty("state").GetString() == "done";
            }, "the index job", TimeSpan.FromSeconds(60));
        }
        /// <summary>Ids of the folders the Core currently lists (what the wipe must empty).</summary>
        public string[] SourceIds()
        {
            using JsonDocument doc = JsonDocument.Parse(_http.GetStringAsync(_endpoint + "/api/v1/rag/sources").GetAwaiter().GetResult());
            return doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
        }
        /// <summary>Starts an Autopilot run in the supervised mode, which the Core holds as "waiting for approval". Returns the run id.</summary>
        public string StartSupervisedAutopilotRun(string goal)
        {
            using HttpResponseMessage r = _http.PostAsJsonAsync(_endpoint + "/api/v1/autopilot/runs", new { goal, permissionMode = "supervised" }).GetAwaiter().GetResult();
            string body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.True(r.IsSuccessStatusCode, (int)r.StatusCode + " " + body);
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("id").GetString()!;
        }
        public void Dispose() => _http.Dispose();
    }

    private static string SyntheticFolder()
    {
        string folder = Path.Combine(Repository.Root, ".ai", "artifacts", "ui-docs", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "maintenance.md"),
            "# Pump service\nThe coolant pump parameter ZQ_4242 sets the flow limit to 12 litres per minute.\nReplace the filter every 500 hours.");
        File.WriteAllText(Path.Combine(folder, "warranty.txt"), "The warranty period for the gearbox is 24 months from delivery.");
        return folder;
    }

    private static void Run(string step, Action<UiTestApplication, Core, string> action)
    {
        string folder = SyntheticFolder();
        using var app = new UiTestApplication(step, extraEnvironment: Corporate);
        try
        {
            using var core = new Core(app);
            action(app, core, folder);
        }
        catch (Exception ex) { app.CaptureFailure(step, ex); throw; }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    private static void OpenDocumentSearch(UiTestApplication app)
    {
        var main = new MainWindowPage(app.MainWindow);
        main.Click("Navigation_DocumentSearch_Item", ControlType.ListItem);
        UiWait.ById(app.MainWindow, "DocSearch_Query_TextBox", ControlType.Edit);
    }

    /// <summary>The UI follows the OS language (English or Italian) and reports the scan, not file freshness.</summary>
    private static bool IsUpdateFinished(string t) =>
        (t.StartsWith("Update finished", StringComparison.Ordinal)
         || t.StartsWith("Aggiornamento terminato", StringComparison.Ordinal)) && t.Contains("2 doc");

    private static bool IsNothingFound(string t) =>
        t.StartsWith("Nothing found", StringComparison.Ordinal) || t.StartsWith("Nessun risultato", StringComparison.Ordinal);

    private static string[] AllText(UiTestApplication app) =>
        app.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(e => { try { return e.Name ?? string.Empty; } catch { return string.Empty; } }).ToArray();

    [Fact, Trait("Category", "DocSearch")]
    public void Document_search_lists_the_indexed_folder_and_finds_an_exact_code_with_a_citation() => Run(
        nameof(Document_search_lists_the_indexed_folder_and_finds_an_exact_code_with_a_citation), (app, core, folder) =>
    {
        string id = core.AddFolder(folder);
        core.IndexAndWait(id);
        OpenDocumentSearch(app);
        UiWait.For(() => AllText(app).Any(t => t.Contains(folder, StringComparison.OrdinalIgnoreCase)), "the folder row");
        UiWait.For(() => AllText(app).Any(t => IsUpdateFinished(t)), "the index status line");

        var query = UiWait.ById(app.MainWindow, "DocSearch_Query_TextBox", ControlType.Edit).AsTextBox();
        query.Text = "ZQ_4242";
        UiWait.ById(app.MainWindow, "DocSearch_Search_Button", ControlType.Button).AsButton().Invoke();
        UiWait.For(() => AllText(app).Any(t => t.Contains("maintenance.md")), "a result citing maintenance.md");
        Assert.Contains(AllText(app), t => t.Contains("12 litres per minute"));
        // Open-at-position control exists for the result (heading position, so the honest label names the section).
        Assert.NotNull(UiWait.ById(app.MainWindow, "DocSearch_Open_Button", ControlType.Button));

        query.Text = "gearbox";
        UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("DocSearch_Open_Button")) is null,
            "the stale citation action to disappear as soon as the query is edited");
        Assert.DoesNotContain(AllText(app), text => text.Contains("12 litres per minute", StringComparison.Ordinal));
        Assert.DoesNotContain(AllText(app), text => text.Contains("warranty.txt", StringComparison.Ordinal));
        UiWait.ById(app.MainWindow, "DocSearch_Search_Button", ControlType.Button).AsButton().Invoke();
        UiWait.For(() => AllText(app).Any(text => text.Contains("warranty.txt", StringComparison.Ordinal)),
            "a newly submitted search to show the gearbox warranty");
    });

    [Fact, Trait("Category", "DocSearch"), Trait("Category", "FlaUI"), Trait("Category", "BIC06")]
    public void Removing_compared_excerpts_with_the_keyboard_keeps_focus_on_a_surviving_control() => Run(
        nameof(Removing_compared_excerpts_with_the_keyboard_keeps_focus_on_a_surviving_control), (app, core, folder) =>
    {
        const string marker = "comparekeyboardfixture";
        foreach (string file in Directory.EnumerateFiles(folder)) File.AppendAllText(file, "\n" + marker);
        string id = core.AddFolder(folder);
        core.IndexAndWait(id);
        OpenDocumentSearch(app);
        UiWait.ById(app.MainWindow, "DocSearch_Query_TextBox", ControlType.Edit).AsTextBox().Text = marker;
        UiWait.ById(app.MainWindow, "DocSearch_Search_Button", ControlType.Button).AsButton().Invoke();
        AutomationElement[] compare = [];
        UiWait.For(() =>
        {
            compare = app.MainWindow.FindAllDescendants(cf => cf.ByAutomationId("DocSearch_CompareExcerpt"));
            return compare.Length == 2;
        }, "two exact returned document excerpts");
        compare[0].AsButton().Invoke();
        compare[1].AsButton().Invoke();

        KeyboardRemove("B");
        AssertFocused("DocSearch_ClearExcerptComparison_Button");
        Assert.NotNull(UiWait.ById(app.MainWindow, "DocSearch_ShowComparedResult_A", ControlType.Button));
        Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("DocSearch_RemoveComparedExcerpt_B")));

        KeyboardRemove("A");
        AssertFocused("DocSearch_ResultFilter_TextBox");
        Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("DocSearch_RemoveComparedExcerpt_A")));
        Assert.Equal(2, app.MainWindow.FindAllDescendants(cf => cf.ByAutomationId("DocSearch_CompareExcerpt")).Length);

        void KeyboardRemove(string label)
        {
            // UIA sets the starting point only. Navigate to Remove with real Tab,
            // so the target has WinUI keyboard focus, then activate with Space.
            UiWait.ById(app.MainWindow, "DocSearch_ShowComparedResult_" + label, ControlType.Button).Focus();
            AssertFocused("DocSearch_ShowComparedResult_" + label);
            Keyboard.Type(VirtualKeyShort.TAB);
            AssertFocused("DocSearch_RemoveComparedExcerpt_" + label);
            Keyboard.Type(VirtualKeyShort.SPACE);
        }

        void AssertFocused(string automationId)
        {
            var target = UiWait.ById(app.MainWindow, automationId);
            UiWait.For(() => target.Properties.HasKeyboardFocus.ValueOrDefault, $"keyboard focus on {automationId}");
        }
    });

    [Fact, Trait("Category", "DocSearch")]
    public void Document_search_asks_before_removing_a_source_and_cancel_keeps_files_and_index() => Run(
        nameof(Document_search_asks_before_removing_a_source_and_cancel_keeps_files_and_index), (app, core, folder) =>
    {
        string id = core.AddFolder(folder);
        core.IndexAndWait(id);
        OpenDocumentSearch(app);
        UiWait.ById(app.MainWindow, "DocSearch_FolderStatus_" + id, ControlType.Text);
        UiWait.ById(app.MainWindow, "DocSearch_Remove_" + id, ControlType.Button).AsButton().Invoke();
        UiWait.For(() => app.MainWindow.FindFirstDescendant(
            cf => cf.ByAutomationId("DocSearch_RemoveConfirm_Dialog")) != null, "remove confirmation");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        Assert.Contains(id, core.SourceIds());
        Assert.True(File.Exists(Path.Combine(folder, "maintenance.md")));
    });

    [Fact, Trait("Category", "DocSearch")]
    public void Corporate_document_management_filters_and_pages_more_than_40_folders() => Run(
        nameof(Corporate_document_management_filters_and_pages_more_than_40_folders), (app, core, folder) =>
    {
        // Register without launching expensive index jobs. This is a
        // management UI test, not the giant-PDF benchmarking acceptance gate.
        for (int i = 0; i < 43; i++)
        {
            string child = Path.Combine(folder, "Department-" + i.ToString("D3"));
            Directory.CreateDirectory(child);
            core.AddFolder(child);
        }
        OpenDocumentSearch(app);
        var page = UiWait.ById(app.MainWindow, "DocSearch_FolderPage_Text", ControlType.Text);
        UiWait.For(() => page.Name?.Contains("1/2", StringComparison.Ordinal) == true,
            "first bounded folder page");
        var next = UiWait.ById(app.MainWindow, "DocSearch_NextFolderPage_Button", ControlType.Button).AsButton();
        next.Invoke();
        UiWait.For(() => page.Name?.Contains("2/2", StringComparison.Ordinal) == true,
            "second folder page");
        var filter = UiWait.ById(app.MainWindow, "DocSearch_FolderFilter_TextBox", ControlType.Edit).AsTextBox();
        filter.Text = "Department-042";
        UiWait.For(() => page.Name?.Contains("1/1", StringComparison.Ordinal) == true,
            "filtered folder view");
        UiWait.For(() => AllText(app).Any(t => t.Contains("Department-042")),
            "late folder visible after filtering");
        Assert.DoesNotContain(AllText(app), t => t.Contains("Department-001"));
    });

    [Fact, Trait("Category", "DocSearch")]
    public void Document_search_reports_nothing_found_instead_of_inventing_results() => Run(
        nameof(Document_search_reports_nothing_found_instead_of_inventing_results), (app, core, folder) =>
    {
        core.IndexAndWait(core.AddFolder(folder));
        OpenDocumentSearch(app);
        UiWait.ById(app.MainWindow, "DocSearch_Query_TextBox", ControlType.Edit).AsTextBox().Text = "ZQ_9999_NOPE";
        UiWait.ById(app.MainWindow, "DocSearch_Search_Button", ControlType.Button).AsButton().Invoke();
        UiWait.For(() => AllText(app).Any(t => IsNothingFound(t)), "the empty-result message");
        Assert.DoesNotContain(AllText(app), t => t.Contains("maintenance.md"));
    });

    [Fact, Trait("Category", "DocSearch"), Trait("Category", "Chat")]
    public void Corporate_chat_can_filter_document_folders_and_last_deselection_disables_scope() => Run(
        nameof(Corporate_chat_can_filter_document_folders_and_last_deselection_disables_scope), (app, core, folder) =>
    {
        string id = core.AddFolder(folder);
        var main = new MainWindowPage(app.MainWindow);
        main.Click("Navigation_Chat_Item", ControlType.ListItem);
        UiWait.ById(app.MainWindow, "Chat_Documents_Button", ControlType.Button).AsButton().Invoke();
        var filter = UiWait.ById(app.MainWindow, "Chat_Documents_SourceFilter_TextBox", ControlType.Edit).AsTextBox();
        filter.Text = "a-folder-that-does-not-exist";
        UiWait.For(() => AllText(app).Any(t => t.Contains("No matching folder") || t.Contains("Nessuna cartella corrispondente")),
            "no-match source filter");
        filter.Text = Path.GetFileName(folder);
        var selectedFolder = UiWait.ById(app.MainWindow, "Chat_Documents_Source_" + id, ControlType.CheckBox);
        var master = UiWait.ById(app.MainWindow, "Chat_Documents_Switch", ControlType.Button);
        if (master.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On)
            master.Patterns.Toggle.Pattern.Toggle();
        if (selectedFolder.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On)
            selectedFolder.Patterns.Toggle.Pattern.Toggle();
        Assert.Equal(ToggleState.On, master.Patterns.Toggle.Pattern.ToggleState.Value);
        selectedFolder.Patterns.Toggle.Pattern.Toggle();
        UiWait.For(() => master.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.Off,
            "document mode disabled when the last folder is deselected");
    });

    [Fact, Trait("Category", "DocSearch")]
    public void Settings_rag_card_shows_index_status_ocr_off_by_default_profile_and_strict_offline() => Run(
        nameof(Settings_rag_card_shows_index_status_ocr_off_by_default_profile_and_strict_offline), (app, core, folder) =>
    {
        string id = core.AddFolder(folder);
        core.IndexAndWait(id);
        var main = new MainWindowPage(app.MainWindow);
        main.OpenSettings();
        new SettingsCategoriesPage(app.MainWindow).SelectCategory("Chat Behavior");
        var status = UiWait.ById(app.MainWindow, "Settings_Rag_Status_" + id, ControlType.Text);
        UiWait.For(() => (status.Name.StartsWith("Up to date", StringComparison.Ordinal)
            || status.Name.StartsWith("Aggiornata", StringComparison.Ordinal)) && status.Name.Contains("2 doc"),
            "the per-folder status");
        var ocr = UiWait.ById(app.MainWindow, "Settings_Rag_Ocr_Switch", ControlType.Button);
        Assert.Equal(ToggleState.Off, ocr.Patterns.Toggle.Pattern.ToggleState.Value);   // OCR is opt-in
        UiWait.ById(app.MainWindow, "Settings_Rag_Profile_ComboBox", ControlType.ComboBox);
        var offline = UiWait.ById(app.MainWindow, "Settings_Rag_StrictOffline_Switch", ControlType.Button);
        Assert.False(offline.IsEnabled);   // Corporate is offline by construction, shown as such
    });

    private static void SendInChat(UiTestApplication app, string question)
    {
        var main = new MainWindowPage(app.MainWindow);
        main.Click("Navigation_Chat_Item", ControlType.ListItem);
        new ChatPage(app.MainWindow).SendPrompt(question);
    }

    private static void EnableDocumentsInChat(UiTestApplication app)
    {
        var main = new MainWindowPage(app.MainWindow);
        main.Click("Navigation_Chat_Item", ControlType.ListItem);
        UiWait.ById(app.MainWindow, "Chat_Documents_Button", ControlType.Button).AsButton().Invoke();
        var toggle = UiWait.ById(app.MainWindow, "Chat_Documents_Switch", ControlType.Button);
        UiWait.For(() => { if (toggle.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On) toggle.Patterns.Toggle.Pattern.Toggle(); return toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On; }, "Documents switch on");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
    }

    [Fact, Trait("Category", "DocSearch"), Trait("Category", "Chat")]
    public void Chat_with_documents_answers_a_lookup_from_the_folder_and_shows_the_citation() => Run(
        nameof(Chat_with_documents_answers_a_lookup_from_the_folder_and_shows_the_citation), (app, core, folder) =>
    {
        core.IndexAndWait(core.AddFolder(folder));
        EnableDocumentsInChat(app);
        SendInChat(app, "where is ZQ_4242 described");
        UiWait.For(() => AllText(app).Any(t => t.Contains("12 litres per minute")), "the document answer", TimeSpan.FromSeconds(60));
        UiWait.For(() => AllText(app).Any(t => t.Contains("Retrieved context") && t.Contains("maintenance.md")), "the citation footer", TimeSpan.FromSeconds(30));
    });

    [Fact, Trait("Category", "DocSearch"), Trait("Category", "Chat")]
    public void Chat_with_documents_says_not_enough_information_when_the_folder_does_not_contain_the_answer() => Run(
        nameof(Chat_with_documents_says_not_enough_information_when_the_folder_does_not_contain_the_answer), (app, core, folder) =>
    {
        core.IndexAndWait(core.AddFolder(folder));
        EnableDocumentsInChat(app);
        SendInChat(app, "what is the torque of the quantum flux capacitor");
        UiWait.For(() => AllText(app).Any(t => t.Contains("Not enough information in the selected documents")), "the explicit refusal to guess", TimeSpan.FromSeconds(60));
        Assert.DoesNotContain(AllText(app), t => t.Contains("Retrieved context"));
    });
}
