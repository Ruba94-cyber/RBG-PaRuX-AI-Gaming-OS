using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ControllerMappingSelectionWiringTests
{
    [Fact]
    public void Selection_changes_retire_guided_mapping_and_refresh_preserves_the_exact_pad()
    {
        string panel = ReadView("GamingDevicesPanel.cs");
        string wizard = ReadView("ControllerMappingWizard.cs");
        Assert.Contains("if (!_refreshingRawDeviceChoices) _onRawEditorSelectionChanged?.Invoke(false);", panel);
        Assert.Contains("string.Equals(previous, device.Id, StringComparison.Ordinal)", panel);
        Assert.Contains("if (!string.Equals(previous, SelectedDeviceId, StringComparison.Ordinal))", panel);
        Assert.Contains("wizard.StopForSelectionChange()", panel);
        Assert.Contains("if (liveToggle.IsOn && !liveView.Start(SelectedDeviceId))", panel);
        Assert.Contains("liveToggle.IsOn = false;", panel);
        Assert.Contains("The boxes still contain the previous edits", panel);
        Assert.Contains("if (_source is null || _preset is null || _applyPreset is null) return;", wizard);
        Assert.Contains("_applyPreset = null;", wizard);
    }

    [Fact]
    public void Guided_learning_owns_the_draft_until_finished_or_stopped()
    {
        string panel = ReadView("GamingDevicesPanel.cs");
        string wizard = ReadView("ControllerMappingWizard.cs");
        Assert.Contains("var wizard = _rawMappingWizard = new ControllerMappingWizard", panel);
        Assert.Contains("internal bool IsRunning => _source is not null;", wizard);
        Assert.Contains("if (_rawMappingWizard?.IsRunning != true) return true;", panel);
        foreach (string operation in new[] { "LoadGameProfileAsync", "SaveGameProfileAsync", "LoadRawMappingAsync", "SaveRawMappingAsync" })
        {
            string beginning = "private Task " + operation + "()";
            int declaration = panel.IndexOf(beginning, StringComparison.Ordinal);
            Assert.True(declaration >= 0);
            string body = panel[(declaration + beginning.Length)..].TrimStart();
            Assert.StartsWith("if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;", body[1..].TrimStart());
        }
        int start = panel.IndexOf("var startWizard = MakeButton(", StringComparison.Ordinal);
        int begin = panel.IndexOf("wizard.Begin(", start, StringComparison.Ordinal);
        Assert.Contains("CanReviewManualMapping(_rawDeviceStatus)", panel[start..begin]);
        Assert.Contains("if (!CanReviewManualMapping(_stepDevice)) return Task.CompletedTask;", panel);
        Assert.Contains("Stop();\n            Ended?.Invoke(message);", wizard.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Retry_restarts_only_the_current_step_capture_and_keeps_draft_mappings()
    {
        string wizard = ReadView("ControllerMappingWizard.cs");
        Assert.Contains("retry.Click += (_, _) => RetryCurrentStep();", wizard);
        int reset = wizard.IndexOf("private void ResetStep()", StringComparison.Ordinal);
        int retry = wizard.IndexOf("private void RetryCurrentStep()", StringComparison.Ordinal);
        int advance = wizard.IndexOf("private void Advance(", StringComparison.Ordinal);
        Assert.True(reset >= 0 && retry > reset && advance > retry);
        Assert.Contains("MappingStep step = _steps[_index];", wizard[reset..retry]);
        Assert.Contains("_sampleWindow = new();", wizard[reset..retry]);
        Assert.Contains("_stepStarted = Stopwatch.GetTimestamp();", wizard[reset..retry]);
        Assert.Contains("_baseline = null;", wizard[reset..retry]);
        Assert.Contains("if (_source is null) return;", wizard[retry..advance]);
        Assert.DoesNotContain("Advance(", wizard[retry..advance]);
        Assert.DoesNotContain("Stop(", wizard[retry..advance]);
        Assert.DoesNotContain("TryOpen(", wizard[retry..advance]);
        Assert.DoesNotContain(".Value =", wizard[reset..advance]);
    }

    private static string ReadView(string name)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir, "src", "PaRuX.App", "Views", name));
    }
}
