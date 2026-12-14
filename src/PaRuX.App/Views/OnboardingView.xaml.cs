using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    /// <summary>
    /// First-run setup for the real Runtime Manager component lifecycle. Discovery is read-only;
    /// every mutation below is tied to an explicit button click and goes through PaRuX Core's
    /// ownership-aware API (PARUX_MANAGED / USER_MANAGED / SYSTEM_DETECTED).
    /// </summary>
    public sealed partial class OnboardingView : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly DispatcherQueue _dispatcher;
        private readonly OnboardingStateMachine _stateMachine = new();
        private CancellationTokenSource? _operationCts;
        private DispatcherTimer? _modelDownloadPoll;
        private bool _componentsBusy;
        /// <summary>True while the busy flag only covers read-only component detection, which must not block a setup-profile switch
        /// (first-run detection can wait on a cold Core start, and a person choosing Gaming only should not be refused for that).</summary>
        private bool _componentsDetectionOnly;
        private bool _modelDownloadRefreshBusy;
        private bool _modelDownloadViewLoaded;
        private sealed class DownloadRowVisual
        {
            public required StackPanel Row { get; init; }
            public required TextBlock Summary { get; init; }
            public required TextBlock Details { get; init; }
            public ProgressBar? Bar { get; init; }
            public required string Phase { get; init; }
        }
        private readonly Dictionary<string, DownloadRowVisual> _downloadRowsById = new(StringComparer.Ordinal);
        private bool _unprovenWarningShown;
        private CancellationTokenSource? _verifyLocalChatCts;
        private IReadOnlyList<ComponentStatus>? _lastComponents;

        /// <summary>The local-AI root PaRuX Core is actually using, as last reported. The text box can
        /// hold an edit the user has not applied yet; comparing the two is what tells them apart.</summary>
        private string _effectiveRoot = string.Empty;

        public OnboardingStateMachine StateMachine => _stateMachine;

        public event Action? Completed;

        public OnboardingView()
        {
            InitializeComponent();
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            RenderBundledOverview(BundledRuntimeOverviewPresenter.BuildOverview(null, null));
            InitializeSetupProfileChoice();
            ApplyBackgroundDownloadsChoice(BackgroundDownloadsChoice.DefaultOn);
            Loaded += (s, e) =>
            {
                _modelDownloadViewLoaded = true;
                _modelDownloadPoll ??= CreateModelDownloadPoll();
                // Defer background HTTP/Core detection and optional console panel creation until after the first frame paints.
                _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!_modelDownloadViewLoaded) return;
                    _ = LoadBackgroundDownloadsChoiceAsync();
                    // Gaming only needs no language model, runtime or chat check, so none of the AI detection runs.
                    if (SetupProfilePolicy.Plan(StoredSetupProfile).RequireLanguageModel) StartAiRefreshes();
                });
            };
            Unloaded += (s, e) =>
            {
                _modelDownloadViewLoaded = false;
                // A delayed candidate choice or refresh belongs to the old Setup visit.
                _firstModelAdviceEpoch++;
                _modelDownloadPoll?.Stop();
                _operationCts?.Cancel();
                _verifyLocalChatCts?.Cancel();
                _autoSetupCts?.Cancel();
                _firstModelDiscoveryCts?.Cancel();
            };
        }

        private ConsoleComponentsPanel? _consoleComponents;

        /// <summary>
        /// Optional Console mode components (Playnite and the Aniki ReMake theme) in the same Detect / Locate / Install / Skip pattern as the
        /// runtimes. Nothing is installed or changed without a confirm press, skipping is always possible, and Settings > Console mode offers
        /// the same panel later.
        /// </summary>
        private void AddOptionalConsoleComponents()
        {
            if (_consoleComponents is not null || ComponentsList?.Parent is not StackPanel parent) return;
            _consoleComponents = new ConsoleComponentsPanel("Onboarding_ConsoleComponents", includePlaynite: true);
            parent.Children.Add(_consoleComponents.Root);
            _ = _consoleComponents.RefreshAsync();
        }

        private void StartAiRefreshes()
        {
            if (PaRuX.Contracts.CorporateMode.IsActive)
            {
                // No installer probing, component discovery, automatic downloads or
                // remote model-catalog advice for the preloaded Corporate CPU package.
                // The only first-run question is whether its local Chat can answer.
                _ = RefreshReadyCheckAsync();
                return;
            }
            _ = RefreshModelDownloadsAsync();
            _ = RefreshLocalAiRootAsync();
            AddOptionalConsoleComponents();
            _ = RefreshComponentsAsync();
            _ = RefreshFirstModelAdviceAsync();
            _ = RefreshReadyCheckAsync();
            _ = InitializeAutoSetupAsync();
        }

        private void CorporateManageModels_Click(object sender, RoutedEventArgs e)
        {
            if (!PaRuX.Contracts.CorporateMode.IsActive) return;
            FindModelRequested?.Invoke(string.Empty);
        }

        private DispatcherTimer CreateModelDownloadPoll()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += async (s, e) => await RefreshModelDownloadsAsync();
            return timer;
        }

        private async Task RefreshModelDownloadsAsync()
        {
            if (!_modelDownloadViewLoaded || _modelDownloadRefreshBusy || FirstModelDownloadRows == null) return;
            _modelDownloadRefreshBusy = true;
            try
            {
                List<ModelDownloadStatus> jobs = await ModelDownloadClient.Current.ListDownloadsAsync(CancellationToken.None);
                if (!_modelDownloadViewLoaded) return;
                RenderModelDownloads(jobs);
                FirstModelDownloadStatusText.Text = jobs.Count == 0
                    ? T("No model downloads yet. Start one from Model Hub to see its progress here.", "Nessun download di modelli per ora. Avviane uno dal Model Hub per vederne qui l'avanzamento.")
                    : jobs.Count + T(" download(s) · updates every two seconds while this page is open.", " download · aggiornamento ogni due secondi mentre questa pagina è aperta.");
                if (jobs.Any(job => ModelDownloadStatusPolicy.IsActive(job.Status))) _modelDownloadPoll?.Start();
                else _modelDownloadPoll?.Stop();
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding download progress refresh failed: " + ex.Message);
                if (_modelDownloadViewLoaded)
                    FirstModelDownloadStatusText.Text =
                        UserFailureRecoveryMapper.Map(ex, T("Could not refresh downloads", "Impossibile aggiornare i download")).FormatStatusLine();
            }
            finally { _modelDownloadRefreshBusy = false; }
        }

        private void RenderModelDownloads(IReadOnlyList<ModelDownloadStatus> jobs)
        {
            var ordered = jobs.OrderByDescending(j => j.CreatedUtc).Take(10).ToList();
            var keep = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < ordered.Count; index++)
            {
                ModelDownloadStatus job = ordered[index];
                keep.Add(job.Id);
                string phase = Convert.ToString(job.Status) ?? string.Empty;
                string state = ModelDownloadPresentationPolicy.DescribeStatus(job);
                string progress = job.TotalBytes > 0
                    ? " · " + FormatBytes(job.BytesDownloaded) + " / " + FormatBytes(job.TotalBytes)
                    : " · " + FormatBytes(job.BytesDownloaded) + " downloaded";
                string summaryText = job.FileName + " · " + state + progress;
                string details = ModelDownloadPresentationPolicy.FormatDetails(job);
                bool active = ModelDownloadStatusPolicy.IsActive(job.Status);
                if (_downloadRowsById.TryGetValue(job.Id, out DownloadRowVisual? previous)
                    && previous.Phase == phase)
                {
                    // 2s polling must not discard focused buttons or rebuild WinUI
                    // controls when only the download byte count changed.
                    if (previous.Summary.Text != summaryText) previous.Summary.Text = summaryText;
                    if (previous.Details.Text != details) previous.Details.Text = details;
                    previous.Details.Visibility = details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (previous.Bar != null)
                    {
                        previous.Bar.Value = job.TotalBytes > 0
                            ? Math.Clamp(100d * Math.Max(0, job.BytesDownloaded) / job.TotalBytes, 0, 100) : 0;
                        previous.Bar.IsIndeterminate = job.TotalBytes <= 0 && active;
                    }
                    PositionDownloadRow(previous.Row, index);
                    continue;
                }

                var row = new StackPanel { Spacing = 4 };
                var summary = new TextBlock
                {
                    Text = summaryText, TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                row.Children.Add(summary);

                // A progress bar is quicker to scan than a changing byte count; unknown-length
                // transfers explicitly remain indeterminate rather than showing invented percentages.
                ProgressBar? progressBar = null;
                if (job.TotalBytes > 0 || active)
                {
                    var bar = new ProgressBar
                    {
                        Minimum = 0,
                        Maximum = 100,
                        Value = job.TotalBytes > 0
                            ? Math.Clamp(100d * Math.Max(0, job.BytesDownloaded) / job.TotalBytes, 0, 100)
                            : 0,
                        IsIndeterminate = job.TotalBytes <= 0 && active,
                        Height = 5,
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bar,
                        "Onboarding_DownloadProgress_" + job.Id);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar,
                        job.FileName + T(" download progress", " avanzamento del download"));
                    row.Children.Add(bar);
                    progressBar = bar;
                }

                var detailsText = new TextBlock
                {
                    Text = details, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                    Opacity = 0.78,
                    Visibility = details.Length > 0 ? Visibility.Visible : Visibility.Collapsed
                };
                row.Children.Add(detailsText);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                if (ModelDownloadStatusPolicy.CanPause(job.Status))
                {
                    var pause = new Button { Content = T("Pause", "Pausa"), MinHeight = 40, MinWidth = 76, FontSize = 13, Padding = new Thickness(12, 6, 12, 6) };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(pause,
                        ModelDownloadPresentationPolicy.GetActionAutomationId("Onboarding", job.Id, "Pause"));
                    pause.Click += async (s, e) =>
                    {
                        try
                        {
                            await ModelDownloadClient.Current.PauseDownloadAsync(job.Id, CancellationToken.None);
                            FirstModelDownloadStatusText.Text = T("Paused ", "In pausa: ") + job.FileName + T("; downloaded bytes are kept for resume.", "; i byte scaricati sono conservati per la ripresa.");
                            await RefreshModelDownloadsAsync();
                        }
                        catch (Exception ex) { FirstModelDownloadStatusText.Text = T("Pause failed: ", "Pausa non riuscita: ") + ex.Message; }
                    };
                    actions.Children.Add(pause);
                }
                else if (ModelDownloadStatusPolicy.CanResume(job.Status))
                {
                    var resume = new Button { Content = T("Resume", "Riprendi"), MinHeight = 40, MinWidth = 76, FontSize = 13, Padding = new Thickness(12, 6, 12, 6) };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(resume,
                        ModelDownloadPresentationPolicy.GetActionAutomationId("Onboarding", job.Id, "Resume"));
                    resume.Click += async (s, e) =>
                    {
                        try
                        {
                            await ModelDownloadClient.Current.StartDownloadAsync(
                                new ModelDownloadRequest { ResumeFromDownloadId = job.Id }, CancellationToken.None);
                            FirstModelDownloadStatusText.Text = T("Re-queued ", "Rimesso in coda: ") + job.FileName + T(" from its preserved partial download.", " dal download parziale conservato.");
                            await RefreshModelDownloadsAsync();
                        }
                        catch (Exception ex) { FirstModelDownloadStatusText.Text = T("Resume failed: ", "Ripresa non riuscita: ") + ex.Message; }
                    };
                    actions.Children.Add(resume);

                    if (ModelDownloadStatusPolicy.CanRemove(job.Status, job.Id))
                    {
                        var remove = new Button { Content = T("Remove", "Rimuovi"), MinHeight = 40, MinWidth = 76, FontSize = 13, Padding = new Thickness(12, 6, 12, 6) };
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(remove,
                            ModelDownloadPresentationPolicy.GetActionAutomationId("Onboarding", job.Id, "Remove"));
                        remove.Click += async (s, e) =>
                        {
                            var confirm = new ContentDialog
                            {
                                Title = T("Remove this download?", "Rimuovere questo download?"),
                                Content = job.FileName + T(" and its partially downloaded bytes will be deleted. This cannot be undone.", " e i suoi byte scaricati parzialmente verranno eliminati. L'operazione non può essere annullata."),
                                PrimaryButtonText = T("Remove", "Rimuovi"),
                                CloseButtonText = T("Cancel", "Annulla"),
                                DefaultButton = ContentDialogButton.Close,
                                XamlRoot = XamlRoot
                            };
                            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                            try
                            {
                                await ModelDownloadClient.Current.RemoveDownloadAsync(job.Id, CancellationToken.None);
                                FirstModelDownloadStatusText.Text = T("Removed ", "Rimosso: ") + job.FileName + ".";
                                await RefreshModelDownloadsAsync();
                            }
                            catch (Exception ex) { FirstModelDownloadStatusText.Text = T("Remove failed: ", "Rimozione non riuscita: ") + ex.Message; }
                        };
                        actions.Children.Add(remove);
                    }
                }

                if (actions.Children.Count > 0) row.Children.Add(actions);
                _downloadRowsById[job.Id] = new DownloadRowVisual
                {
                    Row = row, Summary = summary, Details = detailsText,
                    Bar = progressBar, Phase = phase
                };
                PositionDownloadRow(row, index);
            }

            // Remove only stale rows (including the previous empty-state placeholder).
            while (FirstModelDownloadRows.Children.Count > ordered.Count)
                FirstModelDownloadRows.Children.RemoveAt(FirstModelDownloadRows.Children.Count - 1);
            foreach (string id in _downloadRowsById.Keys.Where(id => !keep.Contains(id)).ToArray())
                _downloadRowsById.Remove(id);
            if (ordered.Count == 0 && FirstModelDownloadRows.Children.Count == 0)
                FirstModelDownloadRows.Children.Add(new TextBlock { Text = T("No downloads yet.", "Nessun download ancora."), Opacity = 0.75 });
        }

        private void PositionDownloadRow(StackPanel row, int index)
        {
            if (index < FirstModelDownloadRows.Children.Count
                && ReferenceEquals(FirstModelDownloadRows.Children[index], row)) return;
            int existing = FirstModelDownloadRows.Children.IndexOf(row);
            if (existing >= 0) FirstModelDownloadRows.Children.RemoveAt(existing);
            FirstModelDownloadRows.Children.Insert(index, row);
        }

        private async Task RefreshLocalAiRootAsync()
        {
            if (LocalAiRootText == null) return;
            try
            {
                LocalAiRootStatus status = await LocalAiRootClient.Current.GetAsync(CancellationToken.None);
                LocalAiRootBox.Text = status.Root;
                _effectiveRoot = status.Root ?? string.Empty;
                if (_effectiveRoot.Length > 0) _stateMachine.ConfigureRoot(_effectiveRoot);
                LocalAiRootText.Text = (status.Configured ? T("Explicitly configured. ", "Configurata esplicitamente. ") : T("Auto-detected. ", "Rilevata automaticamente. "))
                    + (status.LooksConfigured
                        ? T("An existing local-AI layout was found.", "È stato trovato un layout di IA locale esistente.")
                        : T("No complete runtime layout was found yet; configure the components below.", "Non è ancora stato trovato un layout di runtime completo; configura i componenti qui sotto."));
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding RefreshLocalAiRootAsync failed: " + ex.Message);
                LocalAiRootText.Text = UserFailureRecoveryMapper.Map(ex, T("Couldn't reach PaRuX Core", "Impossibile raggiungere PaRuX Core")).FormatStatusLine();
            }
        }

        private async void LocalAiRootBrowse_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFolder folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                LocalAiRootBox.Text = folder.Path;
            }
            catch (Exception ex) { Log.Write("Onboarding LocalAiRootBrowse failed: " + ex.Message); }
        }

        private async void LocalAiRootSave_Click(object sender, RoutedEventArgs e)
        {
            string path = (LocalAiRootBox?.Text ?? string.Empty).Trim();
            if (path.Length == 0) return;
            try
            {
                await ApplyLocalAiRootAsync(path);
                await RefreshLocalAiRootAsync();
                await RefreshComponentsAsync();
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding LocalAiRootSave failed: " + ex.Message);
                LocalAiRootText.Text = UserFailureRecoveryMapper.Map(ex, T("Couldn't save", "Impossibile salvare")).FormatStatusLine();
            }
        }

        private async Task ApplyLocalAiRootAsync(string path)
        {
            LocalAiRootStatus status = await LocalAiRootClient.Current.SetAsync(path, CancellationToken.None);
            SettingsStore.Current.Data.LocalAiRootPath = status.Root;
            SettingsStore.Current.Save();
            _effectiveRoot = status.Root ?? string.Empty;
            if (_effectiveRoot.Length > 0) _stateMachine.ConfigureRoot(_effectiveRoot);
        }

        private async void RefreshComponents_Click(object sender, RoutedEventArgs e) => await RefreshComponentsAsync();

        private async Task RefreshComponentsAsync()
        {
            if (_componentsBusy || ComponentsList == null) return;
            SetComponentsBusy(true, T("Detecting installed components…", "Rilevamento dei componenti installati…"));
            _componentsDetectionOnly = true;
            try
            {
                List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(CancellationToken.None);
                _lastComponents = components;
                RenderComponents(components);
                UpdateReadySummary(components);
                RenderBundledOverview(BundledRuntimeOverviewPresenter.BuildOverview(_lastComponents, _modelAdvice));
                ComponentsStatusText.Text = components.Count + T(" component(s) checked. Detection never installs or changes software.", " componenti controllati. Il rilevamento non installa né modifica mai il software.");
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding RefreshComponents failed: " + ex.Message);
                ComponentsList.Children.Clear();
                ComponentsStatusText.Text = UserFailureRecoveryMapper.Map(ex, T("Component discovery failed", "Rilevamento dei componenti non riuscito")).FormatStatusLine();
            }
            finally { _componentsDetectionOnly = false; SetComponentsBusy(false, ComponentsStatusText.Text); }
        }

        private void RenderComponents(IReadOnlyList<ComponentStatus> components)
        {
            bool italian = string.Equals(T("en", "it"), "it", StringComparison.Ordinal);
            IReadOnlyList<OptionalComponentRow> rows = OptionalComponentPolicy.BuildRows(
                components, new OptionalComponentsContext(StoreEditionPolicy.AllowsExecutableDownloads, italian));
            OptionalComponentCards.Render(ComponentsList, rows, "Onboarding_OptionalComponent_", italian, _componentsBusy,
                async (row, button) =>
                {
                    if (_componentsBusy) return;
                    ComponentStatus? component = components.FirstOrDefault(c => string.Equals(c.Id, row.Id, StringComparison.OrdinalIgnoreCase));
                    if (component == null) return;
                    string id = component.Id;
                    switch (button)
                    {
                        case OptionalComponentButton.DownloadNow: await InstallManagedComponentAsync(component); break;
                        case OptionalComponentButton.LocateExisting: await LocateComponentAsync(component); break;
                        case OptionalComponentButton.ForgetLocation:
                            await RunComponentActionAsync("Forgetting user-managed location…", token => RuntimeManagerClient.Current.RemoveLocationAsync(id, token)); break;
                        case OptionalComponentButton.Skip:
                            await RunComponentActionAsync("Skipping " + component.DisplayName + "…", token => RuntimeManagerClient.Current.SkipAsync(id, token)); break;
                        case OptionalComponentButton.UndoSkip:
                            await RunComponentActionAsync("Re-enabling setup for " + component.DisplayName + "…", token => RuntimeManagerClient.Current.UnskipAsync(id, token)); break;
                    }
                },
                ex =>
                {
                    Log.Write("Onboarding component action failed: " + ex.Message);
                    ComponentsStatusText.Text = UserFailureRecoveryMapper.Map(ex, T("Component action failed", "Azione sul componente non riuscita")).FormatStatusLine();
                    SetComponentsBusy(false, ComponentsStatusText.Text);
                },
                allowRemove: false);
        }

        private Button ActionButton(string text, Func<Task> action)
        {
            var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(9, 3, 9, 3) };
            button.Click += async (s, e) =>
            {
                if (_componentsBusy) return;
                try { await action(); }
                catch (Exception ex)
                {
                    Log.Write("Onboarding component action failed: " + ex.Message);
                    ComponentsStatusText.Text = UserFailureRecoveryMapper.Map(ex, T("Component action failed", "Azione sul componente non riuscita")).FormatStatusLine();
                    SetComponentsBusy(false, ComponentsStatusText.Text);
                }
            };
            return button;
        }

        private async Task LocateComponentAsync(ComponentStatus component)
        {
            string path;
            if (component.Id == "comfyui")
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFolder folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                path = folder.Path;
            }
            else
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFile file = await picker.PickSingleFileAsync();
                if (file == null) return;
                path = file.Path;
            }

            await RunComponentActionAsync("Registering existing " + component.DisplayName + "…",
                token => RuntimeManagerClient.Current.LocateAsync(component.Id, path, token));
        }

        private async Task InstallManagedComponentAsync(ComponentStatus component)
        {
            string? backend = BackendForComponent(component.Id);
            if (backend == null) throw new InvalidOperationException("This component has no PaRuX-managed installer.");

            SetComponentsBusy(true, T("Checking available builds for ", "Controllo delle versioni disponibili per ") + component.DisplayName + "…");
            _operationCts?.Cancel();
            _operationCts?.Dispose();
            _operationCts = new CancellationTokenSource();
            CancellationToken token = _operationCts.Token;

            try
            {
                List<RuntimeBuildOption> available = await RuntimeManagerClient.Current.GetAvailableBuildsAsync(backend, token);
                RuntimeBuildOption? selected = available.FirstOrDefault(x => x.Recommended) ?? available.FirstOrDefault();
                if (selected == null)
                    throw new InvalidOperationException("No compatible Windows build is currently published for " + component.DisplayName + ".");

                ComponentsStatusText.Text = T("Installing ", "Installazione di ") + component.DisplayName + " " + selected.Tag
                    + (string.IsNullOrWhiteSpace(selected.Variant) ? string.Empty : " (" + selected.Variant + ")") + "…";
                RuntimeInstallStatus started = await RuntimeManagerClient.Current.StartInstallAsync(
                    backend, selected.Tag, selected.Variant, token);

                RuntimeInstallStatus final = await RuntimeManagerClient.Current.WaitForInstallAsync(started.Id, progress =>
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        var presentation = InstallProgressPresenter.Present(progress, component.DisplayName);
                        if (ComponentsProgress != null)
                        {
                            ComponentsProgress.IsIndeterminate = presentation.IsIndeterminate;
                            if (presentation.Fraction.HasValue)
                            {
                                ComponentsProgress.Minimum = 0;
                                ComponentsProgress.Maximum = 1;
                                ComponentsProgress.Value = presentation.Fraction.Value;
                            }
                        }
                        ComponentsStatusText.Text = presentation.FullText;
                    });
                }, token);

                if (final.Stage != "completed")
                    throw new InvalidOperationException(final.Error ?? ("Install ended with state " + final.Stage + "."));

                try { await RuntimeManagerClient.Current.UnskipAsync(component.Id, CancellationToken.None); }
                catch { /* install is complete; stale skip state is cosmetic and discovery hides it while installed */ }
                ComponentsStatusText.Text = component.DisplayName + T(" installed successfully.", " installato correttamente.");
            }
            finally
            {
                SetComponentsBusy(false, ComponentsStatusText.Text);
                await RefreshComponentsAsync();
            }
        }

        private async Task RunComponentActionAsync(string message, Func<CancellationToken, Task<ComponentStatus>> action)
        {
            SetComponentsBusy(true, message);
            try
            {
                await action(CancellationToken.None);
                await RefreshComponentsCoreAsync();
            }
            finally { SetComponentsBusy(false, ComponentsStatusText.Text); }
        }

        private async Task RefreshComponentsCoreAsync()
        {
            List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(CancellationToken.None);
            _lastComponents = components;
            RenderComponents(components);
            UpdateReadySummary(components);
            RenderBundledOverview(BundledRuntimeOverviewPresenter.BuildOverview(_lastComponents, _modelAdvice));
            ComponentsStatusText.Text = T("Component state updated.", "Stato del componente aggiornato.");
        }

        private void SetComponentsBusy(bool busy, string message)
        {
            _componentsBusy = busy;
            if (ComponentsProgress != null)
            {
                ComponentsProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                if (!busy) ComponentsProgress.IsIndeterminate = true;
            }
            if (ComponentsStatusText != null && !string.IsNullOrWhiteSpace(message)) ComponentsStatusText.Text = message;
            if (GetStartedButton != null)
                GetStartedButton.IsEnabled = !busy && !_setupProfileSwitchBusy
                    && _autoSetupCts == null && _verifyLocalChatCts == null;
        }

        private void UpdateReadySummary(IReadOnlyList<ComponentStatus> components)
        {
            _ = RefreshReadyCheckAsync(components);
        }

        public async Task RefreshReadyCheckAsync(IReadOnlyList<ComponentStatus>? knownComponents = null)
        {
            if (SetupSummaryText == null) return;
            try
            {
                IReadOnlyList<ComponentStatus> components = knownComponents ?? await RuntimeManagerClient.Current.GetComponentsAsync(CancellationToken.None);
                var componentStates = components.Select(c => new ComponentState
                {
                    Id = c.Id,
                    DisplayName = c.DisplayName,
                    Ownership = OwnershipLabel(c.Ownership),
                    Detected = c.Detected,
                    Skipped = c.Skipped,
                    Version = c.Version,
                    Path = c.Path,
                    Health = c.Health
                }).ToList();
                _stateMachine.SetComponents(componentStates);

                bool corporate = PaRuX.Contracts.CorporateMode.IsActive;
                _stateMachine.CorporateEdition = corporate;
                bool standalonePortable = !corporate &&
                    PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null;
                bool runtimeHealthy = OnboardingTextReadinessPolicy.HasInstalledRuntime(
                    components, corporate, standalonePortable);

                List<ModelRoleStatus>? roles = null;
                try
                {
                    roles = await ModelRolesClient.Current.GetRolesAsync(CancellationToken.None);
                }
                catch
                {
                    // Core might not have model-roles endpoint active yet
                }

                // Monitor the configured model assignments, not transient active/loaded status:
                // the first chat on a clean install can legitimately start the runtime.
                _stateMachine.ObserveTextModelConfiguration(roles?
                    .Where(r => string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase))
                    .Select(r => (r.Role, r.ModelPath, r.FileExists, r.IsOverridden)));

                bool modelAvailable = roles != null && roles.Any(r =>
                    string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase)
                    && (r.FileExists || !string.IsNullOrWhiteSpace(r.LoadedModelPath)));
                string? modelName = roles?.FirstOrDefault(r =>
                    string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase)
                    && (!string.IsNullOrWhiteSpace(r.LoadedModelPath) || r.FileExists))?.ModelPath;
                if (string.IsNullOrWhiteSpace(modelName))
                    modelName = roles?.FirstOrDefault(r =>
                        string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(r.LoadedModelPath))?.LoadedModelPath;

                bool probeSucceeded = false;
                string? probeError = null;
                try
                {
                    RuntimeManagerStatus runtimeStatus = await ModelRolesClient.Current.GetRuntimeStatusAsync(CancellationToken.None);
                    // A detected binary or selected role does not prove a live, healthy backend.
                    probeSucceeded = OnboardingTextReadinessPolicy.HasHealthyTextBackend(
                        runtimeStatus.Backends, corporate, standalonePortable);
                }
                catch (Exception ex)
                {
                    probeError = ex.Message;
                    probeSucceeded = false; // A failed status check must never count as readiness.
                }

                var evidence = ChatReadinessEvidence.Create(
                    runtimeHealthy: runtimeHealthy,
                    runtimeSummary: runtimeHealthy
                        ? (corporate ? "Bundled CPU text runtime detected" : "Text runtime detected")
                        : (corporate ? "Bundled CPU text runtime missing" : "No text runtime detected"),
                    modelAvailable: modelAvailable,
                    modelSummary: !string.IsNullOrWhiteSpace(modelName) ? System.IO.Path.GetFileName(modelName) : null,
                    probeSucceeded: probeSucceeded,
                    probeSummary: probeSucceeded
                        ? (corporate ? "Local CPU text backend is healthy" : "Text backend reported healthy")
                        : "Text backend health is unverified",
                    errorMessage: probeError);

                ReadinessAssessment assessment = _stateMachine.EvaluateReadiness(evidence);
                ApplyReadinessAssessment(assessment);
                // Only real evidence counts: without a model-roles answer the model state is unknown, not absent.
                // The saved Ready was earned by the Standard (chat) role: a small "fast" or helper model that is still present
                // (for example Create's prompt assistant) does not keep it true once the Standard model's file is gone.
                bool standardChatAvailable = roles != null && roles.Any(r =>
                    string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Role, "standard", StringComparison.OrdinalIgnoreCase)
                    && (r.FileExists || !string.IsNullOrWhiteSpace(r.LoadedModelPath)));
                ReconcileAutoSetupWithModelEvidence(roles != null ? standardChatAvailable : (bool?)null);
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding RefreshReadyCheckAsync failed: " + ex.Message);
                SetupSummaryText.Text = T("Could not check chat readiness: ", "Impossibile controllare la prontezza della chat: ") + ex.Message;
            }
        }

        private void ApplyReadinessAssessment(ReadinessAssessment assessment)
        {
            if (SetupSummaryText == null) return;
            if (assessment.IsReady)
            {
                SetupSummaryText.Text = PaRuX.Services.OnboardingReadinessText.Localize(assessment.Summary, SetupProfileItalian);
                if (GetStartedButton != null)
                {
                    GetStartedButton.Content = PaRuX.Contracts.CorporateMode.IsActive
                        ? (SetupProfileItalian ? "Apri Chat" : "Open Chat") : "Start Chatting";
                    GetStartedButton.IsEnabled = !_componentsBusy && _verifyLocalChatCts == null
                        && !_setupProfileSwitchBusy && _autoSetupCts == null;
                }
            }
            else
            {
                SetupSummaryText.Text = PaRuX.Services.OnboardingReadinessText.Localize(assessment.Summary, SetupProfileItalian)
                    + (string.IsNullOrWhiteSpace(assessment.NextAction) ? string.Empty : T("\n\nNext step: ", "\n\nPassaggio successivo: ")
                        + PaRuX.Services.OnboardingReadinessText.Localize(assessment.NextAction, SetupProfileItalian));
                if (GetStartedButton != null)
                {
                    GetStartedButton.Content = PaRuX.Contracts.CorporateMode.IsActive
                        ? (SetupProfileItalian ? "Apri Chat" : "Open Chat") : "Get Started";
                    GetStartedButton.IsEnabled = !_componentsBusy && _verifyLocalChatCts == null
                        && !_setupProfileSwitchBusy && _autoSetupCts == null;
                }
            }
        }


        /// <summary>The verified-chat challenge shared by the manual button and automatic setup.
        /// Returns null once a local model repeated a one-time code; otherwise the honest reason.
        /// Must run on the UI thread. Cancellation propagates as OperationCanceledException.</summary>
        private async Task<string?> VerifyChatCoreAsync(CancellationToken token, Action<string> report)
        {
            string? failure = await VerifyChatOnceAsync(token, report);
            // Right after a model download or runtime install the first check can overlap the
            // role auto-assignment (measured on a fresh install); one retry sees the settled state.
            if (failure == ModelChangedDuringVerification)
                failure = await VerifyChatOnceAsync(token, report);
            return failure;
        }

        private static string ModelChangedDuringVerification =>
            T("Your model or runtime changed during verification. Check the current setup and retry.", "Il modello o il motore è cambiato durante la verifica. Controlla la configurazione attuale e riprova.");

        private async Task<string?> VerifyChatOnceAsync(CancellationToken token, Action<string> report)
        {
            await RefreshReadyCheckAsync();
            int revision = _stateMachine.ConfigurationRevision;
            ChatReadinessEvidence? initial = _stateMachine.LastEvidence;
            // A cold-started runtime may not be running until the first chat request.
            // Do not require a healthy running process before exercising Core's managed
            // start-on-demand path; the post-request check below still requires it.
            if (initial == null || !initial.RuntimeHealthy)
                return OnboardingTextReadinessPolicy.MissingRuntimeMessage(
                    PaRuX.Contracts.CorporateMode.IsActive, SetupProfileItalian,
                    !PaRuX.Contracts.CorporateMode.IsActive &&
                    PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null);
            if (!initial.ModelAvailable)
                return OnboardingTextReadinessPolicy.MissingModelMessage(
                    PaRuX.Contracts.CorporateMode.IsActive, SetupProfileItalian);

            token.ThrowIfCancellationRequested();
            string challenge = "PRX-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var answer = new StringBuilder();
            bool localSeen = false;
            bool remoteSeen = false;
            report(T("Waiting for the local model to repeat a one-time code…", "In attesa che il modello locale ripeta un codice monouso…"));

            await ChatClient.Current.StreamAsync(
                history: new[] { new PaRuX.Models.ChatMessage
                {
                    Role = "user", Content = T("Repeat this one-time verification code exactly: ", "Ripeti esattamente questo codice di verifica una tantum: ") + challenge
                } },
                systemPrompt: "You are verifying a local model installation. Reply with only the exact requested code.",
                onDelta: delta =>
                {
                    if (answer.Length < 4096 && delta != null)
                        answer.Append(delta.AsSpan(0, Math.Min(delta.Length, 4096 - answer.Length)));
                },
                onSwitchedToUncensored: null,
                onRagSources: null,
                onSkillSelected: null,
                forcedSkillId: null,
                onReasoningDelta: null,
                conversationId: null,
                preferLowLatency: true,
                continueFinalMessage: false,
                structuredOutput: null,
                ct: token,
                forcedModelRoute: new RouteRequest { Role = "standard", Mode = RouteMode.Manual },
                onProvenance: provenance =>
                {
                    if (provenance.Locality == ChatProvenance.LocalLocality) localSeen = true;
                    if (provenance.Locality == ChatProvenance.RemoteLocality) remoteSeen = true;
                });

            token.ThrowIfCancellationRequested();
            string? failed = OnboardingChatVerificationPolicy.FailureReason(
                challenge, answer.ToString(), localSeen, remoteSeen);
            if (failed != null) return failed;

            // A model or runtime changed while streaming: never accept an obsolete success.
            await RefreshReadyCheckAsync();
            token.ThrowIfCancellationRequested();
            ChatReadinessEvidence? current = _stateMachine.LastEvidence;
            if (_stateMachine.ConfigurationRevision != revision
                || current == null || !current.RuntimeHealthy || !current.ModelAvailable || !current.ProbeSucceeded)
                return ModelChangedDuringVerification;

            _stateMachine.RecordVerifiedChatAnswer();
            ApplyReadinessAssessment(_stateMachine.EvaluateReadiness(current));
            return null;
        }

        /// <summary>Actual authenticated local chat roundtrip with a time bound and cancellation.</summary>
        private async void VerifyLocalChat_Click(object sender, RoutedEventArgs e)
        {
            if (_verifyLocalChatCts != null)
            {
                _verifyLocalChatCts.Cancel();
                return;
            }

            // A CPU-only notebook can spend up to five minutes just loading the
            // bundled GGUF. The old 3-minute verification timeout cancelled a
            // healthy cold start before llama.cpp's own launch timeout elapsed.
            // Keep Cancel available; add bounded time for the challenge afterward.
            using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(
                PaRuX.Contracts.CorporateMode.IsActive ? 7 : 3));
            _verifyLocalChatCts = operation;
            VerifyLocalChatButton.Content = SetupProfileItalian ? "Annulla verifica" : "Cancel verification";
            VerifyLocalChatStatusText.Text = PaRuX.Contracts.CorporateMode.IsActive
                ? (SetupProfileItalian ? "Verifico il motore CPU e il modello locale…"
                    : "Checking the bundled CPU engine and local model…")
                : "Checking the local runtime and downloaded model…";
            if (GetStartedButton != null) GetStartedButton.IsEnabled = false;

            try
            {
                string? failure = await VerifyChatCoreAsync(operation.Token, text => VerifyLocalChatStatusText.Text = text);
                if (failure != null)
                {
                    VerifyLocalChatStatusText.Text = failure;
                    return;
                }

                VerifyLocalChatStatusText.Text = SetupProfileItalian
                    ? "Verificato: il modello locale ha risposto correttamente. Puoi iniziare a chattare."
                    : "Verified: a local model answered the one-time code. You can start chatting.";
            }
            catch (OperationCanceledException)
            {
                VerifyLocalChatStatusText.Text = T("Verification cancelled or timed out. Check the runtime and retry.", "Verifica annullata o scaduta. Controlla il runtime e riprova.");
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding local chat verification failed: " + ex);
                VerifyLocalChatStatusText.Text =
                    UserFailureRecoveryMapper.Map(ex, T("Local chat verification failed", "Verifica della chat locale non riuscita")).FormatStatusLine();
            }
            finally
            {
                if (ReferenceEquals(_verifyLocalChatCts, operation))
                    _verifyLocalChatCts = null;
                VerifyLocalChatButton.Content = SetupProfileItalian
                    ? "Verifica la Chat locale" : "Verify local chat";
                if (GetStartedButton != null)
                    GetStartedButton.IsEnabled = !_componentsBusy && !_setupProfileSwitchBusy && _autoSetupCts == null;
            }
        }

        private void RenderBundledOverview(FirstInstallEffortOverview overview)
        {
            if (BundledRuntimeHeadlineText != null)
                BundledRuntimeHeadlineText.Text = overview.Headline;

            if (BundledRuntimeSubheadText != null)
                BundledRuntimeSubheadText.Text = overview.Subhead;

            if (InstallerHashGuidanceText != null)
                InstallerHashGuidanceText.Text = overview.HashCheckGuidance;

            if (BundledItemsList != null)
            {
                BundledItemsList.Children.Clear();
                foreach (BundledComponentItem item in overview.BundledItems)
                {
                    var itemPanel = new Grid { ColumnSpacing = 8 };
                    itemPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    itemPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var textStack = new StackPanel { Spacing = 2 };
                    var titleBlock = new TextBlock
                    {
                        Text = item.DisplayName + " · " + item.BundledSizeText,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    };
                    textStack.Children.Add(titleBlock);

                    var descBlock = new TextBlock
                    {
                        Text = item.Description,
                        FontSize = 11,
                        Opacity = 0.78,
                        TextWrapping = TextWrapping.Wrap
                    };
                    textStack.Children.Add(descBlock);
                    Grid.SetColumn(textStack, 0);
                    itemPanel.Children.Add(textStack);

                    string badgeText = item.IsStaged ? "✓ Staged & Ready (0 B)" : "Bundled (0 B)";
                    var badge = new TextBlock
                    {
                        Text = badgeText,
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0.9
                    };
                    Grid.SetColumn(badge, 1);
                    itemPanel.Children.Add(badge);

                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(itemPanel, "Onboarding_BundledItem_" + item.Id);
                    BundledItemsList.Children.Add(itemPanel);
                }
            }

            if (DownloadableItemsList != null)
            {
                DownloadableItemsList.Children.Clear();
                foreach (DownloadableComponentItem item in overview.DownloadableItems)
                {
                    var itemPanel = new Grid { ColumnSpacing = 8 };
                    itemPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    itemPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var textStack = new StackPanel { Spacing = 2 };
                    string reqPrefix = item.Id == BundledRuntimeOverviewPresenter.DownloadableModelId
                        ? T("Choose for chat: ", "Scegli per la chat: ") : item.IsRequired ? T("Required for chat: ", "Necessario per la chat: ") : T("Optional: ", "Facoltativo: ");
                    var titleBlock = new TextBlock
                    {
                        Text = reqPrefix + item.DisplayName,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    };
                    textStack.Children.Add(titleBlock);

                    var descBlock = new TextBlock
                    {
                        Text = item.WhenDownloaded,
                        FontSize = 11,
                        Opacity = 0.78,
                        TextWrapping = TextWrapping.Wrap
                    };
                    textStack.Children.Add(descBlock);
                    Grid.SetColumn(textStack, 0);
                    itemPanel.Children.Add(textStack);

                    var sizeBadge = new TextBlock
                    {
                        Text = item.EstimatedSizeText,
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0.9
                    };
                    Grid.SetColumn(sizeBadge, 1);
                    itemPanel.Children.Add(sizeBadge);

                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(itemPanel, "Onboarding_DownloadableItem_" + item.Id);
                    DownloadableItemsList.Children.Add(itemPanel);
                }
            }
        }

        /// <param name="expandManualSetup">True when the person comes back from Model Hub / the return banner, so the models they
        /// just chose are in view. A fresh first run keeps the guided path primary and the manual controls collapsed.</param>
        public async void OnReturnedFromModelHub(bool expandManualSetup = true)
        {
            _unprovenWarningShown = false;
            _verifyLocalChatCts?.Cancel();
            _stateMachine.ReturnFromModelHub();
            if (PaRuX.Contracts.CorporateMode.IsActive)
            {
                // Return to the same local-only check used when Corporate setup
                // opens. Do not re-enter the regular component/model-advice flow.
                await RefreshReadyCheckAsync();
                return;
            }
            if (expandManualSetup && ManualSetupExpander != null)
                ManualSetupExpander.IsExpanded = true;
            await RefreshComponentsAsync();
            await RefreshFirstModelAdviceAsync();
            await RefreshReadyCheckAsync();
        }

        private static string OwnershipLabel(ComponentOwnership ownership) =>
            ComponentLifecyclePresenter.FormatOwnership(ownership);

        private static string? BackendForComponent(string id) =>
            ComponentLifecyclePresenter.BackendForComponent(id);

        private static string FormatBytes(long value)
        {
            double bytes = Math.Max(0, value);
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
            return bytes.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }

        


        

        private async void GetStarted_Click(object sender, RoutedEventArgs e)
        {
            if (_verifyLocalChatCts != null || _autoSetupCts != null || _setupProfileSwitchBusy || _componentsBusy) return;
            // Browsing to a folder only fills the box; applying it is a separate button. Someone who
            // picks a folder and then presses Get Started has plainly chosen that folder, so finish
            // the job rather than dropping the choice on the floor and starting on a different root
            // than the one still displayed on screen.
            string shown = (LocalAiRootBox?.Text ?? string.Empty).Trim();
            // Corporate's storage panel is hidden and its portable data path is
            // fixed by the package. Never apply an old invisible text-box value.
            if (!PaRuX.Contracts.CorporateMode.IsActive && shown.Length > 0
                && !string.Equals(shown, _effectiveRoot, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await ApplyLocalAiRootAsync(shown);
                }
                catch (Exception ex)
                {
                    // Say so and stay put: continuing would silently use a different folder.
                    Log.Write("Onboarding GetStarted could not apply the shown local-AI root: " + ex.Message);
                    if (LocalAiRootText != null)
                        LocalAiRootText.Text = UserFailureRecoveryMapper.Map(ex, T("Couldn't use that folder", "Impossibile usare quella cartella")).FormatStatusLine();
                    return;
                }
            }

            if (_stateMachine.CanComplete())
            {
                _stateMachine.Complete();
                SettingsStore.Current.Data.OnboardingCompleted = true;
                SettingsStore.Current.Save();
                Completed?.Invoke();
                return;
            }

            // Readiness is unproven. It must not complete silently.
            IReadOnlyList<string> unprovenItems = _stateMachine.GetUnprovenItems()
                .Select(item => PaRuX.Services.OnboardingReadinessText.Localize(item, SetupProfileItalian)).ToList();
            string unprovenList = string.Join(Environment.NewLine, unprovenItems.Select(item => "• " + item));

            if (UnprovenReadinessText != null)
                UnprovenReadinessText.Text = unprovenList;
            // Expose the manual recovery controls after an unverified setup attempt.
            if (ManualSetupExpander != null) ManualSetupExpander.IsExpanded = true;
            if (UnprovenReadinessCard != null)
            {
                UnprovenReadinessCard.Visibility = Visibility.Visible;
                // The page is long (automatic setup card, components, first model), so the card sits below the fold: scroll to it.
                UnprovenReadinessCard.StartBringIntoView();
            }
            if (SetupSummaryText != null)
                SetupSummaryText.Text = T("Readiness is unproven: ", "La prontezza non è dimostrata: ") + string.Join("; ", unprovenItems);

            Log.Write("Onboarding completion attempted with unproven readiness: " + string.Join("; ", unprovenItems));

            if (XamlRoot != null)
            {
                var dialog = new ContentDialog
                {
                    Title = T("Unproven Chat Readiness", "Prontezza della chat non dimostrata"),
                    Content = T("The following readiness requirements were not verified:", "I seguenti requisiti di prontezza non sono stati verificati:")
                        + Environment.NewLine + Environment.NewLine
                        + unprovenList
                        + Environment.NewLine + Environment.NewLine
                        + T("If you proceed, chat may not work until these components are configured.", "Se prosegui, la chat potrebbe non funzionare finché questi componenti non sono configurati."),
                    PrimaryButtonText = T("Proceed anyway", "Prosegui comunque"),
                    CloseButtonText = T("Go back", "Indietro"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };

                ContentDialogResult result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary)
                {
                    return;
                }
            }
            else
            {
                if (!_unprovenWarningShown)
                {
                    _unprovenWarningShown = true;
                    return;
                }
            }

            _stateMachine.ForceCompleteWithWarning(unprovenItems);
            SettingsStore.Current.Data.OnboardingCompleted = true;
            SettingsStore.Current.Save();
            Completed?.Invoke();
        }
    }
}
