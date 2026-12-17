using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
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

    [Theory]
    [InlineData("alias")]
    [InlineData("unsupported")]
    [InlineData("normal")]
    [InlineData("empty")]
    public void Saved_runtime_mapping_is_loaded_into_editor_only_if_every_button_can_survive_round_trip(string shape)
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-controller-review-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RawPadMappingStore(directory);
            var mapping = new PadMapping();
            if (shape != "empty") mapping.Buttons[1] = Xbox360Report.A;
            if (shape == "alias") mapping.Buttons[2] = Xbox360Report.A;
            if (shape == "unsupported") mapping.Buttons[2] = 0x0800;
            if (shape == "normal") mapping.Buttons[2] = Xbox360Report.DpadLeft;
            Assert.True(store.Save("synthetic-pad", mapping, out _));
            string path = Assert.Single(Directory.GetFiles(directory));
            byte[] before = File.ReadAllBytes(path);
            var loaded = Assert.IsType<PadMapping>(store.Load("synthetic-pad", out string? error));
            Assert.Null(error);
            Assert.Equal(mapping.Buttons, loaded.Buttons);
            Assert.Equal(shape is "normal" or "empty",
                RawMappingWizardModel.CanRepresentStoredButtons(loaded, [Xbox360Report.A, Xbox360Report.DpadLeft]));
            if (shape == "alias")
            {
                // Each physical input still triggers A independently at runtime.
                var first = GenericPadMapper.Map(new RawGamepadState([false, true, false], [], -1), loaded);
                var second = GenericPadMapper.Map(new RawGamepadState([false, false, true], [], -1), loaded);
                Assert.Equal(Xbox360Report.A, first.Buttons);
                Assert.Equal(Xbox360Report.A, second.Buttons);
            }
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("LoadGameProfileAsync")]
    [InlineData("LoadRawMappingAsync")]
    public void Mapping_load_control_checks_exact_editor_shape_before_filling_any_box(string operation)
    {
        string panel = ReadView("GamingDevicesPanel.cs");
        int start = panel.IndexOf("private Task " + operation + "()", StringComparison.Ordinal);
        int check = panel.IndexOf("!CanShowStoredRawMapping(loaded)", start, StringComparison.Ordinal);
        int report = panel.IndexOf("ReportUnrepresentableRawMapping();", start, StringComparison.Ordinal);
        int apply = panel.IndexOf("ApplyRawMapping(loaded);", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && check > start && report > check && apply > report);
        Assert.Contains("CanRepresentStoredButtons(mapping, ButtonBoxes.Select(box => box.Bit))", panel);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Flattening_save_never_runs_for_an_unrepresentable_exact_target(bool game, bool protectedExisting)
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-controller-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var raw = new RawPadMappingStore(Path.Combine(directory, "raw"));
            var profiles = new GamePadProfileStore(Path.Combine(directory, "games"), raw);
            const string pad = "synthetic-pad", selectedGame = "synthetic-game";
            var savedMapping = new PadMapping();
            savedMapping.Buttons[1] = Xbox360Report.A;
            var protectedMapping = savedMapping.Clone();
            protectedMapping.Buttons[2] = Xbox360Report.A;
            // A raw fallback must not block new overrides. Only the exact game
            // file may block an edit submitted to the game profile store.
            Assert.True(raw.Save(pad, game || protectedExisting ? protectedMapping : savedMapping, out _));
            if (game && protectedExisting) Assert.True(profiles.Save(selectedGame, pad, protectedMapping, out _));

            var before = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, File.ReadAllBytes);
            int calls = 0;
            var result = RawMappingWizardModel.SaveWithoutFlatteningStoredButtons(
                () => (game ? profiles.Load(selectedGame, pad, out string? error) : raw.Load(pad, out error), error),
                [Xbox360Report.A], () =>
                {
                    calls++;
                    return game ? profiles.Save(selectedGame, pad, savedMapping, out _) : raw.Save(pad, savedMapping, out _);
                });

            Assert.Equal(protectedExisting ? RawMappingWizardModel.StoredEditResult.Unrepresentable
                : RawMappingWizardModel.StoredEditResult.Saved, result);
            Assert.Equal(protectedExisting ? 0 : 1, calls);
            foreach (var (path, bytes) in before)
                Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(before.Count + (game && !protectedExisting ? 1 : 0),
                Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("SaveRawMappingAsync", "store.Load(id, out saveError)", "store.Save(id, mapping, out saveError)")]
    [InlineData("SaveGameProfileAsync", "profiles.Load(game, device, out string? error)", "profiles.Save(game, device, mapping, out _)")]
    public void Mapping_save_checks_the_exact_target_not_a_fallback(string operation, string load, string save)
    {
        string panel = ReadView("GamingDevicesPanel.cs");
        int start = panel.IndexOf("private Task " + operation + "()", StringComparison.Ordinal);
        int end = panel.IndexOf("return Task.CompletedTask;\n    }", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string body = panel[start..end];
        Assert.Contains("RawMappingWizardModel.SaveWithoutFlatteningStoredButtons", body);
        Assert.Contains(load, body);
        Assert.Contains(save, body);
        Assert.Contains("StoredEditResult.Unrepresentable", body);
        Assert.DoesNotContain(".Resolve(", body);
    }

    private static string ReadView(string name)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir, "src", "PaRuX.App", "Views", name));
    }
}
