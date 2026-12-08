using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>"Automatic checks" Settings section, bound to /api/v1/maintenance/settings, /status and /run-now.</summary>
    public sealed partial class SettingsView
    {
        // True until the first status read has populated the controls: XAML initialisation raises
        // Toggled/ValueChanged before every control exists, which used to throw (and would have saved defaults).
        private bool _autoCheckLoading = true;
        private bool _autoCheckBusy;

        private MediaLaneControl? _mediaLane;

        /// <summary>Content lane (Standard / Uncensored / Automatic) for media generation; the same control and setting as the Create tabs.</summary>
        private async Task RefreshMediaLaneAsync()
        {
            if (MediaLaneHost == null) return;
            if (_mediaLane == null)
            {
                _mediaLane = new MediaLaneControl("Settings_Media");
                MediaLaneHost.Children.Add(_mediaLane);
            }
            await _mediaLane.RefreshAsync();
        }

        public async Task RefreshAutoCheckAsync(CancellationToken ct = default)
        {
            if (Settings_AutoCheck_Enabled_Toggle == null || Settings_AutoCheck_Interval_Box == null) return;
            try
            {
                MaintenanceStatusDto status = await AutoMaintenanceClient.Current.GetStatusAsync(ct);
                ApplyAutoCheck(status);
                if (Settings_AutoCheck_Status_Text != null) Settings_AutoCheck_Status_Text.Text = string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Write("RefreshAutoCheckAsync failed: " + ex.Message);
                _autoCheckLoading = false;
                if (Settings_AutoCheck_Status_Text != null)
                    Settings_AutoCheck_Status_Text.Text = T("Automatic checks could not be read: ", "Impossibile leggere i controlli automatici: ") + ex.Message;
            }
        }

        private void ApplyAutoCheck(MaintenanceStatusDto status)
        {
            _autoCheckLoading = true;
            try
            {
                Settings_AutoCheck_Enabled_Toggle.IsOn = status.Settings.Enabled;
                Settings_AutoCheck_Interval_Box.Value = status.Settings.IntervalHours;
                Settings_AutoCheck_Interval_Box.IsEnabled = status.Settings.Enabled;
                if (Settings_AutoCheck_RuntimeUpdate_Toggle != null)
                {
                    BackgroundDownloadsChoiceView choice = BackgroundDownloadsChoice.Build(status.Settings.KeepRuntimesUpdated, CorporateMode.IsActive);
                    Settings_AutoCheck_RuntimeUpdate_Toggle.IsOn = choice.IsOn;
                    Settings_AutoCheck_RuntimeUpdate_Toggle.IsEnabled = choice.CanChange;
                    if (Settings_AutoCheck_RuntimeUpdate_Explanation_Text != null)
                        Settings_AutoCheck_RuntimeUpdate_Explanation_Text.Text = T(choice.ExplanationEn + " " + choice.StateEn, choice.ExplanationIt + " " + choice.StateIt);
                }
                if (Settings_AutoCheck_MediaOptimize_Toggle != null)
                {
                    Settings_AutoCheck_MediaOptimize_Toggle.IsOn = status.Settings.AutoOptimizeMedia;
                    if (Settings_AutoCheck_Tuning_Explanation_Text != null)
                        Settings_AutoCheck_Tuning_Explanation_Text.Text = ModelTuningPresenter.SettingsExplanation;
                }
                if (Settings_AutoCheck_MediaOptimize_Text != null && !_mediaOptimizeBusy)
                    Settings_AutoCheck_MediaOptimize_Text.Text = MaintenancePresenter.SummarizeMediaOptimization(status.MediaOptimization);
                if (Settings_AutoCheck_RuntimeUpdate_Text != null)
                    Settings_AutoCheck_RuntimeUpdate_Text.Text = MaintenancePresenter.SummarizeRuntimeUpdate(status, DateTime.UtcNow);
                if (Settings_AutoCheck_LastRun_Text != null)
                    Settings_AutoCheck_LastRun_Text.Text = MaintenancePresenter.SummarizeLastRun(status, DateTime.UtcNow);
            }
            finally { _autoCheckLoading = false; }
        }

        private async void AutoCheckEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_autoCheckLoading) return;
            await SaveAutoCheckAsync();
        }

        private async void AutoCheckRuntimeUpdateToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_autoCheckLoading) return;
            await SaveAutoCheckAsync();
        }

        private async void AutoCheckMediaOptimizeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_autoCheckLoading) return;
            await SaveAutoCheckAsync();
        }

        private bool _mediaOptimizeBusy;

        private async void AutoCheckMediaOptimize_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaOptimizeBusy) return;
            _mediaOptimizeBusy = true;
            Settings_AutoCheck_MediaOptimize_Button.IsEnabled = false;
            Settings_AutoCheck_MediaOptimizeCancel_Button.Visibility = Visibility.Visible;
            Settings_AutoCheck_MediaOptimize_Text.Text = T("Optimizing the media engine: starting...", "Ottimizzazione del motore multimediale: avvio in corso...");
            try
            {
                bool verifyInputs = Settings_AutoCheck_MediaOptimizeVerifyInputs_Check.IsChecked == true;
                Settings_AutoCheck_MediaOptimizeVerifyInputs_Check.IsChecked = false;
                MediaOptimizationStatusDto status = await AutoMaintenanceClient.Current.StartMediaOptimizationAsync(
                    CancellationToken.None, verifyInputs);
                // The run is a background job on the server (minutes long): poll its status until it stops, so the page stays responsive.
                for (int i = 0; i < 2400; i++)
                {
                    await Task.Delay(1500);
                    status = await AutoMaintenanceClient.Current.GetMediaOptimizationAsync(CancellationToken.None);
                    Settings_AutoCheck_MediaOptimize_Text.Text = MaintenancePresenter.SummarizeMediaOptimization(status);
                    if (status.Phase is "done" or "idle" or "cancelled") break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Settings_AutoCheck_MediaOptimize_Text.Text = T("Media engine optimisation failed: ", "Ottimizzazione del motore multimediale non riuscita: ") + ex.Message;
            }
            finally
            {
                _mediaOptimizeBusy = false;
                Settings_AutoCheck_MediaOptimize_Button.IsEnabled = true;
                Settings_AutoCheck_MediaOptimizeCancel_Button.Visibility = Visibility.Collapsed;
            }
        }

        private async void AutoCheckMediaOptimizeCancel_Click(object sender, RoutedEventArgs e)
        {
            try { await AutoMaintenanceClient.Current.CancelMediaOptimizationAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log.Write("Cancel media optimisation failed: " + ex.Message); }
        }

        private bool _runtimeUpdateBusy;

        private static StackPanel CreateBusyButtonContent(string text)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            return panel;
        }

        private async void AutoCheckRuntimeUpdateNow_Click(object sender, RoutedEventArgs e)
        {
            if (_runtimeUpdateBusy) return;
            _runtimeUpdateBusy = true;
            object? originalContent = Settings_AutoCheck_RuntimeUpdate_Button.Content;
            Settings_AutoCheck_RuntimeUpdate_Button.IsEnabled = false;
            Settings_AutoCheck_RuntimeUpdate_Button.Content = CreateBusyButtonContent(T("Checking…", "Controllo…"));
            Settings_AutoCheck_Status_Text.Text = T("Updating PaRuX-managed runtimes…", "Aggiornamento dei runtime gestiti da PaRuX…");
            try
            {
                RuntimeUpdateRunDto run = await AutoMaintenanceClient.Current.RunRuntimeUpdateNowAsync(CancellationToken.None);
                await RefreshAutoCheckAsync();
                Settings_AutoCheck_Status_Text.Text = run.Outcome == "busy"
                    ? T("Another runtime update is already running.", "Un altro aggiornamento dei runtime è già in corso.")
                    : (run.Steps.Count > 0 ? run.Steps[^1] : T("Runtime update finished.", "Aggiornamento dei runtime terminato."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Settings_AutoCheck_Status_Text.Text = T("Runtime update failed: ", "Aggiornamento dei runtime non riuscito: ") + ex.Message;
            }
            finally
            {
                _runtimeUpdateBusy = false;
                Settings_AutoCheck_RuntimeUpdate_Button.Content = originalContent;
                Settings_AutoCheck_RuntimeUpdate_Button.IsEnabled = true;
            }
        }

        private async void AutoCheckIntervalBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_autoCheckLoading) return;
            await SaveAutoCheckAsync();
        }

        private async Task SaveAutoCheckAsync()
        {
            if (Settings_AutoCheck_Enabled_Toggle == null || Settings_AutoCheck_Interval_Box == null
                || Settings_AutoCheck_RuntimeUpdate_Toggle == null || Settings_AutoCheck_MediaOptimize_Toggle == null)
                return;
            bool enabled = Settings_AutoCheck_Enabled_Toggle.IsOn;
            double hours = Settings_AutoCheck_Interval_Box.Value;
            bool keepRuntimes = BackgroundDownloadsChoice.Requested(Settings_AutoCheck_RuntimeUpdate_Toggle.IsOn, CorporateMode.IsActive);
            bool autoOptimize = Settings_AutoCheck_MediaOptimize_Toggle.IsOn;
            try
            {
                MaintenanceSettingsDto saved = await AutoMaintenanceClient.Current.SetSettingsAsync(enabled, hours, CancellationToken.None, keepRuntimes, autoOptimize);
                _autoCheckLoading = true;
                try
                {
                    Settings_AutoCheck_RuntimeUpdate_Toggle.IsOn = saved.KeepRuntimesUpdated;
                    if (Settings_AutoCheck_RuntimeUpdate_Explanation_Text != null)
                    {
                        BackgroundDownloadsChoiceView c = BackgroundDownloadsChoice.Build(saved.KeepRuntimesUpdated, CorporateMode.IsActive);
                        Settings_AutoCheck_RuntimeUpdate_Explanation_Text.Text = T(c.ExplanationEn + " " + c.StateEn, c.ExplanationIt + " " + c.StateIt);
                    }
                    Settings_AutoCheck_MediaOptimize_Toggle.IsOn = saved.AutoOptimizeMedia;
                    Settings_AutoCheck_Enabled_Toggle.IsOn = saved.Enabled;
                    Settings_AutoCheck_Interval_Box.Value = saved.IntervalHours;
                    Settings_AutoCheck_Interval_Box.IsEnabled = saved.Enabled;
                }
                finally { _autoCheckLoading = false; }
                Settings_AutoCheck_Status_Text.Text = T("Saved.", "Salvato.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Settings_AutoCheck_Status_Text.Text = T("Could not save: ", "Impossibile salvare: ") + ex.Message;
                await RefreshAutoCheckAsync();
            }
        }

        private async void AutoCheckNow_Click(object sender, RoutedEventArgs e)
        {
            if (_autoCheckBusy) return;
            _autoCheckBusy = true;
            object? originalContent = Settings_AutoCheck_CheckNow_Button.Content;
            Settings_AutoCheck_CheckNow_Button.IsEnabled = false;
            Settings_AutoCheck_CheckNow_Button.Content = CreateBusyButtonContent(T("Checking…", "Controllo…"));
            Settings_AutoCheck_Status_Text.Text = T("Checking…", "Controllo in corso…");
            try
            {
                MaintenanceLastReportDto report = await AutoMaintenanceClient.Current.RunNowAsync(CancellationToken.None);
                await RefreshAutoCheckAsync();
                Settings_AutoCheck_Status_Text.Text = report.Outcome == "busy"
                    ? T("Another check is already running.", "Un altro controllo è già in corso.")
                    : T("Check finished.", "Controllo terminato.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Settings_AutoCheck_Status_Text.Text = T("Check failed: ", "Controllo non riuscito: ") + ex.Message;
            }
            finally
            {
                _autoCheckBusy = false;
                Settings_AutoCheck_CheckNow_Button.Content = originalContent;
                Settings_AutoCheck_CheckNow_Button.IsEnabled = true;
            }
        }
    }
}
