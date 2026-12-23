using System;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Small non-modal "Tuning for your PC" status. <see cref="Mode.Hub"/> is an InfoBar (running job, or the latest result for a few
    /// minutes); <see cref="Mode.Line"/> is a compact line for the Chat footer / Create status that shows only while a job is queued
    /// or running. Both offer Cancel and Tune now when queued. It polls the local server every few seconds while it is on screen and hides itself when idle.
    /// </summary>
    public sealed class ModelTuningStatusControl : UserControl
    {
        public enum Mode { Hub, Line }

        private static readonly HttpClient RunNowHttp = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(30));

        private readonly Mode _mode;
        private readonly string? _kind;
        private readonly InfoBar? _bar;
        private readonly StackPanel? _line;
        private readonly ProgressRing? _ring;
        private readonly TextBlock? _lineText;
        private readonly Button? _lineTuneNow;
        private readonly Button? _lineCancel;
        private readonly Button? _barTuneNow;
        private readonly Button? _barCancel;
        private DispatcherTimer? _timer;
        private bool _inFlight;
        private string? _cancelId;
        private string? _tuningKind;
        private string? _dismissedKey;

        public ModelTuningStatusControl(Mode mode, string? kind = null)
        {
            _mode = mode;
            _kind = kind;
            AutomationProperties.SetAutomationId(this, mode == Mode.Hub ? "ModelTuning_Hub_Status" : "ModelTuning_Line_Status");
            // With nothing to report the whole control is collapsed, so its host adds no spacing for it.
            Visibility = Visibility.Collapsed;
            if (mode == Mode.Hub)
            {
                _bar = new InfoBar { IsOpen = false, IsClosable = true, Visibility = Visibility.Collapsed };
                _barTuneNow = new Button
                {
                    Content = UiText.Pick("Tune now", "Ottimizza ora"),
                    Margin = new Thickness(0, 0, 0, 8),
                    Visibility = Visibility.Collapsed
                };
                AutomationProperties.SetAutomationId(_barTuneNow, "ModelTuning_Hub_TuneNow");
                _barTuneNow.Click += async (_, _) => await TuneNowAsync(_barTuneNow);
                _bar.Content = _barTuneNow;
                _barCancel = new Button { Content = UiText.Pick("Cancel", "Annulla") };
                AutomationProperties.SetAutomationId(_barCancel, "ModelTuning_Hub_Cancel");
                _bar.ActionButton = _barCancel;
                _bar.Closed += (_, _) =>
                {
                    _dismissedKey = _bar.Title + "|" + _bar.Message;
                    if (!_bar.IsOpen) Visibility = Visibility.Collapsed;
                };
                _barCancel.Click += async (_, _) => await CancelAsync();
                Content = _bar;
            }
            else
            {
                _line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
                _ring = new ProgressRing { Width = 14, Height = 14, IsActive = false, VerticalAlignment = VerticalAlignment.Center };
                _lineText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 560 };
                _lineTuneNow = new Button
                {
                    Content = UiText.Pick("Tune now", "Ottimizza ora"),
                    Padding = new Thickness(8, 2, 8, 2),
                    Visibility = Visibility.Collapsed
                };
                AutomationProperties.SetAutomationId(_lineTuneNow, "ModelTuning_Line_TuneNow");
                _lineTuneNow.Click += async (_, _) => await TuneNowAsync(_lineTuneNow);
                _lineCancel = new Button { Content = UiText.Pick("Cancel", "Annulla"), Padding = new Thickness(8, 2, 8, 2) };
                AutomationProperties.SetAutomationId(_lineCancel, "ModelTuning_Line_Cancel");
                _lineCancel.Click += async (_, _) => await CancelAsync();
                _line.Children.Add(_ring);
                _line.Children.Add(_lineText);
                _line.Children.Add(_lineTuneNow);
                _line.Children.Add(_lineCancel);
                Content = _line;
            }
            Loaded += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Start);
            Unloaded += (_, _) => { _timer?.Stop(); _timer = null; };
        }

        private void Start()
        {
            if (_timer != null) return;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _timer.Tick += async (_, _) => { if (!UiPollCadence.IsWindowHidden()) await RefreshAsync(); };
            _timer.Start();
            _ = RefreshAsync();
        }

        private async Task RefreshAsync()
        {
            if (_inFlight) return;
            _inFlight = true;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                ModelTuningStatusDto status = await AutoMaintenanceClient.Current.GetTuningAsync(cts.Token);
                Apply(ModelTuningPresenter.Present(status, DateTime.UtcNow, activeOnly: _mode == Mode.Line, kind: _kind));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Server not reachable or not ready: stay quiet, the status is advisory.
            }
            finally { _inFlight = false; }
        }

        private void Apply(ModelTuningViewModel vm)
        {
            _cancelId = vm.CancelId;
            _tuningKind = vm.Kind;
            if (_mode == Mode.Hub)
            {
                if (_bar is null || _barCancel is null || _barTuneNow is null) return;
                string key = vm.Title + "|" + vm.Detail;
                if (!vm.Visible || (_dismissedKey == key && !vm.CanCancel))
                {
                    _bar.IsOpen = false;
                    _bar.Visibility = Visibility = Visibility.Collapsed;
                    return;
                }
                _bar.Title = vm.Title;
                _bar.Message = string.IsNullOrEmpty(vm.ProposalText) ? vm.Detail : vm.Detail + " " + vm.ProposalText;
                _bar.Severity = vm.Severity switch
                {
                    "success" => InfoBarSeverity.Success,
                    "warning" => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Informational
                };
                _barTuneNow.Visibility = vm.CanRunNow ? Visibility.Visible : Visibility.Collapsed;
                _barTuneNow.IsEnabled = vm.CanRunNow;
                _barCancel.Visibility = vm.CanCancel ? Visibility.Visible : Visibility.Collapsed;
                _bar.Visibility = Visibility = Visibility.Visible;
                _bar.IsOpen = true;
                return;
            }
            if (_line is null || _lineText is null || _ring is null || _lineCancel is null || _lineTuneNow is null) return;
            if (!vm.Visible) { _ring.IsActive = false; _line.Visibility = Visibility = Visibility.Collapsed; return; }
            _lineText.Text = vm.Title + ". " + vm.Detail;
            ToolTipService.SetToolTip(_lineText, vm.Title + ". " + vm.Detail);
            _ring.IsActive = vm.Busy;
            _ring.Visibility = vm.Busy ? Visibility.Visible : Visibility.Collapsed;
            _lineTuneNow.Visibility = vm.CanRunNow ? Visibility.Visible : Visibility.Collapsed;
            _lineTuneNow.IsEnabled = vm.CanRunNow;
            _lineCancel.Visibility = vm.CanCancel ? Visibility.Visible : Visibility.Collapsed;
            _line.Visibility = Visibility = Visibility.Visible;
        }

        private async Task TuneNowAsync(Button trigger)
        {
            trigger.IsEnabled = false;
            string? errorMessage = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (string.Equals(_tuningKind, "media", StringComparison.OrdinalIgnoreCase))
                {
                    await AutoMaintenanceClient.Current.StartMediaOptimizationAsync(cts.Token);
                }
                else
                {
                    ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, cts.Token).ConfigureAwait(false);
                    using var request = new HttpRequestMessage(HttpMethod.Post, bootstrap.Endpoint.TrimEnd('/') + "/api/v1/models/tuning/run-now");
                    request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                    using HttpResponseMessage response = await RunNowHttp.SendAsync(request, cts.Token).ConfigureAwait(false);
                    string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    // The endpoint reports an existing run as 409 Conflict with decision="running".
                    // That is a useful outcome, not a failed request.
                    if (response.StatusCode != HttpStatusCode.Conflict && !response.IsSuccessStatusCode)
                    {
                        errorMessage = ReadServerError(body)
                            ?? UiText.Pick("The server returned HTTP ", "Il server ha restituito HTTP ")
                                + (int)response.StatusCode + ".";
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errorMessage = UiText.Pick("Could not contact the local tuning service: ", "Impossibile contattare il servizio locale di ottimizzazione: ")
                    + ex.Message;
            }
            finally
            {
                trigger.IsEnabled = true;
            }
            await RefreshAsync();
            if (errorMessage != null) ShowRunNowError(errorMessage);
        }

        private static string? ReadServerError(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                using JsonDocument json = JsonDocument.Parse(body);
                JsonElement root = json.RootElement;
                if (root.TryGetProperty("error", out JsonElement error))
                {
                    if (error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("message", out JsonElement message)
                        && message.ValueKind == JsonValueKind.String)
                        return message.GetString();
                    if (error.ValueKind == JsonValueKind.String) return error.GetString();
                }
                if (root.TryGetProperty("detail", out JsonElement detail) && detail.ValueKind == JsonValueKind.String)
                    return detail.GetString();
                if (root.TryGetProperty("title", out JsonElement title) && title.ValueKind == JsonValueKind.String)
                    return title.GetString();
            }
            catch (JsonException) { }
            return null;
        }

        private void ShowRunNowError(string message)
        {
            string title = UiText.Pick("Tuning could not be started", "Impossibile avviare l'ottimizzazione");
            if (_mode == Mode.Hub && _bar != null)
            {
                _bar.Title = title;
                _bar.Message = message;
                _bar.Severity = InfoBarSeverity.Warning;
                _bar.Visibility = Visibility = Visibility.Visible;
                _bar.IsOpen = true;
                return;
            }
            if (_line != null && _lineText != null)
            {
                _lineText.Text = title + ". " + message;
                ToolTipService.SetToolTip(_lineText, _lineText.Text);
                _line.Visibility = Visibility = Visibility.Visible;
            }
        }

        private async Task CancelAsync()
        {
            string? id = _cancelId;
            if (id == null) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await AutoMaintenanceClient.Current.CancelTuningAsync(id, cts.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* already finished */ }
            await RefreshAsync();
        }
    }
}
