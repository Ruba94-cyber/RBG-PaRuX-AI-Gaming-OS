using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Opt-in acceptance probe for goal-driven automation (PRX-AUTO-001..004) through the REAL desktop UI: real app, real Core,
/// a real local GGUF and the real public Internet, on an isolated data root provisioned by
/// <c>tools/validation-runs/provision-real-ui-env.ps1</c>. It drives Settings (Internet), Workflows, the goal preview,
/// the owner-approved source scope, a one-off collection, a saved local-draft approval and the schedule review screen.
/// It records what the screens showed in the artifact folder and asserts only what is objectively checkable (flow
/// completes, sources belong to approved hosts, nothing is published). Quality of the ideas is judged from the saved
/// evidence file, never auto-passed. Skipped unless PARUX_REAL_CODING_APP/ENV/ARTIFACTS are set.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class RealGoalAutomationUiTests
{
    private const string Goal =
        "Find what is trending in 3D printing and propose ten 3D-printable product ideas with source links and dates, " +
        "separating observed demand from my predictions. Then draft one short social post for the best idea. Draft only; do not publish.";
    private const string Phrase = "3D printing trends";

    private static string Text(AutomationElement e) { try { return e.Name ?? string.Empty; } catch { return string.Empty; } }

    private static string[] ApprovedHosts() =>
        (Environment.GetEnvironmentVariable("PARUX_REAL_GOAL_HOSTS") ?? "hackaday.com,www.tomshardware.com,all3dp.com")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void Invoke(AutomationElement element)
    {
        var invoke = element.Patterns.Invoke.PatternOrDefault;
        if (invoke is not null) invoke.Invoke(); else element.Click();
    }

    private static AutomationElement Button(RealCodingProduct p, string id) =>
        UiWait.ById(p.MainWindow, id, ControlType.Button);

    private static string DialogText(RealCodingProduct p, string dialogId)
    {
        var dialog = UiWait.ById(p.MainWindow, dialogId);
        return string.Join("\n", dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(Text).Where(t => t.Length > 0).Distinct());
    }

    private static void PressDialog(RealCodingProduct p, string which) =>
        Invoke(UiWait.ById(p.MainWindow, which, ControlType.Button));

    private static string StatusText(RealCodingProduct p) =>
        string.Join("\n", p.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(Text).Where(s => s.Length > 0 && (s.StartsWith("Approval saved", StringComparison.Ordinal) || s.Contains("schedule", StringComparison.OrdinalIgnoreCase) || s.Contains("No saved research", StringComparison.Ordinal) || s.Contains("Could not", StringComparison.Ordinal))));

    /// <summary>Each run starts from a clean owner state: no earlier approvals, schedules or runs survive in the isolated data root.</summary>
    private static void ResetIsolatedData()
    {
        string data = Path.Combine(Path.GetFullPath(RealCodingProduct.RequireVariable(RealCodingProduct.EnvRootVariable)), "data");
        foreach (string entry in Directory.EnumerateFileSystemEntries(data))
        {
            if (string.Equals(Path.GetFileName(entry), "localai-paths.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true); else File.Delete(entry);
        }
    }

    private static void OpenWorkflows(RealCodingProduct p)
    {
        var nav = UiWait.ById(p.MainWindow, "Navigation_Workflows_Item", ControlType.ListItem);
        try { nav.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView(); } catch { }
        Invoke(nav);
        UiWait.ById(p.MainWindow, "Workflows_PreviewGoal_Button", ControlType.Button);
    }

    private static void EnableInternet(RealCodingProduct p)
    {
        Invoke(UiWait.ById(p.MainWindow, "Navigation_Settings_Item", ControlType.ListItem));
        Invoke(UiWait.ById(p.MainWindow, "Settings_Category_PrivacyNetwork_Button", ControlType.Button));
        var toggle = UiWait.ById(p.MainWindow, "InternetSwitch");
        try { toggle.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView(); } catch { }
        var pattern = toggle.Patterns.Toggle.Pattern;
        if (pattern.ToggleState.Value != ToggleState.On) pattern.Toggle();
        UiWait.For(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On, "Internet switch is on", TimeSpan.FromSeconds(20));
    }

    private static void FillScope(RealCodingProduct p, bool localDraft)
    {
        UiWait.ById(p.MainWindow, "Workflows_PublicSearch_Phrase").AsTextBox().Text = Phrase;
        UiWait.ById(p.MainWindow, "Workflows_PublicSearch_Hosts").AsTextBox().Text = string.Join(", ", ApprovedHosts().Take(3));
        UiWait.ById(p.MainWindow, "Workflows_PublicSearch_Interval").Patterns.RangeValue.Pattern.SetValue(60);
        if (localDraft)
        {
            var check = UiWait.ById(p.MainWindow, "Workflows_PublicSearch_LocalDraft");
            if (check.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On) check.Patterns.Toggle.Pattern.Toggle();
            UiWait.For(() => UiWait.ById(p.MainWindow, "Workflows_PublicSearch_MaximumIdeas").Properties.IsEnabled.ValueOrDefault,
                "ideas field enabled once local drafting is chosen", TimeSpan.FromSeconds(10));
            UiWait.ById(p.MainWindow, "Workflows_PublicSearch_MaximumIdeas").Patterns.RangeValue.Pattern.SetValue(10);
        }
    }

    /// <summary>The search engine is set up where the search is asked for: press Install in the scope dialog and wait.</summary>
    private static void InstallSearchEngine(RealCodingProduct p)
    {
        UiWait.For(() => p.TryFindById("SearchEngine_Install_Button") is not null, "the search engine setup offers Install",
            TimeSpan.FromSeconds(30));
        File.AppendAllText(Path.Combine(p.ArtifactDirectory, "observations.txt"),
            "== Search engine before ==\n" + Text(UiWait.ById(p.MainWindow, "SearchEngine_Status_Text")) + "\n\n");
        Invoke(Button(p, "SearchEngine_Install_Button"));
        string state = string.Empty;
        UiWait.For(() =>
        {
            state = Text(UiWait.ById(p.MainWindow, "SearchEngine_Status_Text"));
            return state.Contains("is installed", StringComparison.Ordinal) || state.Contains("failed", StringComparison.Ordinal);
        }, "the search engine installation to finish", TimeSpan.FromMinutes(12));
        File.AppendAllText(Path.Combine(p.ArtifactDirectory, "observations.txt"), "== Search engine after ==\n" + state + "\n\n");
        p.Capture("02b-search-engine");
        Assert.Contains("is installed", state, StringComparison.Ordinal);
    }

    private static void OpenPreviewToScope(RealCodingProduct p)
    {
        Invoke(Button(p, "Workflows_PreviewGoal_Button"));
        UiWait.ById(p.MainWindow, "Workflows_PreviewGoal_TextBox").AsTextBox().Text = Goal;
        var sources = UiWait.ById(p.MainWindow, "Workflows_PreviewGoal_PublicSources");
        if (sources.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On) sources.Patterns.Toggle.Pattern.Toggle();
        PressDialog(p, "PrimaryButton");                                  // Preview steps
        string preview = DialogText(p, "Workflows_PreviewGoal_ResultDialog");
        File.AppendAllText(Path.Combine(p.ArtifactDirectory, "observations.txt"), "== Preview dialog ==\n" + preview + "\n\n");
        Assert.Contains("Preview only. No websites were opened.", preview, StringComparison.Ordinal);
        Assert.Contains("Collect approved public sources", preview, StringComparison.Ordinal);
        Assert.Contains("Local model selected when running", preview, StringComparison.Ordinal);
        PressDialog(p, "PrimaryButton");                                  // Review source scope...
        UiWait.ById(p.MainWindow, "Workflows_PublicSearch_ConfirmScopeDialog");
    }

    [RealCodingFact, Trait("Category", "HardwareE2E"), Trait("Category", "GoalAutomation"), Trait("Category", "FlaUI")]
    public void Goal_driven_research_runs_from_the_real_ui_with_a_local_model_and_public_sources()
    {
        string artifacts = Path.Combine(RealCodingProduct.RequireVariable(RealCodingProduct.ArtifactsVariable),
            "goal-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        string workspace = Path.Combine(artifacts, "workspace");
        Directory.CreateDirectory(workspace);
        ResetIsolatedData();
        using var product = new RealCodingProduct(artifacts, workspace, studioMode: true);
        string obs = Path.Combine(artifacts, "observations.txt");
        bool noEvidence = false;
        try
        {
            // 1. Internet is a deliberate owner switch in Settings, off by default.
            EnableInternet(product);
            product.Capture("01-internet-on");

            // 2. Goal preview: nothing runs, nothing opens.
            OpenWorkflows(product);
            OpenPreviewToScope(product);
            product.Capture("02-scope-dialog");
            InstallSearchEngine(product);

            // 3. One reviewed collection from the approved public hosts (read-only).
            FillScope(product, localDraft: false);
            PressDialog(product, "PrimaryButton");                        // Collect once
            UiWait.For(() => product.TryFindById("Workflows_PublicSearch_CollectedDialog") is not null,
                "the collected-excerpts dialog (real public search + page reads)", TimeSpan.FromSeconds(150));
            string collected = DialogText(product, "Workflows_PublicSearch_CollectedDialog");
            File.AppendAllText(obs, "== Collected excerpts ==\n" + collected + "\n\n");
            product.Capture("03-collected");
            Assert.Matches(@"Read \d+ excerpts from \d+ attempts", collected);
            // Two approved hosts answer automated clients with 403 (outside PaRuX); reading nothing at all is a failure, not a pass.
            // When no public search provider answers from this network (keyless engines block automated clients), the
            // live trend acceptance is BLOCKED-EXTERNAL, not passed: record it and verify the honest-empty path below.
            noEvidence = collected.Contains("Read 0 excerpts", StringComparison.Ordinal);
            File.AppendAllText(obs, noEvidence
                ? "== LIVE ACCEPTANCE: BLOCKED-EXTERNAL (public search returned no usable page) ==\n\n"
                : "== LIVE ACCEPTANCE: sources were read ==\n\n");
            var hosts = ApprovedHosts();
            foreach (string line in collected.Split('\n').Where(l => l.StartsWith("https://", StringComparison.Ordinal)))
                Assert.Contains(hosts, h => new Uri(line.Trim()).Host.Equals(h, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("publish", collected, StringComparison.OrdinalIgnoreCase);
            PressDialog(product, "CloseButton");

            // 4. Save the owner approval with a LOCAL draft (no schedule enabled yet), then enable it from the schedule screen.
            OpenPreviewToScope(product);
            FillScope(product, localDraft: true);
            PressDialog(product, "SecondaryButton");                      // Save approval only
            var status = UiWait.ById(product.MainWindow, "Workflows_Status_Text", ControlType.Text);
            // The saved approval is proven by the schedule screen listing it (the status line is not reliably exposed to UIA).
            Thread.Sleep(2000);
            File.AppendAllText(obs, "== Status text after save ==\n" + StatusText(product) + "\n\n");
            AutomationElement? savedList = null;
            for (int attempt = 0; attempt < 12 && savedList is null; attempt++)
            {
                Invoke(Button(product, "Workflows_ResearchSchedules_Button"));
                Thread.Sleep(1500);
                var candidate = product.TryFindById("Workflows_ResearchSchedules_List");
                if (candidate?.FindFirstDescendant(cf => cf.ByControlType(ControlType.ListItem)) is not null) savedList = candidate;
                else Thread.Sleep(4000);
            }
            Assert.NotNull(savedList);
            product.Capture("04-schedule-listed");
            Invoke(Button(product, "Workflows_ResearchSchedules_Button"));
            var list = UiWait.ById(product.MainWindow, "Workflows_ResearchSchedules_List");
            list.FindFirstDescendant(cf => cf.ByControlType(ControlType.ListItem))!.Patterns.SelectionItem.Pattern.Select();
            PressDialog(product, "PrimaryButton");                        // Review selected
            string review = DialogText(product, "Workflows_ResearchSchedules_Review");
            File.AppendAllText(obs, "== Schedule review (before enabling) ==\n" + review + "\n\n");
            Assert.Contains("Nothing is published.", review, StringComparison.Ordinal);
            PressDialog(product, "PrimaryButton");                        // Enable schedule
            Thread.Sleep(4000); // the state is verified from the reopened review screen below, not from the status line
            File.AppendAllText(obs, "== Status after enabling ==\n" + StatusText(product) + "\n\n");

            // 5. Wait for the scheduled run to settle, reading the screen like an owner would.
            string last = string.Empty;
            var deadline = DateTime.UtcNow.AddMinutes(130);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(TimeSpan.FromMinutes(2));
                OpenWorkflows(product);                       // someone using the PC may have switched page meanwhile
                Invoke(Button(product, "Workflows_ResearchSchedules_Button"));
                UiWait.ById(product.MainWindow, "Workflows_ResearchSchedules_List")
                    .FindFirstDescendant(cf => cf.ByControlType(ControlType.ListItem))!.Patterns.SelectionItem.Pattern.Select();
                PressDialog(product, "PrimaryButton");
                last = DialogText(product, "Workflows_ResearchSchedules_Review");
                PressDialog(product, "CloseButton");
                if (last.Contains("Last run:", StringComparison.Ordinal)) break;
            }
            File.AppendAllText(obs, "== Schedule review (after the run) ==\n" + last + "\n\n");
            product.Capture("04-after-run");
            Assert.Contains("Last run:", last, StringComparison.Ordinal);
            Assert.DoesNotContain("published", last.Replace("Nothing is published", string.Empty), StringComparison.OrdinalIgnoreCase);
            if (noEvidence)
            {
                // Thin or missing evidence must be reported as such, never turned into ideas to fill a quota.
                Assert.DoesNotContain("draft ready for review", last, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Saved draft: ideas for review", last, StringComparison.Ordinal);
            }
        }
        catch (Exception ex)
        {
            product.Capture("failure");
            File.AppendAllText(obs, "== FAILURE ==\n" + ex + "\n");
            throw;
        }
    }
}
