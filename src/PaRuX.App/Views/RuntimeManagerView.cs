using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    public sealed partial class RuntimeManagerView : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly DispatcherQueue _dispatcher;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly ProgressBar _progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        private readonly Border _activityBar = new Border
        {
            Padding = new Thickness(16, 10, 16, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        private readonly Button _cancelInstallButton = new Button
        {
            Content = T("Cancel active install", "Annulla l'installazione in corso"),
            Visibility = Visibility.Collapsed
        };
        private readonly StackPanel _components = new StackPanel { Spacing = 14 };
        private readonly TextBlock _performanceSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.82 };
        private readonly TextBlock _advisorSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.82 };
        private readonly TextBlock _selectedModelText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Opacity = 0.68 };
        private readonly ComboBox _performanceMode = new ComboBox { MinWidth = 140 };
        private readonly ComboBox _workload = new ComboBox { MinWidth = 150 };
        private CancellationTokenSource? _performanceCts;
        /// <summary>Install jobs started from this view, keyed by component id (one per card). Each job owns its own
        /// cancellation source and wait loop, so starting a second install never cancels the first one's status wait.</summary>
        private readonly Dictionary<string, InstallJob> _installJobs = new Dictionary<string, InstallJob>(StringComparer.Ordinal);
        /// <summary>Server install id of the job whose status is shown in the activity bar; the bar's Cancel button targets it.</summary>
        private string? _activeInstallId;

        private sealed class InstallJob
        {
            public CancellationTokenSource Cts { get; } = new CancellationTokenSource();
            public string? InstallId { get; set; }
            public string Status { get; set; } = string.Empty;
            /// <summary>The status line on the card currently rendered for this job (rebuilt by Render).</summary>
            public TextBlock? StatusLine { get; set; }
        }
        private string? _activeOptimizeId;
        private string? _activeRaceId;
        private string? _selectedModelPath;
        private RuntimeManagerHardwareStatus? _lastRuntimeStatus;
        private List<ComponentStatus> _lastComponents = new List<ComponentStatus>();
        /// <summary>GGUF loader card under the ComfyUI component. Its content is rebuilt by RenderGgufCard.</summary>
        private readonly ContentControl _ggufHost = new ContentControl();
        private GgufNodeStatusDto? _ggufNode;
        private string? _ggufLoadError;
        private string? _ggufNotice;
        private bool _ggufBusy;

        public RuntimeManagerView()
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            Content = BuildUi();
            Loaded += async (_, _) => { if (Visibility == Visibility.Visible) await RefreshAsync(); };
            Unloaded += (_, _) =>
            {
                foreach (InstallJob job in _installJobs.Values.ToArray()) job.Cts.Cancel();
                _performanceCts?.Cancel();
            };
        }

        public async void OnShown() => await RefreshAsync();

        private UIElement BuildUi()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            if (Application.Current.Resources.TryGetValue("PaRuXSurfaceSubtleBrush", out object? bg) && bg is Microsoft.UI.Xaml.Media.Brush bgBrush)
                _activityBar.Background = bgBrush;
            if (Application.Current.Resources.TryGetValue("PaRuXStrokeBrush", out object? border) && border is Microsoft.UI.Xaml.Media.Brush borderBrush)
                _activityBar.BorderBrush = borderBrush;

            AutomationProperties.SetAutomationId(_status, "RuntimeManager_Status_Text");
            AutomationProperties.SetAutomationId(_progress, "RuntimeManager_Progress_Bar");
            AutomationProperties.SetAutomationId(_cancelInstallButton, "RuntimeManager_CancelInstall_Button");
            _cancelInstallButton.Click += async (_, _) => await CancelActiveInstallAsync();
            _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateActivityBarVisibility());

            var barInner = new StackPanel { Spacing = 6, MaxWidth = 1000, HorizontalAlignment = HorizontalAlignment.Stretch };
            barInner.Children.Add(_progress);
            var barStatusRow = new Grid { ColumnSpacing = 12 };
            barStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            barStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _status.VerticalAlignment = VerticalAlignment.Center;
            barStatusRow.Children.Add(_status);
            Grid.SetColumn(_cancelInstallButton, 1);
            barStatusRow.Children.Add(_cancelInstallButton);
            barInner.Children.Add(barStatusRow);
            _activityBar.Child = barInner;
            Grid.SetRow(_activityBar, 0);
            root.Children.Add(_activityBar);

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var body = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(24),
                MaxWidth = 1000,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            scroll.Content = body;
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            body.Children.Add(new TextBlock { Text = T("Runtime Manager", "Runtime Manager"), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            body.Children.Add(GuidanceUi.Intro(WorkspaceGuideIds.Runtime));
            GuidanceUi.Help(_performanceMode, ControlHelpIds.RuntimeProfile);
            AutomationProperties.SetAutomationId(_performanceMode, "RuntimeManager_PerformanceMode_ComboBox");
            AutomationProperties.SetName(_performanceMode, T("Performance mode", "Modalità prestazioni"));
            AutomationProperties.SetAutomationId(_workload, "RuntimeManager_Workload_ComboBox");
            AutomationProperties.SetName(_workload, T("Workload", "Carico di lavoro"));
            body.Children.Add(new TextBlock
            {
                Text = T("Manage local runtimes and optimize inference for this PC. User-managed tools are never changed automatically.", "Gestisci i runtime locali e ottimizza l'inferenza per questo PC. Gli strumenti gestiti dall'utente non vengono mai modificati automaticamente."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var refresh = new Button { Content = T("Refresh", "Aggiorna") };
            AutomationProperties.SetAutomationId(refresh, "RuntimeManager_Refresh_Button");
            refresh.Click += async (_, _) => await RunButtonBusyAsync(refresh, T("Checking…", "Controllo…"), RefreshAsync);
            row.Children.Add(refresh);
            body.Children.Add(row);
            body.Children.Add(BuildSuggestionsCard());
            body.Children.Add(BuildPerformanceCard());
            var contextOptions = new Expander
            {
                Header = T("Advanced context and memory tuning", "Regolazione avanzata di contesto e memoria"),
                Content = BuildContextCard(),
                IsExpanded = false
            };
            AutomationProperties.SetAutomationId(contextOptions, "RuntimeManager_ContextOptions_Expander");
            body.Children.Add(contextOptions);
            body.Children.Add(new TextBlock
            {
                Text = T("Runtime components", "Componenti del runtime"),
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 0)
            });
            body.Children.Add(_components);
            return root;
        }

        private UIElement BuildPerformanceCard()
        {
            var card = new Border { Padding = new Thickness(16), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
            var body = new StackPanel { Spacing = 10 };
            card.Child = body;
            body.Children.Add(new TextBlock
            {
                Text = T("Inference Performance Engine", "Motore di prestazioni dell'inferenza"),
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            body.Children.Add(new TextBlock
            {
                Text = T("Compare measured speed and responsiveness, then apply an optimized local profile. PaRuX validates managed runtime updates before activating them.", "Confronta velocità e reattività misurate, poi applica un profilo locale ottimizzato. PaRuX convalida gli aggiornamenti dei runtime gestiti prima di attivarli."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.76
            });

            _performanceMode.Items.Add(new ComboBoxItem { Content = T("Balanced", "Bilanciato"), Tag = "balanced" });
            _performanceMode.Items.Add(new ComboBoxItem { Content = T("Turbo", "Turbo"), Tag = "turbo" });
            _performanceMode.Items.Add(new ComboBoxItem { Content = T("Eco", "Eco"), Tag = "eco" });
            _performanceMode.SelectedIndex = 0;
            _workload.Items.Add(new ComboBoxItem { Content = T("Chat", "Chat"), Tag = "chat" });
            _workload.Items.Add(new ComboBoxItem { Content = T("Coding", "Programmazione"), Tag = "coding" });
            _workload.Items.Add(new ComboBoxItem { Content = T("Long context / RAG", "Contesto lungo / RAG"), Tag = "long-context" });
            _workload.SelectedIndex = 0;

            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            controls.Children.Add(new TextBlock { Text = T("Mode", "Modalità"), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
            controls.Children.Add(_performanceMode);
            var applyMode = new Button { Content = T("Apply mode", "Applica la modalità") };
            AutomationProperties.SetAutomationId(applyMode, "RuntimeManager_ApplyMode_Button");
            applyMode.Click += async (_, _) => await ApplyPerformanceModeAsync();
            controls.Children.Add(applyMode);
            controls.Children.Add(new TextBlock { Text = T("Workload", "Carico di lavoro"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Opacity = 0.7 });
            controls.Children.Add(_workload);
            body.Children.Add(controls);

            var modelActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var choose = new Button { Content = T("Choose GGUF…", "Scegli GGUF…") };
            AutomationProperties.SetAutomationId(choose, "RuntimeManager_ChooseModel_Button");
            choose.Click += async (_, _) => await ChoosePerformanceModelAsync();
            modelActions.Children.Add(choose);
            var optimize = new Button { Content = T("Optimize for this PC", "Ottimizza per questo PC") };
            AutomationProperties.SetAutomationId(optimize, "RuntimeManager_Optimize_Button");
            optimize.Click += async (_, _) => await OptimizeAsync();
            modelActions.Children.Add(optimize);
            var race = new Button { Content = T("Race installed runtimes…", "Gara tra i runtime installati…") };
            AutomationProperties.SetAutomationId(race, "RuntimeManager_Race_Button");
            race.Click += async (_, _) => await RaceRuntimesAsync();
            modelActions.Children.Add(race);
            var cancel = new Button { Content = T("Cancel performance test", "Annulla il test di prestazioni") };
            AutomationProperties.SetAutomationId(cancel, "RuntimeManager_CancelPerformance_Button");
            cancel.Click += async (_, _) => await CancelPerformanceAsync();
            modelActions.Children.Add(cancel);
            body.Children.Add(modelActions);
            body.Children.Add(_selectedModelText);
            body.Children.Add(_performanceSummary);
            body.Children.Add(new TextBlock
            {
                Text = T("PaRuX Optimization Advisor", "Consulente di ottimizzazione di PaRuX"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 0)
            });
            body.Children.Add(_advisorSummary);
            return card;
        }

        private Task? _refreshInFlight;

        /// <summary>Loaded and OnShown both request a refresh; overlapping runs would let the slower one overwrite
        /// newer status text (for example a cancel message), so concurrent requests share the running refresh.</summary>
        private Task RefreshAsync() => _refreshInFlight ??= RunRefreshAsync();

        private async Task RunRefreshAsync()
        {
            try { await RefreshCoreAsync(); }
            finally { _refreshInFlight = null; }
        }

        private async Task RefreshCoreAsync()
        {
            SetBusy(true, "Discovering runtime components and performance state…");
            try
            {
                List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(CancellationToken.None);
                RuntimeManagerHardwareStatus runtime = await RuntimeManagerClient.Current.GetStatusAsync(CancellationToken.None);
                RuntimePerformanceStatusDto performance = await RuntimeManagerClient.Current.GetPerformanceStatusAsync(CancellationToken.None);
                List<RuntimeRegressionEvidenceDto> regressions = await RuntimeManagerClient.Current.GetRegressionEvidenceAsync(CancellationToken.None);
                _lastRuntimeStatus = runtime;
                _lastComponents = components;
                await LoadGgufNodeStatusAsync(CancellationToken.None);
                try { _runtimeUpdate = await AutoMaintenanceClient.Current.GetRuntimeUpdateAsync(CancellationToken.None); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _runtimeUpdate = null; }
                Render(components);
                await RefreshSuggestionsAsync(CancellationToken.None);
                RenderPerformance(performance, runtime, regressions.FirstOrDefault());
                // After RenderPerformance, which is what settles _selectedModelPath. The offered
                // lengths depend on both the selected model and this machine's current free memory,
                // so a list built once at open would offer settings that no longer fit.
                await RefreshContextOptionsAsync(CancellationToken.None);
                int ready = components.Count(c => c.Detected);
                _status.Text = ready + " / " + components.Count + T(" component(s) detected or configured.", " componenti rilevati o configurati.");
            }
            catch (Exception ex) { _status.Text = T("Runtime discovery failed: ", "Rilevamento dei runtime non riuscito: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private void RenderPerformance(
            RuntimePerformanceStatusDto performance,
            RuntimeManagerHardwareStatus runtime,
            RuntimeRegressionEvidenceDto? latestRegression)
        {
            SelectComboByTag(_performanceMode, performance.Mode);
            if (_selectedModelPath == null && !string.IsNullOrWhiteSpace(runtime.ActiveModelPath))
                _selectedModelPath = runtime.ActiveModelPath;
            if (_selectedModelPath == null)
                _selectedModelPath = performance.Profiles.FirstOrDefault()?.ModelPath;
            _selectedModelText.Text = _selectedModelPath == null
                ? T("Model: none selected. Choose an installed/configured GGUF before optimizing.", "Modello: nessuno selezionato. Scegli un GGUF installato/configurato prima di ottimizzare.")
                : T("Model: ", "Modello: ") + _selectedModelPath;


            string gpu = performance.Gpus.Count == 0
                ? "GPU telemetry unavailable"
                : string.Join(" · ", performance.Gpus.Select(item =>
                    item.Name + " " + (item.MemoryUsedMib?.ToString() ?? "?") + "/" + (item.MemoryTotalMib?.ToString() ?? "?") + " MiB"
                    + (item.TemperatureC.HasValue ? " · " + item.TemperatureC.Value.ToString("0") + "°C" : string.Empty)
                    + (item.PowerWatts.HasValue ? " · " + item.PowerWatts.Value.ToString("0") + " W" : string.Empty)));

            RuntimePerformanceProfileSelection? latest = _selectedModelPath == null ? null : performance.Profiles
                .Where(profile => string.Equals(profile.ModelPath, _selectedModelPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(profile => profile.TunedUtc)
                .FirstOrDefault();
            string measured = latest == null
                ? "No measured winner for this model yet."
                : "Winner " + latest.Profile.DisplayName
                    + " · " + latest.DecodeTokensPerSecond.ToString("0.0") + " decode tok/s"
                    + " · " + latest.PromptTokensPerSecond.ToString("0") + " prompt tok/s"
                    + (latest.TimeToFirstTokenMilliseconds.HasValue ? " · TTFT " + latest.TimeToFirstTokenMilliseconds.Value.ToString("0") + " ms" : string.Empty)
                    + (latest.SustainedDecodeTokensPerSecond.HasValue ? " · sustained " + latest.SustainedDecodeTokensPerSecond.Value.ToString("0.0") + " tok/s" : string.Empty)
                    + (latest.AverageGpuPowerWatts.HasValue ? " · " + latest.AverageGpuPowerWatts.Value.ToString("0") + " W avg" : string.Empty)
                    + (latest.MaxGpuTemperatureC.HasValue ? " · " + latest.MaxGpuTemperatureC.Value.ToString("0") + "°C max" : string.Empty)
                    + (latest.Profile.SpeculativeType != "none" ? " · " + latest.Profile.SpeculativeType : string.Empty);
            string regression = latestRegression == null
                ? "No managed-runtime regression decision recorded yet."
                : "Last runtime gate: " + latestRegression.Decision + " · " + latestRegression.OriginalTag + " → "
                    + latestRegression.CandidateTag + " · active " + latestRegression.ActiveTag
                    + (latestRegression.ImprovementPercent.HasValue
                        ? " · " + latestRegression.ImprovementPercent.Value.ToString("+0.0;-0.0;0.0") + "%" : string.Empty);
            string corporateRam = string.Empty;
            if (CorporateMode.IsActive && runtime.RamAvailableBytes is long windowsAvailable)
            {
                corporateRam = T("\nWindows available RAM: ", "\nRAM disponibile in Windows: ")
                    + (windowsAvailable / 1073741824d).ToString("0.0") + " GiB";
                if (runtime.CorporateAdmissibleBytes is long profileAvailable &&
                    runtime.CorporateSystemRamLimitPercent is double profileLimit)
                    corporateRam += T(" · PaRuX additional RAM allowance: ",
                        " · RAM aggiuntiva consentita a PaRuX: ")
                        + (profileAvailable / 1073741824d).ToString("0.0") + " GiB"
                        + T(" (system profile cap ", " (limite RAM totale del profilo ")
                        + profileLimit.ToString("0.#") + "%)";
                corporateRam += T(
                    "\nThis is live headroom, not a guarantee that the selected model will load. PaRuX can reclaim its own idle runtimes when needed.",
                    "\nÈ la memoria disponibile al momento, non la garanzia di caricamento del modello. PaRuX può liberare i propri runtime inattivi se necessario.");
            }
            _performanceSummary.Text = T("Mode ", "Modalità ") + performance.Mode + T(" · runtime ", " · runtime ") + (performance.ActiveRuntimeTag ?? T("unknown", "sconosciuto"))
                + corporateRam + "\n" + gpu + "\n" + measured + "\n" + regression;
            _advisorSummary.Text = BuildAdvisorSummary(runtime, latest);
        }

        private string BuildAdvisorSummary(RuntimeManagerHardwareStatus runtime, RuntimePerformanceProfileSelection? latest)
        {
            // GpuDetected/VramTotalMib both come from RuntimeManagerService's NVIDIA-only
            // nvidia-smi probe (LocalAiProcessManager.ProbeVramMibAsync) - they mean "an NVIDIA GPU
            // big enough for the CUDA flagship profile", not "a GPU is active", and are always 0 on
            // any non-NVIDIA machine by design. Reusing GpuDetected here as a blanket "no supported
            // GPU is active" claim was confirmed live to be actively wrong and confusing on this
            // AMD iGPU-only machine: a real Optimize for this PC run had just measured real
            // Vulkan-backend throughput (24.4 decode tok/s) on that same GPU, yet the advisor told
            // the operator to "configure a detected accelerator" - advice that made no sense since
            // the accelerator was already configured, detected, and actively serving inference.
            // GpuAdapters/GpuLargestDedicatedVideoMemoryBytes come from the separate DXGI-based
            // inventory (RuntimeHardwareEndpointExtensions.cs) that Model Hub's own hardware-fit
            // estimator already uses to show "AMD Radeon 780M Graphics 5.9 GB" correctly - that is
            // the real "is some GPU present" signal, vendor-agnostic. GpuDetected only decides
            // whether to additionally explain the NVIDIA-flagship-profile ceiling once a real
            // measurement already exists.
            bool anyGpuPresent = runtime.GpuAdapters.Count > 0 || runtime.GpuLargestDedicatedVideoMemoryBytes > 0;
            var recommendations = new List<string>();
            if (!anyGpuPresent)
                recommendations.Add("Speed: no GPU was detected at all; PaRuX is running on CPU. Expect it to be much slower - configure a detected accelerator or use a smaller quantized GGUF.");
            else if (latest == null)
                recommendations.Add("Speed: run Optimize for this PC. PaRuX has no same-model measurement yet, so changing batch, KV cache or GPU layout would be guesswork.");
            else
            {
                recommendations.Add("Speed: keep the measured winner for " + SelectedTag(_workload, "chat")
                    + " (" + latest.DecodeTokensPerSecond.ToString("0.0") + " decode tok/s). PaRuX keeps the selected text model resident until media, gaming or OFF needs the GPU.");
                if (!runtime.GpuDetected)
                {
                    string vramNote = runtime.GpuLargestDedicatedVideoMemoryBytes > 0
                        ? " (largest adapter: " + (runtime.GpuLargestDedicatedVideoMemoryBytes / 1024.0 / 1024.0 / 1024.0).ToString("0.0") + " GB)"
                        : string.Empty;
                    recommendations.Add("Speed ceiling: no NVIDIA GPU with at least 12GB VRAM was found" + vramNote
                        + ", so PaRuX's CUDA flagship profile isn't offered here - the measured winner above already reflects the best fit for this hardware.");
                }
                if (latest.Profile.SpeculativeType == "none")
                    recommendations.Add("Speculative decoding: no compatible measured winner is active. Add a compatible draft model only if a benchmark beats this baseline.");
                if (latest.TimeToFirstTokenMilliseconds is double ttft && ttft > 1500)
                    recommendations.Add("Latency: TTFT is " + ttft.ToString("0") + " ms. Re-run optimization after a runtime/driver/model change and compare prompt-cache cold versus warm results.");
            }

            recommendations.Add("Quality: do not train by default. First build a task-specific Eval Lab dataset from repeated failures; curate a dataset or adapter only when the same measured gap remains across prompts.");
            recommendations.Add("Model choice: Auto should remain the default; use Manual only when exact reproducibility or a fixed compliance profile matters.");
            return string.Join("\n", recommendations.Select((item, index) => (index + 1) + ". " + item));
        }

        private async Task ApplyPerformanceModeAsync()
        {
            string mode = SelectedTag(_performanceMode, "balanced");
            try
            {
                string applied = await RuntimeManagerClient.Current.SetPerformanceModeAsync(mode, CancellationToken.None);
                _performanceSummary.Text = T("Performance mode set to ", "Modalità prestazioni impostata su ") + applied + T(". Existing measured profiles are retained; new optimization runs use this scoring policy.", ". I profili già misurati vengono conservati; le nuove ottimizzazioni usano questa politica di punteggio.");
            }
            catch (Exception ex)
            {
                _performanceSummary.Text = T("Applying performance mode failed: ", "Applicazione della modalità prestazioni non riuscita: ") + ex.Message;
            }
        }

        private async Task ChoosePerformanceModelAsync()
        {
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add(".gguf");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFile file = await picker.PickSingleFileAsync();
                if (file == null) return;
                _selectedModelPath = file.Path;
                _selectedModelText.Text = T("Model: ", "Modello: ") + file.Path;
            }
            catch (Exception ex)
            {
                _performanceSummary.Text = T("Choosing a GGUF file failed: ", "Scelta del file GGUF non riuscita: ") + ex.Message;
            }
        }

        private async Task OptimizeAsync()
        {
            if (string.IsNullOrWhiteSpace(_selectedModelPath))
            {
                await ChoosePerformanceModelAsync();
                if (string.IsNullOrWhiteSpace(_selectedModelPath)) return;
            }

            var dialog = new ContentDialog
            {
                Title = T("Optimize local inference for this PC?", "Ottimizzare l'inferenza locale per questo PC?"),
                Content = T("PaRuX will temporarily stop/reload the text model, benchmark several safe llama.cpp configurations and may stress the GPU. Media generation and Gaming Mode must be idle. No clocks or driver power limits are changed.", "PaRuX fermerà/ricaricherà temporaneamente il modello di testo, misurerà diverse configurazioni sicure di llama.cpp e potrebbe mettere sotto sforzo la GPU. La generazione multimediale e la Modalità Gaming devono essere inattive. Non vengono modificati clock né limiti di potenza del driver."),
                PrimaryButtonText = T("Optimize", "Ottimizza"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ResetPerformanceCancellation();
            CancellationToken ct = _performanceCts!.Token;
            SetBusy(true, "Starting measured inference optimization…");
            try
            {
                RuntimeOptimizationRun started = await RuntimeManagerClient.Current.StartOptimizeAsync(new RuntimeOptimizationRequest
                {
                    ModelPath = _selectedModelPath!,
                    Label = System.IO.Path.GetFileNameWithoutExtension(_selectedModelPath),
                    Workload = SelectedTag(_workload, "chat"),
                    IncludeSpeculative = true,
                    IncludeMultiGpu = true,
                    SustainedValidation = true
                }, ct);
                _activeOptimizeId = started.Id;
                RuntimeOptimizationRun final = await RuntimeManagerClient.Current.WaitForOptimizeAsync(started.Id, progress =>
                {
                    _dispatcher.TryEnqueue(() => _performanceSummary.Text = progress.Stage);
                }, ct);
                if (final.Status != "completed")
                    throw new InvalidOperationException(final.Error ?? "Optimization ended as " + final.Status + ".");
                RuntimeOptimizationServerResult? winner = final.ServerCandidates
                    .FirstOrDefault(candidate => final.Winner != null
                        && RuntimeProfileSignature(candidate.Profile) == RuntimeProfileSignature(final.Winner));
                _performanceSummary.Text = T("Optimized: ", "Ottimizzato: ") + (final.Winner?.DisplayName ?? T("winner", "vincitore"))
                    + (winner?.DecodeTokensPerSecond is double decode ? " · " + decode.ToString("0.0") + T(" decode tok/s", " tok/s in decodifica") : string.Empty)
                    + (winner?.PromptTokensPerSecond is double prompt ? " · " + prompt.ToString("0") + T(" prompt tok/s", " tok/s sul prompt") : string.Empty)
                    + (winner?.TimeToFirstTokenMilliseconds is double ttft ? T(" · TTFT ", " · TTFT ") + ttft.ToString("0") + " ms" : string.Empty)
                    + (final.SpeculativeEnabled ? T(" · speculative enabled by measurement", " · speculativa attivata dalla misurazione") : T(" · speculative not beneficial", " · speculativa non vantaggiosa"));
            }
            catch (Exception ex)
            {
                _performanceSummary.Text = T("Optimize for this PC failed: ", "Ottimizzazione per questo PC non riuscita: ") + ex.Message;
            }
            finally
            {
                _activeOptimizeId = null;
                SetBusy(false, _performanceSummary.Text);
            }
        }

        private async Task RaceRuntimesAsync()
        {
            if (string.IsNullOrWhiteSpace(_selectedModelPath))
            {
                await ChoosePerformanceModelAsync();
                if (string.IsNullOrWhiteSpace(_selectedModelPath)) return;
            }
            string backend = _lastRuntimeStatus?.GpuDetected == true ? "text-cuda" : "text-vulkan";
            var dialog = new ContentDialog
            {
                Title = T("Race installed llama.cpp builds?", "Gara tra le build installate di llama.cpp?"),
                Content = T("Advanced regression guard: PaRuX benchmarks already-installed managed builds against the same GGUF and promotes another build only if it beats the current build by at least 3%. The text/media runtime must be stopped for the race.", "Protezione avanzata dalle regressioni: PaRuX misura le build gestite già installate sullo stesso GGUF e promuove un'altra build solo se batte quella attuale di almeno il 3%. Il runtime di testo/multimediale deve essere fermo per la gara."),
                PrimaryButtonText = T("Run race", "Avvia la gara"),
                CloseButtonText = T("Cancel", "Annulla"),
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ResetPerformanceCancellation();
            CancellationToken ct = _performanceCts!.Token;
            SetBusy(true, "Starting runtime build race…");
            try
            {
                RuntimeBuildRaceStatusDto started = await RuntimeManagerClient.Current.StartBuildRaceAsync(new RuntimeBuildRaceRequest
                {
                    Backend = backend,
                    ModelPath = _selectedModelPath!,
                    Workload = SelectedTag(_workload, "chat"),
                    MinimumImprovementPercent = 3
                }, ct);
                _activeRaceId = started.Id;
                RuntimeBuildRaceStatusDto final = await RuntimeManagerClient.Current.WaitForBuildRaceAsync(started.Id, progress =>
                {
                    _dispatcher.TryEnqueue(() => _performanceSummary.Text = progress.Stage);
                }, ct);
                if (final.Status != "completed") throw new InvalidOperationException(final.Error ?? final.Stage);
                _performanceSummary.Text = final.Stage + T(" Winner measured: ", " Vincitore misurato: ") + (final.WinnerTag ?? T("none", "nessuno")) + ".";
            }
            catch (Exception ex)
            {
                _performanceSummary.Text = T("Runtime build race failed: ", "Gara tra le build del runtime non riuscita: ") + ex.Message;
            }
            finally
            {
                _activeRaceId = null;
                SetBusy(false, _performanceSummary.Text);
            }
        }

        private async Task CancelPerformanceAsync()
        {
            try
            {
                if (_activeOptimizeId != null)
                    await RuntimeManagerClient.Current.CancelOptimizeAsync(_activeOptimizeId, CancellationToken.None);
                if (_activeRaceId != null)
                    await RuntimeManagerClient.Current.CancelBuildRaceAsync(_activeRaceId, CancellationToken.None);
                _performanceCts?.Cancel();
                _performanceSummary.Text = T("Performance cancellation requested.", "Annullamento delle prestazioni richiesto.");
            }
            catch (Exception ex) { _performanceSummary.Text = T("Performance cancellation failed: ", "Annullamento delle prestazioni non riuscito: ") + ex.Message; }
        }

        private void ResetPerformanceCancellation()
        {
            _performanceCts?.Cancel();
            _performanceCts?.Dispose();
            _performanceCts = new CancellationTokenSource();
        }

        private RuntimeUpdateSummaryDto? _runtimeUpdate;

        /// <summary>The managed text-runtime build pair the auto-updater tracks for a component (null for other components).</summary>
        private RuntimeUpdateBackendDto? UpdaterBackend(ComponentStatus component)
        {
            string? backend = Backend(component.Id);
            return backend is null or "media-comfyui"
                ? null
                : _runtimeUpdate?.Backends.FirstOrDefault(b => b.Backend == backend && b.Ownership == nameof(ComponentOwnership.PARUX_MANAGED));
        }

        private void Render(IReadOnlyList<ComponentStatus> components)
        {
            _components.Children.Clear();
            foreach (ComponentStatus component in components)
            {
                var card = new Border { Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
                var body = new StackPanel { Spacing = 6 };
                card.Child = body;
                AutomationProperties.SetAutomationId(card, "RuntimeManager_Component_" + component.Id + "_Card");
                AutomationProperties.SetName(card, component.DisplayName + ", " + Ownership(component.Ownership));

                var header = new Grid { ColumnSpacing = 8 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var title = new TextBlock { Text = component.DisplayName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                header.Children.Add(title);
                var ownership = new TextBlock { Text = Ownership(component.Ownership), FontSize = 11, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(ownership, 1); header.Children.Add(ownership);
                body.Children.Add(header);

                string state = component.Detected ? component.Health : component.Skipped ? "skipped" : "not configured";
                body.Children.Add(new TextBlock
                {
                    Text = state + (string.IsNullOrWhiteSpace(component.Version) ? string.Empty : " · " + component.Version),
                    FontSize = 12,
                    Opacity = 0.76,
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(component.Path))
                    body.Children.Add(new TextBlock { Text = component.Path, FontSize = 11, Opacity = 0.66, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(component.ValidationMessage))
                    body.Children.Add(new TextBlock { Text = component.ValidationMessage, FontSize = 11, Opacity = 0.66, TextWrapping = TextWrapping.Wrap });

                RuntimeUpdateBackendDto? updater = UpdaterBackend(component);
                if (updater != null)
                {
                    string line = "Active build: " + (updater.Active ?? "unknown")
                        + " · Previous build kept: " + (updater.Previous ?? "none")
                        + (updater.Phase is "probation" ? " · new build on probation (rolls back by itself if its first launches fail)" : string.Empty)
                        + (updater.Phase is "pending_activation" ? " · update ready, waiting for the model to be idle" : string.Empty);
                    var buildLine = new TextBlock { Text = line, FontSize = 11, Opacity = 0.76, TextWrapping = TextWrapping.Wrap };
                    AutomationProperties.SetAutomationId(buildLine, "RuntimeManager_Component_" + component.Id + "_Builds_Text");
                    body.Children.Add(buildLine);
                }

                // A card with its own install in flight shows that job's status (including "queued") and Cancel,
                // and hides Install so the same component is not started twice from this view.
                bool installing = _installJobs.TryGetValue(component.Id, out InstallJob? runningJob) && runningJob != null;
                if (installing && runningJob != null)
                {
                    var installLine = new TextBlock { Text = runningJob.Status, FontSize = 12, TextWrapping = TextWrapping.Wrap };
                    AutomationProperties.SetAutomationId(installLine, "RuntimeManager_Component_" + component.Id + "_Install_Status_Text");
                    runningJob.StatusLine = installLine;
                    body.Children.Add(installLine);
                }

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
                if (component.Actions.Contains("install") && !installing)
                    actions.Children.Add(ActionButton(component.Detected ? "Install / update…" : "Install with PaRuX…", () => InstallAsync(component), "RuntimeManager_Component_" + component.Id + "_Install_Button", busyText: T("Checking…", "Controllo…")));
                if (component.Actions.Contains("rollback") && updater?.PreviousTag is { Length: > 0 } previousTag)
                    actions.Children.Add(ActionButton("Roll back to " + updater.Previous, async () =>
                    {
                        string backend = Backend(component.Id)!;
                        SetBusy(true, T("Unloading active model before updating runtime…", "Scaricamento del modello attivo prima dell'aggiornamento del runtime…"));
                        try
                        {
                            await RuntimeManagerClient.Current.RollbackAsync(backend, previousTag, null, CancellationToken.None, updater.PreviousToolkit, autoUnload: true);
                            _status.Text = component.DisplayName + T(" rolled back to ", " ripristinato a ") + updater.Previous + ".";
                            await RefreshAsync();
                        }
                        finally { SetBusy(false, _status.Text); }
                    }, "RuntimeManager_Component_" + component.Id + "_RollbackPrevious_Button"));
                if (component.Actions.Contains("rollback"))
                    actions.Children.Add(ActionButton("Rollback…", () => RollbackAsync(component), "RuntimeManager_Component_" + component.Id + "_Rollback_Button", busyText: T("Checking…", "Controllo…")));
                if (component.Actions.Contains("locate") || component.Actions.Contains("relocate"))
                    actions.Children.Add(ActionButton(component.Actions.Contains("relocate") ? "Change location…" : "Locate existing…", () => LocateAsync(component), "RuntimeManager_Component_" + component.Id + "_Locate_Button"));
                if (component.Actions.Contains("remove"))
                    actions.Children.Add(ActionButton("Forget location", async () =>
                    {
                        await RuntimeManagerClient.Current.RemoveLocationAsync(component.Id, CancellationToken.None);
                        await RefreshAsync();
                    }, "RuntimeManager_Component_" + component.Id + "_Forget_Button"));
                if (component.Actions.Contains("skip"))
                    actions.Children.Add(ActionButton("Skip for now", async () =>
                    {
                        await RuntimeManagerClient.Current.SkipAsync(component.Id, CancellationToken.None);
                        await RefreshAsync();
                    }, "RuntimeManager_Component_" + component.Id + "_Skip_Button"));
                if (component.Actions.Contains("unskip"))
                    actions.Children.Add(ActionButton("Configure now", async () =>
                    {
                        await RuntimeManagerClient.Current.UnskipAsync(component.Id, CancellationToken.None);
                        await RefreshAsync();
                    }, "RuntimeManager_Component_" + component.Id + "_Unskip_Button"));
                if (installing && runningJob != null)
                {
                    InstallJob ownJob = runningJob;
                    actions.Children.Add(ActionButton(T("Cancel install", "Annulla installazione"), () => CancelInstallJobAsync(ownJob), "RuntimeManager_Component_" + component.Id + "_CancelInstall_Button"));
                }
                if (actions.Children.Count > 0) body.Children.Add(actions);
                _components.Children.Add(card);
                if (component.Id == "comfyui")
                {
                    _components.Children.Add(_ggufHost);
                    RenderGgufCard();
                }
            }
        }

        private async Task LoadGgufNodeStatusAsync(CancellationToken ct)
        {
            try
            {
                _ggufNode = await RuntimeManagerClient.Current.GetGgufNodeStatusAsync(ct);
                _ggufLoadError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ggufNode = null;
                _ggufLoadError = T("GGUF loader status unavailable: ", "Stato del loader GGUF non disponibile: ") + ex.Message;
            }
        }

        private void RenderGgufCard()
        {
            string title = T("GGUF loader for media models (ComfyUI-GGUF)", "Loader GGUF per modelli media (ComfyUI-GGUF)");
            var card = new Border { Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
            var body = new StackPanel { Spacing = 6 };
            card.Child = body;
            AutomationProperties.SetAutomationId(card, "RuntimeManager_GgufNode_Card");
            AutomationProperties.SetName(card, title);

            body.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

            string statusLine = _ggufNode == null
                ? T("Status not loaded yet.", "Stato non ancora caricato.")
                : GgufStateText(_ggufNode.State, _ggufNode.Message);
            var statusText = new TextBlock { Text = statusLine, FontSize = 12, Opacity = 0.76, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(statusText, "RuntimeManager_GgufNode_Status_Text");
            body.Children.Add(statusText);

            if (!string.IsNullOrWhiteSpace(_ggufLoadError))
                body.Children.Add(new TextBlock { Text = _ggufLoadError, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(_ggufNotice))
                body.Children.Add(new TextBlock { Text = _ggufNotice, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (_ggufBusy)
                body.Children.Add(new ProgressBar { IsIndeterminate = true });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            if (_ggufNode != null)
            {
                switch (_ggufNode.State)
                {
                    case "not_installed":
                        actions.Children.Add(GgufButton(T("Install (needs Internet)", "Installa (richiede Internet)"),
                            "RuntimeManager_GgufNode_Install_Button", ConfirmAndInstallGgufNodeAsync));
                        break;
                    case "installed_unverified":
                        actions.Children.Add(GgufButton(T("Verify", "Verifica"),
                            "RuntimeManager_GgufNode_Verify_Button", VerifyGgufNodeAsync));
                        actions.Children.Add(GgufButton(T("Reinstall", "Reinstalla"),
                            "RuntimeManager_GgufNode_Install_Button", ConfirmAndInstallGgufNodeAsync));
                        actions.Children.Add(GgufButton(T("Remove", "Rimuovi"),
                            "RuntimeManager_GgufNode_Remove_Button", RemoveGgufNodeAsync));
                        break;
                    case "verified":
                        actions.Children.Add(GgufButton(T("Reinstall", "Reinstalla"),
                            "RuntimeManager_GgufNode_Install_Button", ConfirmAndInstallGgufNodeAsync));
                        actions.Children.Add(GgufButton(T("Remove", "Rimuovi"),
                            "RuntimeManager_GgufNode_Remove_Button", RemoveGgufNodeAsync));
                        break;
                }
            }
            if (actions.Children.Count > 0) body.Children.Add(actions);

            _ggufHost.Content = card;
        }

        private static string GgufStateText(string state, string message) => state switch
        {
            "not_installed" => T("Not installed.", "Non installato."),
            "installed_unverified" => T("Installed, not verified yet. Restart the media engine (ComfyUI) so it loads the node, then press Verify.",
                "Installato, non ancora verificato. Riavvia il motore media (ComfyUI) perché carichi il nodo, poi premi Verifica."),
            "verified" => T("Verified: the running ComfyUI loads the GGUF nodes. GGUF media models are offered in the Model Hub; each workflow is still checked before it runs.",
                "Verificato: il ComfyUI in esecuzione carica i nodi GGUF. I modelli media GGUF sono proposti nel Model Hub; ogni workflow viene comunque controllato prima dell'esecuzione."),
            "user_managed" => T("Installed by you; PaRuX will not modify it.", "Installato da te; PaRuX non lo modificherà."),
            "pin_missing" => T("Not available in this build yet (integrity pin missing).", "Non ancora disponibile in questa build (manca il pin di integrità)."),
            "runtime_not_managed" => T("Install the PaRuX media engine first.", "Installa prima il motore media di PaRuX."),
            _ => string.IsNullOrWhiteSpace(message) ? state : state + " · " + message
        };

        private Button GgufButton(string label, string automationId, Func<Task> action)
        {
            var button = new Button { Content = label, FontSize = 12, IsEnabled = !_ggufBusy };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += async (_, _) => await action();
            return button;
        }

        private async Task ConfirmAndInstallGgufNodeAsync()
        {
            if (_ggufBusy) return;
            var dialog = new ContentDialog
            {
                Title = T("Install the GGUF loader for media models?", "Installare il loader GGUF per i modelli media?"),
                Content = T(
                    "PaRuX will download the pinned open-source ComfyUI-GGUF node (Apache-2.0) from GitHub and the gguf Python package from PyPI. It installs only into PaRuX's own ComfyUI, and you can remove it later from this card.",
                    "PaRuX scaricherà il nodo open source ComfyUI-GGUF, fissato a una versione precisa (Apache-2.0), da GitHub e il pacchetto Python gguf da PyPI. Viene installato solo nel ComfyUI di PaRuX e potrai rimuoverlo in seguito da questa scheda."),
                PrimaryButtonText = T("Install", "Installa"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await RunGgufOperationAsync(async () =>
                (await RuntimeManagerClient.Current.InstallGgufNodeAsync(CancellationToken.None)).Message);
        }

        private Task VerifyGgufNodeAsync() =>
            RunGgufOperationAsync(async () =>
                (await RuntimeManagerClient.Current.VerifyGgufNodeAsync(CancellationToken.None)).Message);

        private Task RemoveGgufNodeAsync() =>
            RunGgufOperationAsync(async () =>
                (await RuntimeManagerClient.Current.UninstallGgufNodeAsync(CancellationToken.None)).Message);

        /// <summary>Runs one GGUF node operation with the card disabled, shows its outcome or error on the card, and then
        /// reloads the node status. Errors never leave the card silently unchanged.</summary>
        private async Task RunGgufOperationAsync(Func<Task<string>> operation)
        {
            if (_ggufBusy) return;
            _ggufBusy = true;
            _ggufNotice = null;
            RenderGgufCard();
            try
            {
                string message = await operation();
                _ggufNotice = string.IsNullOrWhiteSpace(message) ? null : message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ggufNotice = ex.Message;
            }
            finally
            {
                await LoadGgufNodeStatusAsync(CancellationToken.None);
                _ggufBusy = false;
                RenderGgufCard();
            }
        }

        private Button ActionButton(string label, Func<Task> action, string? automationId = null, string? busyText = null)
        {
            var button = new Button { Content = label, FontSize = 12 };
            if (automationId != null) AutomationProperties.SetAutomationId(button, automationId);
            button.Click += async (_, _) =>
            {
                try
                {
                    if (busyText != null)
                        await RunButtonBusyAsync(button, busyText, action);
                    else
                        await action();
                }
                catch (Exception ex) { _status.Text = ex.Message; SetBusy(false, _status.Text); }
            };
            return button;
        }

        private static async Task RunButtonBusyAsync(Button button, string busyText, Func<Task> action)
        {
            object? originalContent = button.Content;
            bool wasEnabled = button.IsEnabled;
            button.IsEnabled = false;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
            panel.Children.Add(new TextBlock { Text = busyText, VerticalAlignment = VerticalAlignment.Center });
            button.Content = panel;
            try
            {
                await action();
            }
            finally
            {
                button.Content = originalContent;
                button.IsEnabled = wasEnabled;
            }
        }

        private async Task InstallAsync(ComponentStatus component)
        {
            string backend = Backend(component.Id) ?? throw new InvalidOperationException("This component has no PaRuX-managed installer.");
            if (_installJobs.ContainsKey(component.Id))
            {
                _status.Text = T("An install for this component is already running.", "Un'installazione per questo componente è già in corso.");
                return;
            }
            SetBusy(true, "Loading available builds for " + component.DisplayName + "…");
            List<RuntimeBuildOption> options = await RuntimeManagerClient.Current.GetAvailableBuildsAsync(backend, CancellationToken.None);
            if (options.Count == 0) throw new InvalidOperationException("No compatible Windows builds are currently available.");

            RuntimeBuildOption? selected = await PickBuildAsync("Install / update " + component.DisplayName, options, preferRecommended: true);
            if (selected == null) { SetBusy(false, "Install cancelled."); return; }

            // Each install is its own job with its own token and wait loop, so starting another card's install
            // never cancels this one's status wait. The server queues installs; a queued job says so on its card.
            var job = new InstallJob { Status = T("Starting install…", "Avvio dell'installazione…") };
            _installJobs[component.Id] = job;
            CancellationToken ct = job.Cts.Token;
            try
            {
                Render(_lastComponents);
                SetBusy(true, T("Unloading active model before updating runtime…", "Scaricamento del modello attivo prima dell'aggiornamento del runtime…"));
                RuntimeInstallStatus started = await RuntimeManagerClient.Current.StartInstallAsync(backend, selected.Tag, selected.Variant, ct, autoUnload: true);
                job.InstallId = started.Id;
                if (started.Stage == "queued") job.Status = QueuedInstallText;
                _activeInstallId ??= started.Id;
                ShowInstallStatus(job);
                SetBusy(true, string.Empty);
                RuntimeInstallStatus final = await RuntimeManagerClient.Current.WaitForInstallAsync(started.Id, progress =>
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        bool queued = progress.Stage == "queued";
                        var presentation = InstallProgressPresenter.Present(progress, component.DisplayName);
                        if (queued)
                            _progress.IsIndeterminate = true;
                        else
                        {
                            _progress.IsIndeterminate = presentation.IsIndeterminate;
                            if (presentation.Fraction.HasValue)
                            {
                                _progress.Minimum = 0;
                                _progress.Maximum = 1;
                                _progress.Value = presentation.Fraction.Value;
                            }
                        }
                        job.Status = queued ? QueuedInstallText : presentation.FullText;
                        ShowInstallStatus(job);
                    });
                }, ct);
                if (final.Stage != "completed")
                    throw new InvalidOperationException(final.Error ?? "Install ended as " + final.Stage + ".");

                string variant = string.IsNullOrWhiteSpace(final.Variant) ? string.Empty : " / " + final.Variant;
                if (backend == "media-comfyui" || string.IsNullOrWhiteSpace(final.PerformanceDecision))
                {
                    _status.Text = component.DisplayName + T(" installed and active: ", " installato e attivo: ") + final.Tag + variant + ".";
                }
                else
                {
                    string active = string.IsNullOrWhiteSpace(final.ActiveTag) ? "unknown" : final.ActiveTag;
                    _status.Text = component.DisplayName + T(" candidate installed: ", " candidato installato: ") + final.Tag
                        + T(" · active: ", " · attivo: ") + active
                        + T(" · performance gate: ", " · soglia di prestazioni: ") + final.PerformanceDecision
                        + (string.IsNullOrWhiteSpace(final.PerformanceMessage) ? string.Empty : " · " + final.PerformanceMessage);
                }
            }
            finally
            {
                _installJobs.Remove(component.Id);
                if (job.InstallId != null && _activeInstallId == job.InstallId) _activeInstallId = null;
                _activeInstallId ??= _installJobs.Values.Select(other => other.InstallId).FirstOrDefault(id => id != null);
                SetBusy(false, _status.Text);
                await RefreshAsync();
            }
        }

        private static string QueuedInstallText => T("Queued: waits for the current install to finish.", "In coda: attende il termine dell'installazione in corso.");

        /// <summary>Shows a job's status on its card, and in the activity bar when that job is the one the bar follows.</summary>
        private void ShowInstallStatus(InstallJob job)
        {
            if (job.StatusLine != null) job.StatusLine.Text = job.Status;
            if (job.InstallId != null && _activeInstallId == job.InstallId) _status.Text = job.Status;
        }

        private async Task RollbackAsync(ComponentStatus component)
        {
            string backend = Backend(component.Id) ?? throw new InvalidOperationException("This component has no managed rollback surface.");
            List<RuntimeBuildOption> installed = await RuntimeManagerClient.Current.GetInstalledBuildsAsync(backend, CancellationToken.None);
            RuntimeBuildOption? target = await PickBuildAsync("Rollback " + component.DisplayName, installed.Where(x => !x.IsActive).ToList(), preferRecommended: false);
            if (target == null) return;
            SetBusy(true, T("Unloading active model before updating runtime…", "Scaricamento del modello attivo prima dell'aggiornamento del runtime…"));
            try
            {
                await RuntimeManagerClient.Current.RollbackAsync(backend, target.Tag, target.Variant, CancellationToken.None, autoUnload: true);
                _status.Text = component.DisplayName + T(" rolled back to ", " ripristinato a ") + target.Tag + (string.IsNullOrWhiteSpace(target.Variant) ? string.Empty : " / " + target.Variant) + ".";
                await RefreshAsync();
            }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task<RuntimeBuildOption?> PickBuildAsync(string title, IReadOnlyList<RuntimeBuildOption> options, bool preferRecommended)
        {
            if (options.Count == 0) { _status.Text = T("No alternate installed build is available.", "Nessuna build alternativa installata disponibile."); return null; }
            var combo = new ComboBox { MinWidth = 520 };
            foreach (RuntimeBuildOption option in options)
            {
                string flags = (option.IsActive ? " · active" : string.Empty)
                    + (option.InstalledLocally ? " · installed" : string.Empty)
                    + (option.Recommended ? " · recommended" : string.Empty);
                combo.Items.Add(new ComboBoxItem
                {
                    Content = option.Tag
                        + (string.IsNullOrWhiteSpace(option.Variant) ? string.Empty : " / " + option.Variant)
                        + (option.AssetSizeBytes > 0 ? " · " + FormatBytes(option.AssetSizeBytes) : string.Empty)
                        + flags,
                    Tag = option
                });
            }
            int recommendedIndex = preferRecommended ? options.ToList().FindIndex(option => option.Recommended) : -1;
            combo.SelectedIndex = recommendedIndex >= 0 ? recommendedIndex : 0;
            var dialog = new ContentDialog
            {
                Title = title,
                Content = combo,
                PrimaryButtonText = T("Continue", "Continua"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            return combo.SelectedItem is ComboBoxItem item ? item.Tag as RuntimeBuildOption : null;
        }

        private async Task LocateAsync(ComponentStatus component)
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
            await RuntimeManagerClient.Current.LocateAsync(component.Id, path, CancellationToken.None);
            await RefreshAsync();
        }

        private async Task CancelActiveInstallAsync()
        {
            string? id = _activeInstallId;
            InstallJob? job = id == null ? null : _installJobs.Values.FirstOrDefault(candidate => candidate.InstallId == id);
            if (job == null) { _status.Text = T("No Runtime Manager install is active in this view.", "Nessuna installazione di Runtime Manager è attiva in questa vista."); return; }
            await CancelInstallJobAsync(job);
        }

        /// <summary>Cancels one job: asks the server to stop it (or drop it from the queue), then ends this job's own wait loop.</summary>
        private async Task CancelInstallJobAsync(InstallJob job)
        {
            try
            {
                if (job.InstallId != null)
                    await RuntimeManagerClient.Current.CancelInstallAsync(job.InstallId, CancellationToken.None);
                job.Cts.Cancel();
                job.Status = T("Cancellation requested.", "Annullamento richiesto.");
                ShowInstallStatus(job);
            }
            catch (Exception ex) { _status.Text = T("Cancellation failed: ", "Annullamento non riuscito: ") + ex.Message; }
        }

        private void SetBusy(bool busy, string message)
        {
            // While any install job from this view is running, the progress bar and Cancel stay visible even if
            // an unrelated refresh finishes first.
            bool showBusy = busy || _installJobs.Count > 0;
            _progress.Visibility = showBusy ? Visibility.Visible : Visibility.Collapsed;
            _cancelInstallButton.Visibility = showBusy && _activeInstallId != null
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (!showBusy) _progress.IsIndeterminate = true;
            if (!string.IsNullOrWhiteSpace(message)) _status.Text = message;
            UpdateActivityBarVisibility();
        }

        private void UpdateActivityBarVisibility()
        {
            _activityBar.Visibility = _progress.Visibility == Visibility.Visible || !string.IsNullOrWhiteSpace(_status.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private static string SelectedTag(ComboBox combo, string fallback) =>
            combo.SelectedItem is ComboBoxItem item && item.Tag is string tag && !string.IsNullOrWhiteSpace(tag) ? tag : fallback;

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item && item.Tag is string value
                    && string.Equals(value, tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        private static string RuntimeProfileSignature(LlamaPerformanceProfileDto profile) =>
            profile.Id + "|" + profile.BatchSize + "|" + profile.UBatchSize + "|" + profile.ContextSize
            + "|" + profile.CacheTypeK + "|" + profile.SplitMode + "|" + profile.MainGpu
            + "|" + profile.SpeculativeType + "|" + profile.SpeculativeDraftMax;

        private static string? Backend(string componentId) => componentId switch
        {
            "llama-server-cuda" => "text-cuda",
            "llama-server-vulkan" => "text-vulkan",
            "comfyui" => "media-comfyui",
            _ => null
        };

        private static string Ownership(ComponentOwnership ownership) => ownership switch
        {
            ComponentOwnership.PARUX_MANAGED => "PaRuX managed",
            ComponentOwnership.USER_MANAGED => "User managed",
            ComponentOwnership.SYSTEM_DETECTED => "System detected",
            _ => ownership.ToString()
        };

        private static string FormatBytes(long value)
        {
            double bytes = Math.Max(0, value);
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
            return bytes.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }
    }
}
