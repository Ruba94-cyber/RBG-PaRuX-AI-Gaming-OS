using System.Net.Http;
using System;
using System.Collections.Generic;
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
    /// The compact content-lane selector shared by Create and Settings. The lane is one global setting (GET/POST /api/v1/media/lane),
    /// so every instance shows the same value after Refresh. Wording comes from <see cref="MediaModelPickerPresenter"/>.
    /// </summary>
    public sealed class MediaLaneControl : StackPanel
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly ComboBox _lane = new ComboBox { MinWidth = 150 };
        private readonly TextBlock _hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
        private bool _loading;
        internal Func<string, Task>? WorkspaceWriteLane { get; set; }

        internal void ApplyWorkspaceLane(CreateMediaModelRefresh.Read<MediaLaneStatus>? lane)
        {
            _lane.IsEnabled = lane?.Value is not null;
            if (lane?.Value is { } status)
                Apply(MediaModelPickerPresenter.NormalizeLane(status.Lane));
            else
            {
                _loading = true;
                try { _lane.SelectedIndex = -1; }
                finally { _loading = false; }
                _hint.Text = lane?.Error is { } cause
                    ? T("The content lane could not be read: ", "Impossibile leggere la corsia dei contenuti: ") + cause.Message
                    : string.Empty;
            }
        }

        internal void ReportWorkspaceLaneError(Exception error) =>
            _hint.Text = T("The content lane was not changed: ", "La corsia dei contenuti non è stata cambiata: ") + error.Message;

        public MediaLaneControl(string automationPrefix)
        {
            Spacing = 4;
            foreach (string lane in MediaModelPickerPresenter.Lanes) _lane.Items.Add(lane);
            _lane.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(_lane, automationPrefix + "_Lane_ComboBox");
            AutomationProperties.SetName(_lane, T("Content lane", "Corsia dei contenuti"));
            _lane.SelectionChanged += async (_, _) => await OnLaneChangedAsync();
            var label = new TextBlock { Text = T("Content lane", "Corsia dei contenuti"), FontSize = 11, Opacity = 0.68 };
            Children.Add(label);
            Children.Add(_lane);
            Children.Add(_hint);
            _hint.Text = MediaModelPickerPresenter.LaneHint("Standard");
        }

        public async Task RefreshAsync()
        {
            try
            {
                MediaLaneStatus status = await MediaCheckpointsClient.Current.GetLaneAsync(CancellationToken.None);
                Apply(MediaModelPickerPresenter.NormalizeLane(status.Lane));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _hint.Text = T("The content lane could not be read: ", "Impossibile leggere la corsia dei contenuti: ") + ex.Message;
            }
        }

        private void Apply(string lane)
        {
            _loading = true;
            try
            {
                _lane.SelectedItem = lane;
                _hint.Text = MediaModelPickerPresenter.LaneHint(lane);
            }
            finally { _loading = false; }
        }

        private async Task OnLaneChangedAsync()
        {
            if (_loading || _lane.SelectedItem is not string lane) return;
            if (WorkspaceWriteLane is { } write)
            {
                await write(lane);
                return;
            }
            try
            {
                MediaLaneStatus saved = await MediaCheckpointsClient.Current.SetLaneAsync(lane, CancellationToken.None);
                Apply(MediaModelPickerPresenter.NormalizeLane(saved.Lane));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _hint.Text = T("The content lane was not changed: ", "La corsia dei contenuti non è stata cambiata: ") + ex.Message;
                await RefreshAsync();
            }
        }
    }

    /// <summary>
    /// The per-tab "Model" row: Automatic (recommended) plus every installed model this workflow can run, and the content lane.
    /// Choosing a model pins it through the existing checkpoint override; choosing Automatic clears the pin so the router picks per prompt.
    /// </summary>
    public sealed class MediaModelRow : StackPanel
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly string _idPrefix;
        private readonly ComboBox _model = new ComboBox { MinWidth = 280 };
        private readonly TextBlock _hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2, FontSize = 12, Opacity = 0.7
        };
        private readonly MediaLaneControl _lane;
        private readonly Button _detailsButton = new Button { Content = T("Details", "Dettagli") };
        private IReadOnlyList<MediaModelPickerItem> _items = Array.Empty<MediaModelPickerItem>();
        private string _type;
        private CreateMediaModelRefresh? _workspace;
        private long _kindEpoch;
        private long _detailsEpoch;
        private CancellationTokenSource? _detailsRead;
        private bool _loading;

        /// <param name="type">Checkpoint type: "image", "video" or "edit".</param>
        public MediaModelRow(string type, string idPrefix) : this(type, idPrefix, autoRefresh: true) { }

        internal MediaModelRow(string type, string idPrefix, bool autoRefresh)
        {
            _type = type;
            _idPrefix = idPrefix;
            Spacing = 6;
            Orientation = Orientation.Vertical;
            AutomationProperties.SetAutomationId(_model, idPrefix + "_Model_ComboBox");
            AutomationProperties.SetName(_model, T("Model", "Modello"));
            _model.SelectionChanged += async (_, _) => { RetireDetails(); await OnModelChangedAsync(); };
            Unloaded += (_, _) => RetireDetails();
            _lane = new MediaLaneControl(idPrefix);

            var controls = new Grid { ColumnSpacing = 8 };
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _model.MinWidth = 0;
            _model.HorizontalAlignment = HorizontalAlignment.Stretch;
            controls.Children.Add(_model);
            AutomationProperties.SetAutomationId(_detailsButton, idPrefix + "_ModelDetails_Button");
            AutomationProperties.SetName(_detailsButton, T("View selected model details", "Vedi i dettagli del modello selezionato"));
            _detailsButton.Click += async (_, _) => await ShowDetailsAsync();
            Grid.SetColumn(_detailsButton, 1);
            controls.Children.Add(_detailsButton);
            Children.Add(new TextBlock { Text = T("Model", "Modello"), FontSize = 11, Opacity = 0.68 });
            Children.Add(controls);
            Children.Add(_hint);
            var laneEditor = new Expander
            {
                Header = T("Content preferences", "Preferenze sui contenuti"),
                Content = _lane,
                IsExpanded = false
            };
            AutomationProperties.SetAutomationId(laneEditor, idPrefix + "_ContentLane_Expander");
            Children.Add(laneEditor);
            _model.Items.Add(MediaModelPickerPresenter.AutomaticLabel);
            _model.SelectedIndex = 0;
            if (autoRefresh) Loaded += async (_, _) => await RefreshAsync();
        }

        internal void AttachWorkspaceRefresh(CreateMediaModelRefresh workspace)
        {
            _workspace = workspace;
            _lane.WorkspaceWriteLane = lane =>
            {
                long kindEpoch = _kindEpoch;
                return workspace.MutateAsync(() => MediaCheckpointsClient.Current.SetLaneAsync(lane, CancellationToken.None),
                    error => { if (_kindEpoch == kindEpoch) _lane.ReportWorkspaceLaneError(error); },
                    affectsVideoPreference: true, affectsImagePreference: true);
            };
            ApplyWorkspaceInventory();
        }

        internal void ApplyWorkspaceInventory()
        {
            var batch = _workspace?.Current;
            _lane.ApplyWorkspaceLane(batch?.Lane);
            var status = batch?.ForKind(_type);
            _model.IsEnabled = _detailsButton.IsEnabled = status != null;
            if (status != null)
            {
                ApplyCheckpoint(status);
                return;
            }

            _loading = true;
            try
            {
                _items = Array.Empty<MediaModelPickerItem>();
                _model.Items.Clear();
            }
            finally { _loading = false; }
            _hint.Text = batch?.Checkpoints.Error is { } error
                ? ModelReadError(error)
                : batch is not null
                    ? T("This model type is not reported by PaRuX Core.", "Questo tipo di modello non è segnalato da PaRuX Core.")
                    : string.Empty;
        }

        /// <summary>The Edit tab runs instruction edits on the edit checkpoint and variations on the image checkpoint.</summary>
        public async Task SetTypeAsync(string type)
        {
            if (string.Equals(_type, type, StringComparison.Ordinal)) return;
            RetireDetails();
            _type = type;
            _kindEpoch++;
            if (_workspace is not null) ApplyWorkspaceInventory();
            else await RefreshAsync();
        }

        public async Task RefreshAsync()
        {
            if (_workspace is not null) { ApplyWorkspaceInventory(); return; }
            await _lane.RefreshAsync();
            try
            {
                List<MediaCheckpointStatus> all = await MediaCheckpointsClient.Current.GetCheckpointsAsync(CancellationToken.None);
                MediaCheckpointStatus? status = all.Find(s => string.Equals(s.Type, _type, StringComparison.Ordinal));
                if (status == null) { _hint.Text = T("This model type is not reported by PaRuX Core.", "Questo tipo di modello non è segnalato da PaRuX Core."); return; }
                ApplyCheckpoint(status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _hint.Text = ModelReadError(ex);
            }
        }

        private static string ModelReadError(Exception error) =>
            T("The installed models could not be listed: ", "Impossibile elencare i modelli installati: ") + error.Message;

        private void ApplyCheckpoint(MediaCheckpointStatus status)
        {
            MediaModelPickerState state = MediaModelPickerPresenter.Build(status.CurrentFile, status.IsCheckpointPinned, status.CompatibleFiles,
                status.RoutingUsesOverride, status.RoutingMode, status.IsCheckpointPinned, status.PinnedFile);
            _loading = true;
            try
            {
                _items = state.Items;
                _model.Items.Clear();
                foreach (MediaModelPickerItem item in state.Items)
                {
                    var option = new ComboBoxItem { Content = MediaModelPickerPresenter.CompactDisplayLabel(item.Label) };
                    ToolTipService.SetToolTip(option, item.Label);
                    AutomationProperties.SetName(option, item.Label);
                    _model.Items.Add(option);
                }
                _model.SelectedIndex = state.SelectedIndex;
            }
            finally { _loading = false; }
            _hint.Text = state.Hint;
        }

        private void RetireDetails()
        {
            _detailsEpoch++;
            var previous = _detailsRead;
            _detailsRead = null;
            previous?.Cancel();
        }

        private async Task ShowDetailsAsync()
        {
            MediaModelPickerItem? chosen = _model.SelectedIndex >= 0 && _model.SelectedIndex < _items.Count
                ? _items[_model.SelectedIndex] : null;
            if (XamlRoot is not { } root) return;
            RetireDetails();
            long visit = _detailsEpoch;
            long kindEpoch = _kindEpoch;
            string type = _type;
            var details = new StackPanel { Spacing = 8 };
            details.Children.Add(new TextBlock
            {
                Text = chosen?.FileName is { Length: > 0 } ? T("Selected model file", "File del modello selezionato") : T("Automatic model selection", "Selezione automatica del modello"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            var identity = new TextBox
            {
                Text = chosen?.FileName ?? T("PaRuX chooses the best compatible model for each request.", "PaRuX sceglie il miglior modello compatibile per ogni richiesta."),
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true
            };
            AutomationProperties.SetAutomationId(identity, _idPrefix + "_FullModelIdentity_TextBox");
            details.Children.Add(identity);
            details.Children.Add(new TextBlock { Text = _hint.Text, TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                Title = T("Model selection details", "Dettagli della selezione del modello"),
                Content = details,
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            using var read = new CancellationTokenSource();
            _detailsRead = read;
            bool OwnsDetails() => !read.IsCancellationRequested && ReferenceEquals(_detailsRead, read)
                && _detailsEpoch == visit && _kindEpoch == kindEpoch && IsLoaded
                && Visibility == Visibility.Visible && XamlRoot == root;
            if (!CorporateMode.IsActive && type is ("image" or "edit") && chosen?.FileName is { Length: > 0 } selectedFile)
            {
                var evidenceLine = new TextBlock
                {
                    Text = T("Checking the registered workflow template for this file name…", "Verifica del modello di flusso registrato per questo nome file…"),
                    TextWrapping = TextWrapping.Wrap
                };
                details.Children.Add(evidenceLine);
                dialog.Opened += async (_, _) =>
                {
                    if (!OwnsDetails() || CorporateMode.IsActive) return;
                    string evidence = T("Registered workflow template for this file name not confirmed.", "Modello di flusso registrato per questo nome file non confermato.");
                    try
                    {
                        var observation = await MediaCheckpointsClient.Current.InspectInstalledTemplateAsync(type, selectedFile, read.Token);
                        evidence = T("SHA-256 of the registered workflow template for this file name at inspection time (not the workflow actually run; checkpoint bytes, compatibility and runtime not verified):",
                            "SHA-256 al momento della verifica del modello di flusso registrato per questo nome file (non del flusso effettivamente eseguito; byte del checkpoint, compatibilità e runtime non verificati):")
                            + "\n" + observation.TemplateSha256;
                    }
                    catch (Exception ex) when (ex is LocalAiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
                    if (OwnsDetails() && !CorporateMode.IsActive) evidenceLine.Text = evidence;
                };
                dialog.Closing += (_, _) => read.Cancel();
            }
            long visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible && ReferenceEquals(_detailsRead, read)) RetireDetails();
            });
            try { await dialog.ShowAsync(); }
            finally
            {
                UnregisterPropertyChangedCallback(VisibilityProperty, visibility);
                if (ReferenceEquals(_detailsRead, read)) RetireDetails();
            }
        }

        private async Task OnModelChangedAsync()
        {
            if (_loading || _model.SelectedIndex < 0 || _model.SelectedIndex >= _items.Count) return;
            MediaModelPickerAction action = MediaModelPickerPresenter.ActionFor(_items[_model.SelectedIndex]);
            if (_workspace is { } workspace)
            {
                string kind = _type;
                long kindEpoch = _kindEpoch;
                await workspace.MutateAsync(() => action.ClearOverride
                    ? MediaCheckpointsClient.Current.ResetCheckpointAsync(kind, CancellationToken.None)
                    : MediaCheckpointsClient.Current.SetCheckpointAsync(kind, action.FileName!, CancellationToken.None),
                    error =>
                    {
                        if (_kindEpoch == kindEpoch)
                            _hint.Text = T("The model was not changed: ", "Il modello non è stato cambiato: ") + error.Message;
                    }, affectsVideoPreference: kind == "video", affectsImagePreference: kind == "image");
                return;
            }
            string? error = null;
            try
            {
                if (action.ClearOverride) await MediaCheckpointsClient.Current.ResetCheckpointAsync(_type, CancellationToken.None);
                else await MediaCheckpointsClient.Current.SetCheckpointAsync(_type, action.FileName!, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = "The model was not changed: " + ex.Message;
            }
            await RefreshAsync();
            if (error != null) _hint.Text = error;
        }
    }
}
