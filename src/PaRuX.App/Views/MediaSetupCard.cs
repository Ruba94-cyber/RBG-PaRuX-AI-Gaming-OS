using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    /// <summary>
    /// The guided "Set up image generation / video generation / image editing" card of Create. It reads the server's media setup
    /// state, hides itself once everything is installed and verified, and keeps catalogue refresh separate from installation.
    /// </summary>
    public sealed partial class MediaSetupCard : StackPanel
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly string _type;
        private readonly string _label;
        private readonly DispatcherQueue _dispatcher;
        private readonly TextBlock _headline = new TextBlock { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly TextBlock _checkpointReview = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed
        };
        private readonly ProgressBar _progress = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
        private readonly Button _button = new Button();
        private readonly Button _refresh = new Button();
        private readonly Button _verifyMusicCheckpoint = new Button { Visibility = Visibility.Collapsed };
        private readonly Button _speechFileChecks = new Button { Visibility = Visibility.Collapsed };
        private readonly Button _locateDepthPack = new Button { Visibility = Visibility.Collapsed };
        private readonly TextBlock _discoveryFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private CancellationTokenSource? _pollCts;
        private CancellationTokenSource? _discoveryCts;
        private CancellationTokenSource? _locateDepthPackCts;
        private CancellationTokenSource? _setupChange;
        private sealed record PendingCheckpointApproval(MediaSetupPresenter.CheckpointApproval Offer, Action Retire);
        private PendingCheckpointApproval? _checkpointApproval;
        private bool ChangingSetup => _setupChange is not null;
        private bool _setupOutcomeUnconfirmed;
        private long _presentationVersion;
        private MediaSetupStatus? _status;
        private MediaSetupStatus? _renderedSpeechPackages;

        public bool IsReady => _status?.Ready == true;
        public event Action<MediaSetupStatus?>? StatusChanged;

        // Capture only the current visible setup projection. The reviewed
        // Compose route rechecks the same opaque receipt against its Core.
        internal Guid? CaptureCurrentMusicReview() =>
            _type == "music" && _pollCts is { IsCancellationRequested: false } && IsLoaded
            && !ChangingSetup && !_setupOutcomeUnconfirmed && _status is { Ready: true } status
            && status.LocalMusicCheckpointReviewId is { } id && id != Guid.Empty ? id : null;


        public MediaSetupCard(string type, string label, DispatcherQueue dispatcher)
        {
            _type = type;
            _label = label;
            _dispatcher = dispatcher;
            Spacing = 8;
            Padding = new Thickness(16);
            Visibility = Visibility.Collapsed;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(8);
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
            string id = "Create_Setup_" + type;
            AutomationProperties.SetAutomationId(this, id + "_Card");
            AutomationProperties.SetAutomationId(_headline, id + "_Headline");
            AutomationProperties.SetAutomationId(_detail, id + "_Detail");
            AutomationProperties.SetAutomationId(_checkpointReview, id + "_CheckpointReview");
            AutomationProperties.SetAutomationId(_progress, id + "_Progress");
            AutomationProperties.SetAutomationId(_button, id + "_Button");
            AutomationProperties.SetAutomationId(_refresh, id + "_RefreshCatalogue");
            AutomationProperties.SetAutomationId(_verifyMusicCheckpoint, id + "_VerifyMusicCheckpoint");
            AutomationProperties.SetAutomationId(_speechFileChecks, id + "_OpenSpeechFileChecks");
            AutomationProperties.SetAutomationId(_locateDepthPack,
                id + (type == "cutout" ? "_LocateLocalCutoutModel" : "_LocateDepthPack"));
            AutomationProperties.SetAutomationId(_discoveryFeedback, id + "_DiscoveryFeedback");
            AutomationProperties.SetHelpText(_refresh, T("Checks public Hugging Face model listings without downloading a model.",
                "Controlla gli elenchi pubblici dei modelli su Hugging Face senza scaricare un modello."));
            _refresh.Content = T("Refresh model catalogue", "Aggiorna catalogo modelli");
            _refresh.Visibility = Visibility.Collapsed;
            _refresh.Click += async (_, _) => await RefreshCatalogueAsync();
            if (type == "cutout")
            {
                _locateDepthPack.Content = T("Locate exact local background-removal model", "Individua il modello locale esatto per rimuovere lo sfondo");
                AutomationProperties.SetHelpText(_locateDepthPack, MediaSetupPresenter.LocalCutoutModelInstructions(UiText.IsItalian));
                _locateDepthPack.Click += async (_, _) => await LocateLocalCutoutModelAsync();
            }
            else
            {
                _locateDepthPack.Content = T("Locate existing depth model", "Trova un modello di profondità esistente");
                AutomationProperties.SetHelpText(_locateDepthPack, MediaSetupPresenter.LocalDepthPackInstructions(UiText.IsItalian));
                _locateDepthPack.Click += async (_, _) => await LocateDepthPackAsync();
            }
            _button.Click += async (_, _) => await ButtonClickedAsync();
            _speechFileChecks.Click += (_, _) => OpenSpeechFileChecks();
            _verifyMusicCheckpoint.Content = T("Verify local music checkpoint", "Verifica checkpoint musica locale");
            _verifyMusicCheckpoint.Click += async (_, _) => await ButtonClickedAsync(verifyMusicCheckpoint: true);
            Children.Add(_headline);
            Children.Add(_detail);
            Children.Add(_checkpointReview);
            Children.Add(_progress);
            Children.Add(_button);
            Children.Add(_refresh);
            Children.Add(_locateDepthPack);
            Children.Add(_verifyMusicCheckpoint);
            Children.Add(_speechFileChecks);
            Children.Add(_discoveryFeedback);
        }

        public void StartPolling()
        {
            StopPolling();
            var cts = _pollCts = new CancellationTokenSource();
            _ = PollAsync(cts.Token);
        }

        public void StopPolling()
        {
            Interlocked.Increment(ref _presentationVersion);
            _setupChange = null;
            var pending = _checkpointApproval;
            _checkpointApproval = null;
            var poll = _pollCts;
            // Detach old operations before cancelling their shared parent.
            // A folder picker or transport can finish long after the next visit starts.
            _pollCts = _discoveryCts = _locateDepthPackCts = null;
            _status = null;
            ClearSpeechFileChecks();
            pending?.Retire();
            _setupOutcomeUnconfirmed = false;
            poll?.Cancel();
            _locateDepthPack.IsEnabled = false;
            _verifyMusicCheckpoint.IsEnabled = false;
            _button.IsEnabled = false;
            _refresh.IsEnabled = false;
            _checkpointReview.Text = string.Empty;
            _checkpointReview.Visibility = Visibility.Collapsed;
            _progress.Visibility = Visibility.Collapsed;
            _discoveryFeedback.Text = string.Empty;
        }

        private async Task PollAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                long version = Interlocked.Read(ref _presentationVersion);
                try
                {
                    MediaSetupStatus status = await MediaSetupClient.Current.GetGuidedAsync(_type, ct).ConfigureAwait(false);
                    _dispatcher.TryEnqueue(() => { if (CanApplyPoll(ct, version)) Apply(status); });
                    await Task.Delay(status.State == "running" ? 1500 : 5000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    // A request timeout is not cancellation of this workspace visit.
                    _dispatcher.TryEnqueue(() => ApplyPollUnavailable(ct, version));
                    try { await Task.Delay(5000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                }
            }
        }

        private void ApplyPollUnavailable(CancellationToken ct, long version)
        {
            if (!CanApplyPoll(ct, version)) return;
            _status = null;
            ClearSpeechFileChecks();
            _checkpointApproval?.Retire();
            Visibility = Visibility.Visible;
            _headline.Text = T("Media setup status is unavailable", "Stato della configurazione multimediale non disponibile");
            _detail.Text = T("Waiting for the next status check. This check does not start or retry setup.",
                "In attesa del prossimo controllo. Il controllo non avvia né ripete la configurazione.");
            _checkpointReview.Text = string.Empty;
            _checkpointReview.Visibility = Visibility.Collapsed;
            _progress.Visibility = Visibility.Collapsed;
            _button.IsEnabled = false;
            _button.Visibility = Visibility.Collapsed;
            _refresh.IsEnabled = false;
            _refresh.Visibility = Visibility.Collapsed;
            _verifyMusicCheckpoint.Visibility = Visibility.Collapsed;
            _verifyMusicCheckpoint.IsEnabled = false;
            _locateDepthPack.Visibility = Visibility.Collapsed;
            _locateDepthPack.IsEnabled = false;
            StatusChanged?.Invoke(null);
        }

        private bool CanApplyPoll(CancellationToken ct, long version) =>
            !ct.IsCancellationRequested && _discoveryCts is null && _locateDepthPackCts is null && !ChangingSetup
            && version == Interlocked.Read(ref _presentationVersion);

        private void Apply(MediaSetupStatus status)
        {
            if (_setupOutcomeUnconfirmed)
            {
                _setupOutcomeUnconfirmed = false;
                _discoveryFeedback.Text = string.Empty;
            }
            _status = status;
            if (_checkpointApproval is { } pending && !pending.Offer.Matches(_type, status))
            {
                pending.Retire();
                _discoveryFeedback.Text = T("The setup offer changed. Review the current offer before continuing.",
                    "La proposta di configurazione è cambiata. Controlla la proposta attuale prima di continuare.");
            }
            var speechFiles = MediaSetupPresenter.PresentSpeechFileChecks(_type, status, UiText.IsItalian);
            MediaSetupCardModel card = speechFiles ?? MediaSetupPresenter.Present(status, _label, PaRuX.Services.UiText.IsItalian);
            Visibility = card.Visible ? Visibility.Visible : Visibility.Collapsed;
            _headline.Text = card.Headline;
            _detail.Text = card.Detail;
            var reviewState = MediaSetupPresenter.ReadCheckpointReview(_type, status, out var review);
            _checkpointReview.Visibility = review is null ? Visibility.Collapsed : Visibility.Visible;
            _checkpointReview.Text = review is null ? string.Empty : MediaSetupPresenter.CheckpointReviewNote(review, UiText.IsItalian);
            if (reviewState == MediaSetupPresenter.CheckpointReviewState.Unconfirmed)
                _detail.Text += Environment.NewLine + T(
                    "Exact checkpoint details are not confirmed. Refresh the offer or check that Create and Core are up to date.",
                    "I dati esatti del checkpoint non sono confermati. Aggiorna la proposta o verifica che Create e Core siano aggiornati.");
            if (MediaSetupPresenter.CanRefreshCatalogue(_type, status))
                _detail.Text += Environment.NewLine + MediaSetupPresenter.DiscoveryCatalogueNote(status, PaRuX.Services.UiText.IsItalian);
            _button.Content = reviewState == MediaSetupPresenter.CheckpointReviewState.Confirmed
                ? status.State == "cancelled"
                    ? T("Resume with this checkpoint", "Riprendi con questo checkpoint")
                    : T("Set up with this checkpoint", "Configura con questo checkpoint")
                : card.ButtonLabel;
            bool canAct = _checkpointApproval is null && _discoveryCts is null && _locateDepthPackCts is null && !ChangingSetup;
            _button.Visibility = speechFiles is null ? Visibility.Visible : Visibility.Collapsed;
            _button.IsEnabled = speechFiles is null && card.ButtonEnabled && canAct
                && reviewState != MediaSetupPresenter.CheckpointReviewState.Unconfirmed;
            ClearSpeechFileChecks();
            if (speechFiles is not null)
            {
                _renderedSpeechPackages = status;
                _speechFileChecks.Content = speechFiles.ButtonLabel;
                _speechFileChecks.Visibility = Visibility.Visible;
                _speechFileChecks.IsEnabled = canAct;
            }
            bool canRefresh = MediaSetupPresenter.CanRefreshCatalogue(_type, status);
            _refresh.Visibility = canRefresh ? Visibility.Visible : Visibility.Collapsed;
            _refresh.IsEnabled = canRefresh && canAct;
            bool canLocate = _type == "cutout" ? MediaSetupPresenter.CanLocateLocalCutoutModel(_type, status)
                : MediaSetupPresenter.CanLocateLocalDepthPack(_type, status);
            _locateDepthPack.Visibility = canLocate ? Visibility.Visible : Visibility.Collapsed;
            _locateDepthPack.IsEnabled = canLocate && canAct && !GamingManager.Current.IsActive;
            if (canLocate)
                _detail.Text += Environment.NewLine + (_type == "cutout"
                    ? MediaSetupPresenter.LocalCutoutModelInstructions(UiText.IsItalian)
                    : MediaSetupPresenter.LocalDepthPackInstructions(UiText.IsItalian));
            bool canVerifyMusic = MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime(_type, status);
            _verifyMusicCheckpoint.Visibility = canVerifyMusic ? Visibility.Visible : Visibility.Collapsed;
            _verifyMusicCheckpoint.IsEnabled = canVerifyMusic && canAct && !GamingManager.Current.IsActive;
            if (MediaSetupPresenter.LocalMusicCheckpointNote(_type, status, UiText.IsItalian) is { } note)
                _detail.Text += Environment.NewLine + note;
            _progress.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            _progress.IsIndeterminate = card.Indeterminate;
            if (!card.Indeterminate) _progress.Value = card.Progress;
            StatusChanged?.Invoke(status);
        }

        private void ClearSpeechFileChecks()
        {
            _renderedSpeechPackages = null;
            _speechFileChecks.Visibility = Visibility.Collapsed;
            _speechFileChecks.IsEnabled = false;
        }

        private void OpenSpeechFileChecks()
        {
            if (_renderedSpeechPackages is not { } exact || !ReferenceEquals(exact, _status)
                || _pollCts is not { IsCancellationRequested: false } || !IsLoaded || XamlRoot is null
                || !_speechFileChecks.IsLoaded || !_speechFileChecks.IsEnabled
                || _speechFileChecks.Visibility != Visibility.Visible || ChangingSetup || _setupOutcomeUnconfirmed
                || _checkpointApproval is not null || _discoveryCts is not null || _locateDepthPackCts is not null
                || MediaSetupPresenter.PresentSpeechFileChecks(_type, exact) is null)
                return;
            int visited = 0;
            for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
                if (++visited > 64 || node is UIElement { Visibility: not Visibility.Visible }) return;

            // Focus only the existing Settings section. Its explicit Verify
            // action owns file selection and checking, not the setup card.
            App.MainWin?.ShowSpeechAudioSettings(ModelDiscoverPolicy.SpeechDestination.TranscriptionFiles);
        }

        private async Task RefreshCatalogueAsync()
        {
            if (_status is null || _pollCts is not { IsCancellationRequested: false } lifetime
                || _checkpointApproval is not null || _discoveryCts is not null || _locateDepthPackCts is not null || ChangingSetup
                || !MediaSetupPresenter.CanRefreshCatalogue(_type, _status)) return;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _discoveryCts = cts;
            long version = Interlocked.Increment(ref _presentationVersion);
            bool OwnsRefresh() => ReferenceEquals(_discoveryCts, cts) && ReferenceEquals(_pollCts, lifetime)
                && !cts.IsCancellationRequested && version == Interlocked.Read(ref _presentationVersion);
            _button.IsEnabled = _refresh.IsEnabled = _locateDepthPack.IsEnabled = _verifyMusicCheckpoint.IsEnabled = false;
            _discoveryFeedback.Text = T("Checking public Hugging Face listings. No models are being downloaded.",
                "Controllo degli elenchi pubblici di Hugging Face. Nessun modello verrà scaricato.");
            MediaSetupStatus? refreshed = null;
            try
            {
                var result = await MediaCheckpointsClient.Current.RefreshDiscoveryAsync(cts.Token);
                if (!OwnsRefresh()) return;
                refreshed = await MediaSetupClient.Current.GetGuidedAsync(_type, cts.Token);
                if (!OwnsRefresh()) return;
                _discoveryFeedback.Text = MediaSetupPresenter.DiscoveryRefreshFeedback(result.Outcome, PaRuX.Services.UiText.IsItalian);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception)
            {
                if (OwnsRefresh())
                {
                    _status = null; // No assumptions about a result that may have reached Core.
                    _discoveryFeedback.Text = T("Catalogue refresh could not be confirmed. Waiting for the current setup offer.",
                        "Aggiornamento del catalogo non confermato. Attendo la proposta di configurazione attuale.");
                }
            }
            finally
            {
                if (OwnsRefresh())
                {
                    _discoveryCts = null;
                    Interlocked.Increment(ref _presentationVersion);
                    if (refreshed is not null) Apply(refreshed);
                }
            }
        }

        private async Task LocateDepthPackAsync()
        {
            var gaming = GamingManager.Current;
            if (gaming.IsActive || App.MainWin is not { } mainWindow
                || _pollCts is not { IsCancellationRequested: false } lifetime || _status is not { } shown
                || _checkpointApproval is not null || _discoveryCts is not null || _locateDepthPackCts is not null || ChangingSetup
                || !MediaSetupPresenter.CanLocateLocalDepthPack(_type, shown)) return;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _locateDepthPackCts = cts;
            long version = Interlocked.Increment(ref _presentationVersion);
            _button.IsEnabled = _refresh.IsEnabled = _locateDepthPack.IsEnabled = _verifyMusicCheckpoint.IsEnabled = false;
            _discoveryFeedback.Text = string.Empty;
            MediaSetupStatus? latest = shown;
            bool copied = false;
            EventHandler stopForGaming = (_, _) =>
            {
                if (gaming.IsActive)
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
            };
            gaming.StateChanged += stopForGaming;
            try
            {
                if (!IsCurrent()) return;
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(mainWindow));
                Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
                if (folder is null || !IsCurrent()) return;

                // The picker can outlive the displayed status. Ask Core for the current gate
                // without passing it the selected path or invoking a setup action.
                latest = null;
                latest = await MediaSetupClient.Current.GetGuidedAsync(_type, cts.Token);
                if (!IsCurrent()) return;
                if (!MediaSetupPresenter.CanLocateLocalDepthPack(_type, latest))
                {
                    _discoveryFeedback.Text = T("Setup changed while the folder picker was open. No files were imported.",
                        "La configurazione è cambiata mentre era aperta la selezione della cartella. Nessun file è stato importato.");
                    return;
                }

                _discoveryFeedback.Text = T("Checking and copying the existing files locally…",
                    "Verifica e copia locale dei file esistenti…");
                string sourceDirectory = folder.Path;
                await Task.Run(() => LocalDepthPackStorage.ImportAsync(sourceDirectory, cts.Token), cts.Token);
                copied = true;
                if (!IsCurrent()) return;

                latest = null;
                latest = await MediaSetupClient.Current.GetGuidedAsync(_type, cts.Token);
                if (IsCurrent())
                    _discoveryFeedback.Text = MediaSetupPresenter.LocalDepthPackImportFeedback(copied, statusAvailable: true, italian: UiText.IsItalian);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception)
            {
                if (IsCurrent())
                    _discoveryFeedback.Text = MediaSetupPresenter.LocalDepthPackImportFeedback(copied, statusAvailable: false, italian: UiText.IsItalian);
            }
            finally
            {
                gaming.StateChanged -= stopForGaming;
                if (IsSameView())
                {
                    _locateDepthPackCts = null;
                    Interlocked.Increment(ref _presentationVersion);
                    if (cts.IsCancellationRequested || gaming.IsActive)
                    {
                        _status = null; // Poll will replace any status captured before Gaming.
                        _discoveryFeedback.Text = T("Gaming Mode interrupted the import. Check the refreshed setup status.",
                            "La modalità Gaming ha interrotto l’importazione. Controlla lo stato aggiornato della configurazione.");
                    }
                    else if (latest is not null) Apply(latest);
                    else _status = null; // A current status poll will restore the actions.
                }
            }

            bool IsSameView() => ReferenceEquals(_locateDepthPackCts, cts)
                && !lifetime.IsCancellationRequested && ReferenceEquals(lifetime, _pollCts)
                && version == Interlocked.Read(ref _presentationVersion);
            bool IsCurrent() => IsSameView() && !cts.IsCancellationRequested && !gaming.IsActive;
        }

        private async Task ConfirmExactCheckpointAsync(MediaSetupPresenter.CheckpointApproval offer,
            CancellationTokenSource lifetime, Func<Func<bool>, CancellationToken, Task> dispatch)
        {
            var gaming = GamingManager.Current;
            if (gaming.IsActive || XamlRoot is not { } root || !IsLoaded) return;
            var ancestry = new List<DependencyObject>();
            for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (ancestry.Count == 64 || node is UIElement { Visibility: not Visibility.Visible }) return;
                ancestry.Add(node);
            }

            var details = new StackPanel { Spacing = 8, MaxWidth = 480 };
            details.Children.Add(new TextBlock
            {
                Text = T("Continuing can download this checkpoint and required setup components.",
                    "Continuando potresti scaricare questo checkpoint e i componenti necessari alla configurazione."),
                TextWrapping = TextWrapping.Wrap
            });
            details.Children.Add(new TextBlock
            {
                Text = MediaSetupPresenter.CheckpointReviewNote(offer.Review, UiText.IsItalian),
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            var dialog = new ContentDialog
            {
                Title = T("Set up with this exact checkpoint?", "Configurare con questo checkpoint esatto?"),
                XamlRoot = root, Content = new ScrollViewer { Content = details, MaxHeight = 420 },
                PrimaryButtonText = T("Continue setup", "Continua configurazione"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            using var approvalLifetime = new CancellationTokenSource();
            int retired = 0;
            void Retire()
            {
                if (Interlocked.Exchange(ref retired, 1) != 0) return;
                try { approvalLifetime.Cancel(); } catch (ObjectDisposedException) { }
                void Hide()
                {
                    try { dialog.Hide(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
                if (_dispatcher.HasThreadAccess) Hide();
                else _dispatcher.TryEnqueue(Hide);
            }
            var pending = new PendingCheckpointApproval(offer, Retire);
            bool Owns()
            {
                if (Volatile.Read(ref retired) != 0 || !ReferenceEquals(_checkpointApproval, pending)
                    || !ReferenceEquals(_pollCts, lifetime) || lifetime.IsCancellationRequested || !IsLoaded
                    || !ReferenceEquals(XamlRoot, root) || gaming.IsActive || !offer.Matches(_type, _status))
                    return false;
                DependencyObject? current = this;
                foreach (DependencyObject expected in ancestry)
                {
                    if (!ReferenceEquals(current, expected) || current is UIElement { Visibility: not Visibility.Visible })
                        return false;
                    current = VisualTreeHelper.GetParent(expected);
                }
                return current is null;
            }

            void OnUnloaded(object sender, RoutedEventArgs args) => Retire();
            void OnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
            var watches = new List<(UIElement Element, long Token)>();
            var unloadWatches = new List<FrameworkElement>();
            _checkpointApproval = pending;
            _button.IsEnabled = _refresh.IsEnabled = _locateDepthPack.IsEnabled = _verifyMusicCheckpoint.IsEnabled = false;
            gaming.StateChanged += OnGaming;
            try
            {
                foreach (DependencyObject node in ancestry)
                {
                    if (node is UIElement element)
                    {
                        long token = element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) =>
                        {
                            if (sender is UIElement { Visibility: not Visibility.Visible }) Retire();
                        });
                        watches.Add((element, token));
                    }
                    if (node is FrameworkElement framework)
                    {
                        framework.Unloaded += OnUnloaded;
                        unloadWatches.Add(framework);
                    }
                }
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    if (!Owns()) args.Cancel = true;
                };
                if (Owns() && await dialog.ShowAsync() == ContentDialogResult.Primary && Owns())
                    await dispatch(Owns, approvalLifetime.Token);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            finally
            {
                Interlocked.Exchange(ref retired, 1);
                gaming.StateChanged -= OnGaming;
                foreach (var (element, token) in watches) element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
                foreach (FrameworkElement framework in unloadWatches) framework.Unloaded -= OnUnloaded;
                if (ReferenceEquals(_checkpointApproval, pending)) _checkpointApproval = null;
                if (!lifetime.IsCancellationRequested && ReferenceEquals(lifetime, _pollCts) && _status is { } displayed)
                    Apply(displayed);
            }
        }

        private async Task ButtonClickedAsync(bool verifyMusicCheckpoint = false)
        {
            MediaSetupStatus? shown = _status;
            if (shown is null || shown.Ready || _pollCts is not { IsCancellationRequested: false } lifetime
                || _checkpointApproval is not null || _discoveryCts is not null || _locateDepthPackCts is not null || ChangingSetup) return;
            if (!(verifyMusicCheckpoint ? _verifyMusicCheckpoint : _button).IsEnabled) return;
            MediaSetupCheckpointReview? reviewed = null;
            if (!verifyMusicCheckpoint && (shown.State is "queued" or "waiting" or "blocked"
                || MediaSetupPresenter.ReadCheckpointReview(_type, shown, out reviewed) == MediaSetupPresenter.CheckpointReviewState.Unconfirmed))
            {
                Apply(shown);
                return;
            }
            if (verifyMusicCheckpoint && (GamingManager.Current.IsActive
                || !MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime(_type, shown))) return;

            if (reviewed is not null)
            {
                if (MediaSetupPresenter.CheckpointApproval.Capture(_type, shown) is { } approval)
                    await ConfirmExactCheckpointAsync(approval, lifetime,
                        (owns, approvalToken) => DispatchSetupAsync(_status!, lifetime, reviewed, verifyMusicCheckpoint: false,
                            ownsApproval: owns, approvalToken: approvalToken));
                return;
            }

            await DispatchSetupAsync(shown, lifetime, reviewed: null, verifyMusicCheckpoint: verifyMusicCheckpoint);
        }

        private async Task DispatchSetupAsync(MediaSetupStatus shown, CancellationTokenSource lifetime,
            MediaSetupCheckpointReview? reviewed, bool verifyMusicCheckpoint, Func<bool>? ownsApproval = null, CancellationToken approvalToken = default)
        {
            if (!ReferenceEquals(lifetime, _pollCts) || lifetime.IsCancellationRequested || ChangingSetup
                || _discoveryCts is not null || _locateDepthPackCts is not null || ownsApproval?.Invoke() == false)
                return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, approvalToken);
            _setupChange = request;
            long version = Interlocked.Increment(ref _presentationVersion);
            _button.IsEnabled = _refresh.IsEnabled = _locateDepthPack.IsEnabled = _verifyMusicCheckpoint.IsEnabled = false;
            MediaSetupStatus? next = null;
            try
            {
                next = shown.State == "running"
                    ? await MediaSetupClient.Current.CancelAsync(_type, request.Token)
                    : await MediaSetupClient.Current.StartGuidedAsync(_type, reviewed?.Offer, request.Token,
                        verifyOnly: verifyMusicCheckpoint || shown.InventoryReady);
            }
            catch (Exception)
            {
                // Transport failure does not prove that Core rejected the operation.
                // The normal poll reconciles it without retrying the command.
            }
            finally
            {
                if (ReferenceEquals(_setupChange, request))
                {
                    bool stillCurrent = version == Interlocked.Read(ref _presentationVersion)
                        && ReferenceEquals(lifetime, _pollCts) && !request.IsCancellationRequested;
                    _setupChange = null;
                    if (stillCurrent)
                    {
                        Interlocked.Increment(ref _presentationVersion);
                        if (next is not null)
                        {
                            if (_checkpointApproval is null) Apply(next);
                            else _status = next; // The review scope applies the returned status after retiring.
                        }
                        else
                        {
                            _status = null;
                            _setupOutcomeUnconfirmed = true;
                            _checkpointReview.Text = string.Empty;
                            _checkpointReview.Visibility = Visibility.Collapsed;
                            _progress.Visibility = Visibility.Collapsed;
                            _discoveryFeedback.Text = T(
                                "Setup request not confirmed. Core may already have accepted it. Wait for the current setup status before trying again.",
                                "Richiesta di configurazione non confermata. Core potrebbe averla già accettata. Attendi lo stato aggiornato prima di riprovare.");
                        }
                    }
                }
            }
        }
    }
}
