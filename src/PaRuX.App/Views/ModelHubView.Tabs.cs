using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Model Hub tabs (Text models / Media / Downloads), the Media engine cards, and "Add a checkpoint from Hugging Face".
    /// The Text panel is the page that existed before; Media and Downloads receive their existing sections unchanged.</summary>
    public sealed partial class ModelHubView
    {
        private readonly Dictionary<ModelHubTab, UIElement> _tabPanels = new();
        private readonly Dictionary<ModelHubTab, SelectorBarItem> _tabItems = new();
        private SelectorBar? _tabBar;
        private ModelHubTab _activeTab = ModelHubTab.Start;

        private readonly StackPanel _engines = new StackPanel { Spacing = 10 };
        private readonly TextBlock _mediaIdleStatus = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        private readonly Dictionary<string, MediaEngineHubCard> _engineCards = new(StringComparer.Ordinal);
        private DispatcherTimer? _enginePoll;
        private EngineStatusRead? _engineRead;
        private EngineStatusRead? _mediaIdleRead;
        private long? _lastMediaIdleReadStarted;
        private static readonly TimeSpan MediaIdleReadInterval = TimeSpan.FromSeconds(6);

        private readonly TextBox _hfRepo = new TextBox { PlaceholderText = StartItalian ? "proprietario/nome (repository Hugging Face)" : "owner/name (Hugging Face repository)", MinWidth = 260 };
        private readonly TextBox _hfFile = new TextBox { PlaceholderText = StartItalian ? "percorso/nel/repo/modello.safetensors" : "path/inside/repo/model.safetensors", MinWidth = 320 };
        private readonly ComboBox _hfType = new ComboBox { MinWidth = 130 };
        private readonly Button _hfButton = new Button { Content = StartItalian ? "Verifica e scarica" : "Check and download" };
        private readonly TextBlock _hfStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private readonly StackPanel _hfRows = new StackPanel { Spacing = 8 };
        // File name -> workflow type of the checkpoints queued from this form, so their download state and Install buttons can be shown.
        private readonly Dictionary<string, string> _hfQueued = new(StringComparer.OrdinalIgnoreCase);

        private void BuildHubTabs(StackPanel outer, StackPanel textPanel)
        {
            _tabBar = new SelectorBar();
            AutomationProperties.SetAutomationId(_tabBar, "ModelHub_Tabs");
            foreach (ModelHubTab tab in ModelHubTabs.All)
            {
                if (CorporateMode.IsActive && (tab == ModelHubTab.Media || tab == ModelHubTab.Discover)) continue;
                var item = new SelectorBarItem { Text = ModelHubTabs.Label(tab, StartItalian) };
                AutomationProperties.SetAutomationId(item, ModelHubTabs.AutomationId(tab));
                _tabBar.Items.Add(item);
                _tabItems[tab] = item;
            }

            var mediaPanel = new StackPanel { Spacing = 18 };
            mediaPanel.Children.Add(Section(StartItalian ? "MOTORI · COMFYUI (IMMAGINE / VIDEO / MODIFICA), VOCE, IMMAGINE-A-3D, MUSICA" : "ENGINES · COMFYUI (IMAGE / VIDEO / EDIT), SPEECH, IMAGE-TO-3D, MUSIC", _engines));
            AutomationProperties.SetAutomationId(_mediaIdleStatus, "ModelHub_Media_IdleCleanup");
            mediaPanel.Children.Add(_mediaIdleStatus);
            mediaPanel.Children.Add(_mediaSection!);
            mediaPanel.Children.Add(BuildHuggingFaceSection());
            var downloadsPanel = new StackPanel { Spacing = 18 };
            downloadsPanel.Children.Add(_downloadsSection!);

            UIElement startPanel = BuildStartPanel();
            UIElement discoverPanel = BuildDiscoverPanel();
            _tabPanels[ModelHubTab.Start] = startPanel;
            _tabPanels[ModelHubTab.Discover] = discoverPanel;
            _tabPanels[ModelHubTab.Text] = textPanel;
            _tabPanels[ModelHubTab.Media] = mediaPanel;
            _tabPanels[ModelHubTab.Downloads] = downloadsPanel;

            outer.Children.Add(_tabBar);
            outer.Children.Add(startPanel);
            outer.Children.Add(discoverPanel);
            outer.Children.Add(textPanel);
            outer.Children.Add(mediaPanel);
            outer.Children.Add(downloadsPanel);

            // The technical one-line tally ("3 managed GGUF models · 354 candidates…") is for the catalogue tabs; the Start
            // board says the same thing in plain words, so it is hidden there. Messages from actions still show.
            _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => ApplyStatusVisibility());
            _tabBar.SelectedItem = _tabItems[ModelHubTab.Start];
            _tabBar.SelectionChanged += (_, _) =>
            {
                ModelHubTab selected = _tabItems.FirstOrDefault(p => ReferenceEquals(p.Value, _tabBar.SelectedItem)).Key;
                if (selected != _activeTab) SelectHubTab(selected);
            };
            SelectHubTab(ModelHubTab.Start);

            foreach (MediaEngineDefinition engine in MediaEngineHubPresenter.Engines)
                _engines.Children.Add(BuildEngineCardShell(engine));
            Loaded += (_, _) => StartEnginePolling();
        }

        private void SelectMountedTaskProfiles()
        {
            // The profile rows are already published by the current Core. Do not trigger Start's
            // normal model, hardware or engine refresh just to reveal an existing row.
            SelectHubTab(ModelHubTab.Start, refreshStart: false);
            if (_tabBar != null && _tabItems.TryGetValue(ModelHubTab.Start, out SelectorBarItem? item))
                _tabBar.SelectedItem = item;
        }

        private void SelectHubTab(ModelHubTab tab, bool refreshStart = true)
        {
            if (CorporateMode.IsActive && (tab == ModelHubTab.Media || tab == ModelHubTab.Discover)) tab = ModelHubTab.Text;
            if (_activeTab == ModelHubTab.Discover && tab != ModelHubTab.Discover)
            {
                InvalidateDiscoverSpeed();
                RetireDiscoverOnlineSearch(endVisit: true);
            }
            if (_activeTab == ModelHubTab.Media && tab != ModelHubTab.Media)
            {
                RetireMediaStartImageGuide();
                _mediaSelectionEpoch++;
                InvalidatePendingMediaSearch();
                InvalidateLegacyCheckpointCopy();
            }
            bool tabChanged = _activeTab != tab;
            if (tabChanged && (_activeTab == ModelHubTab.Downloads || tab == ModelHubTab.Downloads))
                _landedVerificationVisit++;
            if (tabChanged && _activeTab == ModelHubTab.Start) RetireStartEngineReview();
            if (tabChanged)
            {
                if (_activeTab == ModelHubTab.Text)
                {
                    RetireColdDiagnosticView();
                    _measuredShortlistVisit.Retire();
                    ClearMeasuredShortlistDisplays();
                }
                RetirePreparedEvidenceView();
                RetireCorporateImportReview();
            }
            _activeTab = tab;
            foreach (KeyValuePair<ModelHubTab, UIElement> pair in _tabPanels)
                pair.Value.Visibility = pair.Key == tab ? Visibility.Visible : Visibility.Collapsed;
            if (tab == ModelHubTab.Media) StartEnginePolling();
            else StopEnginePolling();
            if (tabChanged && tab == ModelHubTab.Text) RenderCandidates();
            if (tabChanged && tab == ModelHubTab.Downloads) RenderDownloads(_downloadJobs);
            if (tab == ModelHubTab.Discover) { RenderDiscover(); StartDiscoverPolling(); }
            else _discoverPoll?.Stop();
            if (tab == ModelHubTab.Start && refreshStart) _ = RefreshStartAsync();
            else _startPoll?.Stop();
            ApplyStatusVisibility();
        }

        private void ApplyStatusVisibility()
        {
            bool tally = _status.Text.Contains("GGUF model(s)", StringComparison.Ordinal);
            _status.Visibility = _activeTab == ModelHubTab.Start && tally ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---- Engines -------------------------------------------------------------------------------------------------

        private Border BuildEngineCardShell(MediaEngineDefinition engine)
        {
            var card = new Border
            {
                Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Tag = engine.Type
            };
            AutomationProperties.SetAutomationId(card, MediaEngineHubPresenter.AutomationIdFor(engine.Type));
            AutomationProperties.SetName(card, engine.Title);
            RenderEngineCard(card, MediaEngineHubPresenter.Unavailable(engine, StartItalian ? "Controllo in corso…" : "Checking…") with { ButtonEnabled = false, StatusLine = StartItalian ? "Controllo in corso" : "Checking" });
            return card;
        }

        private bool CanPollEngines() =>
            _activeTab == ModelHubTab.Media && IsLoaded && Visibility == Visibility.Visible && !CorporateMode.IsActive;

        private void StartEnginePolling()
        {
            if (!CanPollEngines() || _enginePoll is { IsEnabled: true }) return;
            _enginePoll ??= new DispatcherTimer();
            _enginePoll.Tick -= EnginePollTick;
            _enginePoll.Tick += EnginePollTick;
            UpdateEnginePollInterval();
            _enginePoll.Start();
            _ = RefreshEnginesAsync();
            _ = RefreshMediaIdleStatusAsync();
        }

        private void StopEnginePolling()
        {
            _enginePoll?.Stop();
            _mediaIdleStatus.Text = string.Empty;
            _mediaIdleStatus.Visibility = Visibility.Collapsed;
            EngineStatusRead? prior = _engineRead;
            EngineStatusRead? priorIdle = _mediaIdleRead;
            _engineRead = null;
            _mediaIdleRead = null;
            // Release ownership first: a new visit need not wait for transport
            // cancellation or for its retired read to complete.
            prior?.Cancel();
            priorIdle?.Cancel();
        }

        private void UpdateEnginePollInterval()
        {
            if (_enginePoll != null)
                _enginePoll.Interval = TimeSpan.FromSeconds(_engineCards.Values.Any(c => c.IsCancel || c.StatusLine == "Queued") ? 2 : 6);
        }

        private async void EnginePollTick(object? sender, object e)
        {
            if (!CanPollEngines()) { StopEnginePolling(); return; }
            _ = RefreshMediaIdleStatusAsync();
            await RefreshEnginesAsync();
        }

        // UI-thread lifetime: an await can finish inside a cancellation
        // callback, so dispose only after both paths have unwound.
        private sealed class EngineStatusRead
        {
            private readonly CancellationTokenSource _source = new();
            private bool _cancelling;
            private bool _finished;
            internal CancellationToken Token => _source.Token;

            internal void Cancel()
            {
                _cancelling = true;
                try { _source.Cancel(); }
                catch (AggregateException) { }
                finally
                {
                    _cancelling = false;
                    if (_finished) _source.Dispose();
                }
            }

            internal void Finish()
            {
                _finished = true;
                if (!_cancelling) _source.Dispose();
            }
        }

        private async Task RefreshEnginesAsync()
        {
            if (!CanPollEngines() || _engineRead != null) return;
            var read = new EngineStatusRead();
            _engineRead = read;
            CancellationToken token = read.Token;
            bool OwnsRead() => ReferenceEquals(_engineRead, read) && !token.IsCancellationRequested && CanPollEngines();
            try
            {
                foreach (Border shell in _engines.Children.OfType<Border>().ToList())
                {
                    if (!OwnsRead()) return;
                    MediaEngineDefinition engine = MediaEngineHubPresenter.Engines.First(e => e.Type == (string)shell.Tag);
                    MediaEngineHubCard model;
                    try
                    {
                        var observed = await MediaSetupClient.Current.GetAsync(engine.Type, token);
                        if (!OwnsRead()) return;
                        model = MediaEngineHubPresenter.Present(engine, observed);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        if (!OwnsRead()) return;
                        model = MediaEngineHubPresenter.Unavailable(engine, CustomCheckpointPresenter.ExtractServerError(ex.Message));
                    }
                    if (OwnsRead() && _engines.Children.Contains(shell)) RenderEngineCard(shell, model);
                }
                if (OwnsRead()) UpdateEnginePollInterval();
            }
            finally
            {
                if (ReferenceEquals(_engineRead, read)) _engineRead = null;
                read.Finish();
            }
        }

        private async Task RefreshMediaIdleStatusAsync()
        {
            // Reuse the Media tab's existing timer, but keep this bounded
            // observation independent of card reads and their busy cadence.
            if (!CanPollEngines() || _mediaIdleRead is not null
                || (_lastMediaIdleReadStarted is long started && Stopwatch.GetElapsedTime(started) < MediaIdleReadInterval))
                return;
            _lastMediaIdleReadStarted = Stopwatch.GetTimestamp();
            var read = new EngineStatusRead();
            _mediaIdleRead = read;
            CancellationToken token = read.Token;
            bool OwnsRead() => ReferenceEquals(_mediaIdleRead, read) && !token.IsCancellationRequested && CanPollEngines();
            try
            {
                MediaIdleStatusReceipt? idle = null;
                try { idle = await MediaIdleReleaseClient.ReadAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is HttpRequestException or System.IO.IOException
                    or OperationCanceledException or System.Text.Json.JsonException or LocalAiException
                    or InvalidOperationException) { }
                if (!OwnsRead()) return;
                string status = MediaIdleReleaseStatusText.Present(
                    idle?.ForCurrent(PaRuXServerController.TryReadReviewedCoreIdentity), StartItalian);
                if (_mediaIdleStatus.Text != status) _mediaIdleStatus.Text = status;
                _mediaIdleStatus.Visibility = Visibility.Visible;
            }
            finally
            {
                if (ReferenceEquals(_mediaIdleRead, read)) _mediaIdleRead = null;
                read.Finish();
            }
        }

        private void RenderEngineCard(Border shell, MediaEngineHubCard model)
        {
            _engineCards[model.Type] = model;
            string id = model.AutomationId;
            var panel = new StackPanel { Spacing = 4 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            head.Children.Add(new TextBlock { Text = model.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            bool speechPackages = model.Installed && model.Type == "speech";
            string statusText = speechPackages
                ? (StartItalian ? "Pacchetti installati" : model.StatusLine)
                : model.Installed ? (StartItalian ? "Installato" : "Installed")
                : model.StatusLine == "Queued" ? (StartItalian ? "In coda" : "Queued") : model.StatusLine;
            var state = new TextBlock { Text = statusText, FontSize = 12, Opacity = model.Installed ? 1.0 : 0.8 };
            AutomationProperties.SetAutomationId(state, id + "_Status");
            head.Children.Add(state);
            panel.Children.Add(head);
            if (model.SizeLine.Length > 0) panel.Children.Add(new TextBlock { Text = model.SizeLine, FontSize = 12, Opacity = 0.8 });
            if (model.LicenseLine.Length > 0) panel.Children.Add(new TextBlock { Text = model.LicenseLine, FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
            string detail = speechPackages ? MediaEngineHubPresenter.SpeechModelsNotVerified(StartItalian) : model.Detail;
            if (detail.Length > 0) panel.Children.Add(new TextBlock { Text = detail, FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap });
            if (model.ShowProgress)
            {
                var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = model.Indeterminate };
                if (!model.Indeterminate) bar.Value = model.Progress;
                AutomationProperties.SetAutomationId(bar, id + "_Progress");
                panel.Children.Add(bar);
            }
            bool storeBlocksEngine = !StoreEditionPolicy.AllowsExecutableDownloads
                && !model.Installed && !model.IsCancel && !model.IsStatusRetry;
            if (storeBlocksEngine)
                panel.Children.Add(new TextBlock
                {
                    Text = StartItalian ? "Non disponibile nell'edizione Microsoft Store." : StoreEditionPolicy.Reason,
                    FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap
                });
            string buttonLabel = model.IsStatusRetry && StartItalian ? "Riprova controllo"
                : model.ButtonLabel == "Queued" ? (StartItalian ? "In coda" : "Queued") : model.ButtonLabel;
            var button = new Button { Content = buttonLabel, IsEnabled = model.ButtonEnabled && !storeBlocksEngine };
            AutomationProperties.SetAutomationId(button, id + "_Button");
            AutomationProperties.SetName(button, buttonLabel + " " + model.Title);
            button.Click += async (_, _) =>
            {
                if (model.IsStatusRetry)
                {
                    if (_activeTab == ModelHubTab.Media && button.IsLoaded && ReferenceEquals(shell.Child, panel))
                        await RefreshEnginesAsync(); // Read status only, never start setup from an unknown card.
                    return;
                }
                await EngineButtonAsync(model.Type, model.IsCancel, button);
            };
            panel.Children.Add(button);
            shell.Child = panel;
        }

        private async Task EngineButtonAsync(string type, bool cancel, Button button)
        {
            button.IsEnabled = false;
            try
            {
                MediaSetupStatus next = cancel
                    ? await MediaSetupClient.Current.CancelAsync(type, CancellationToken.None)
                    : await MediaSetupClient.Current.StartAsync(type, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(next.Message)) _status.Text = next.Message;
                MediaEngineDefinition engine = MediaEngineHubPresenter.Engines.First(e => e.Type == type);
                Border? shell = _engines.Children.OfType<Border>().FirstOrDefault(b => (string)b.Tag == type);
                if (shell != null) RenderEngineCard(shell, MediaEngineHubPresenter.Present(engine, next));
                _enginePoll?.Stop();
                StartEnginePolling();
            }
            catch (Exception ex)
            {
                _status.Text = (StartItalian ? "Richiesta motore non riuscita: " : "Engine request failed: ") + CustomCheckpointPresenter.ExtractServerError(ex.Message);
                button.IsEnabled = true;
            }
        }

        // ---- Add a checkpoint from Hugging Face ----------------------------------------------------------------------

        private Border BuildHuggingFaceSection()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = StartItalian
                    ? "Aggiungi un fine-tune (compresi quelli non censurati) di una famiglia di modelli che PaRuX può eseguire. Inserisci il repository e il percorso esatto del file al suo interno. PaRuX legge l'elenco del repository, blocca il commit, chiede di rivedere la licenza, lo scarica e verifica la famiglia di modelli al termine. Un file di una famiglia non supportata dal flusso di lavoro viene rifiutato ed eliminato."
                    : "Add a fine-tune (including uncensored ones) of a model family PaRuX can run. Enter the repository and the exact file path inside it. "
                    + "PaRuX reads the repository listing itself, pins the commit, asks you to review the licence, downloads it and checks the model family when it finishes. "
                    + "A file from a family the workflow cannot run is refused and deleted.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78
            });
            foreach (string type in HuggingFaceCheckpointForm.Types) _hfType.Items.Add(type);
            _hfType.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(_hfRepo, "ModelHub_HfCheckpoint_Repo");
            AutomationProperties.SetName(_hfRepo, StartItalian ? "Repository Hugging Face" : "Hugging Face repository");
            AutomationProperties.SetAutomationId(_hfFile, "ModelHub_HfCheckpoint_File");
            AutomationProperties.SetName(_hfFile, StartItalian ? "Percorso del file nel repository" : "File path inside the repository");
            AutomationProperties.SetAutomationId(_hfType, "ModelHub_HfCheckpoint_Type");
            AutomationProperties.SetName(_hfType, StartItalian ? "Tipo di funzionalità" : "Capability type");
            AutomationProperties.SetAutomationId(_hfButton, "ModelHub_HfCheckpoint_Button");
            AutomationProperties.SetAutomationId(_hfStatus, "ModelHub_HfCheckpoint_Status");
            _hfButton.Click += async (_, _) => await AddHuggingFaceCheckpointAsync();
            // The old single row needed 900+ DIP of width (two large TextBoxes,
            // a ComboBox and an action). It was unusable on small laptops or with
            // Windows text scaling. Stack fields vertically with explicit labels.
            var row = new StackPanel { Orientation = Orientation.Vertical, Spacing = 10 };
            _hfRepo.MinWidth = 0;
            _hfFile.MinWidth = 0;
            _hfRepo.MinHeight = 44;
            _hfFile.MinHeight = 44;
            _hfRepo.HorizontalAlignment = HorizontalAlignment.Stretch;
            _hfFile.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.Children.Add(new TextBlock { Text = StartItalian ? "Repository Hugging Face" : "Hugging Face repository" });
            row.Children.Add(_hfRepo);
            row.Children.Add(new TextBlock { Text = StartItalian ? "Percorso del file nel repository" : "File path within the repository" });
            row.Children.Add(_hfFile);
            var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            _hfType.MinWidth = 132;
            _hfType.MinHeight = 44;
            _hfButton.MinHeight = 44;
            options.Children.Add(_hfType);
            options.Children.Add(_hfButton);
            row.Children.Add(options);
            panel.Children.Add(row);
            panel.Children.Add(_hfStatus);
            panel.Children.Add(_hfRows);
            return Section(StartItalian ? "AGGIUNGI UN CHECKPOINT DA HUGGING FACE" : "ADD A CHECKPOINT FROM HUGGING FACE", panel);
        }

        private async Task AddHuggingFaceCheckpointAsync()
        {
            string repo = _hfRepo.Text.Trim();
            string file = _hfFile.Text.Trim();
            string type = _hfType.SelectedItem as string ?? string.Empty;
            string? invalid = HuggingFaceCheckpointForm.Validate(repo, file, type);
            if (invalid != null) { _hfStatus.Text = invalid; return; }

            _hfButton.IsEnabled = false;
            _hfStatus.Text = StartItalian ? "Lettura dell'elenco del repository in corso…" : "Reading the repository listing…";
            try
            {
                HuggingFaceCheckpointResolution resolved = await MediaCheckpointsClient.Current.ResolveHuggingFaceAsync(repo, file, CancellationToken.None);
                if (resolved.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) || resolved.SizeBytes <= 0)
                    throw new InvalidOperationException(StartItalian
                        ? "Non è disponibile un SHA-256 verificabile del publisher. Nessun download avviato."
                        : "No verifiable publisher SHA-256 is available. No download was started.");
                bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartRepositoryDownloadAsync(
                    XamlRoot, resolved.RepoId, resolved.FileName,
                    async (revision, licenseEvidence) =>
                    {
                        if (!string.Equals(revision, resolved.Revision, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException(StartItalian ? "Il repository è cambiato durante la revisione. Riprova." : "The repository changed while you were reviewing it. Try again.");
                        var download = new ModelDownloadRequest
                        {
                            RepoId = resolved.RepoId,
                            FileName = resolved.FileName,
                            DownloadUrl = resolved.DownloadUrl,
                            SizeBytes = resolved.SizeBytes,
                            ExpectedSha256 = digest,
                            MediaCheckpointType = type,
                            LicenseEvidence = licenseEvidence
                        };
                        ModelDownloadClient.PinRequestToRevision(download, resolved.Revision);
                        await ModelDownloadClient.Current.StartDownloadAsync(download, CancellationToken.None);
                    });
                if (!queued) { _hfStatus.Text = StartItalian ? "Annullato. Nessun file è stato scaricato." : "Cancelled. Nothing was downloaded."; return; }
                _hfQueued[resolved.FileName] = type;
                _hfStatus.Text = (StartItalian ? "Accodato " : "Queued ") + resolved.FileName + " (" + MediaHubPresenter.FormatBytes(resolved.SizeBytes) + ", commit " + resolved.Revision[..8] + (StartItalian ? "). L'avanzamento è mostrato di seguito e in Download." : "). Progress is shown below and in Downloads.");
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                _hfStatus.Text = (StartItalian ? "Impossibile aggiungere il checkpoint: " : "Could not add the checkpoint: ") + CustomCheckpointPresenter.ExtractServerError(ex.Message);
            }
            finally { _hfButton.IsEnabled = true; }
        }

        private void RenderHuggingFaceRows(IReadOnlyList<ModelDownloadStatus> downloads)
        {
            _hfRows.Children.Clear();
            foreach (KeyValuePair<string, string> queued in _hfQueued.ToList())
            {
                ModelDownloadStatus? job = downloads.Where(d => string.Equals(d.FileName, queued.Key, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => d.CreatedUtc).FirstOrDefault();
                CustomCheckpointRow row = CustomCheckpointPresenter.Present(queued.Key, queued.Value, job);
                var item = new StackPanel { Spacing = 4 };
                AutomationProperties.SetAutomationId(item, "ModelHub_HfCheckpoint_Row_" + queued.Key);
                item.Children.Add(new TextBlock { Text = queued.Key + " · " + HuggingFaceCheckpointForm.TypeLabel(queued.Value), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                item.Children.Add(new TextBlock { Text = row.StatusText, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 });
                if (row.CanInstall)
                {
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    string name = queued.Key, type = queued.Value;
                    var auto = new Button { Content = StartItalian ? "Installa per uso automatico" : "Install for automatic use" };
                    AutomationProperties.SetName(auto, (StartItalian ? "Installa " : "Install ") + name + (StartItalian ? " per uso automatico" : " for automatic use"));
                    auto.Click += async (_, _) => await InstallCustomCheckpointAsync(name, type, pin: false);
                    var use = new Button { Content = StartItalian ? "Installa e usa questo modello" : "Install and use this model" };
                    AutomationProperties.SetName(use, (StartItalian ? "Installa " : "Install ") + name + (StartItalian ? " e usalo" : " and use it"));
                    use.Click += async (_, _) => await InstallCustomCheckpointAsync(name, type, pin: true);
                    buttons.Children.Add(auto);
                    buttons.Children.Add(use);
                    item.Children.Add(buttons);
                }
                else if (row.Failed)
                {
                    var dismiss = new Button { Content = StartItalian ? "Ignora" : "Dismiss" };
                    string name = queued.Key;
                    dismiss.Click += (_, _) => { _hfQueued.Remove(name); RenderHuggingFaceRows(_downloadJobs); };
                    item.Children.Add(dismiss);
                }
                _hfRows.Children.Add(item);
            }
        }

        private async Task InstallCustomCheckpointAsync(string fileName, string type, bool pin)
        {
            try
            {
                SetBusy(true, (StartItalian ? "Installazione di " : "Installing ") + fileName + "…");
                if (pin) await MediaCheckpointsClient.Current.ActivateAsync(type, fileName, CancellationToken.None);
                else await MediaCheckpointsClient.Current.InstallForAutomaticAsync(type, fileName, CancellationToken.None);
                _hfQueued.Remove(fileName);
                _status.Text = fileName + (pin ? (StartItalian ? " è installato e in uso per " : " is installed and in use for ") : (StartItalian ? " è installato per l'uso automatico per " : " is installed for automatic use for ")) + type + ".";
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                _status.Text = (StartItalian ? "Installazione non riuscita: " : "Install failed: ") + CustomCheckpointPresenter.ExtractServerError(ex.Message);
                SetBusy(false, _status.Text);
            }
        }
    }
}
