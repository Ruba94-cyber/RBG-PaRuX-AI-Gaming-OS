using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// The guided "Set up image generation / video generation / image editing" card of Create. It reads the server's media setup
    /// state, hides itself once everything is installed and verified, and keeps catalogue refresh separate from installation.
    /// </summary>
    public sealed class MediaSetupCard : StackPanel
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly string _type;
        private readonly string _label;
        private readonly DispatcherQueue _dispatcher;
        private readonly TextBlock _headline = new TextBlock { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly ProgressBar _progress = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
        private readonly Button _button = new Button();
        private readonly Button _refresh = new Button();
        private readonly TextBlock _discoveryFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private CancellationTokenSource? _pollCts;
        private CancellationTokenSource? _discoveryCts;
        private bool _changingSetup;
        private long _presentationVersion;
        private MediaSetupStatus? _status;

        public bool IsReady => _status?.Ready == true;
        public event Action<MediaSetupStatus>? StatusChanged;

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
            AutomationProperties.SetAutomationId(_progress, id + "_Progress");
            AutomationProperties.SetAutomationId(_button, id + "_Button");
            AutomationProperties.SetAutomationId(_refresh, id + "_RefreshCatalogue");
            AutomationProperties.SetAutomationId(_discoveryFeedback, id + "_DiscoveryFeedback");
            AutomationProperties.SetHelpText(_refresh, T("Checks public Hugging Face model listings without downloading a model.",
                "Controlla gli elenchi pubblici dei modelli su Hugging Face senza scaricare un modello."));
            _refresh.Content = T("Refresh model catalogue", "Aggiorna catalogo modelli");
            _refresh.Visibility = Visibility.Collapsed;
            _refresh.Click += async (_, _) => await RefreshCatalogueAsync();
            _button.Click += async (_, _) => await ButtonClickedAsync();
            Children.Add(_headline);
            Children.Add(_detail);
            Children.Add(_progress);
            Children.Add(_button);
            Children.Add(_refresh);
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
            _pollCts?.Cancel();
            _pollCts = null;
            _discoveryCts?.Cancel();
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
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!CanApplyPoll(ct, version)) return;
                        Visibility = Visibility.Visible;
                        _headline.Text = T("The ", "Lo stato di configurazione di ") + _label + T(" setup status is unavailable", " non è disponibile");
                        _detail.Text = ex.Message;
                        _status = null;
                        _button.IsEnabled = false;
                        _refresh.IsEnabled = false;
                    });
                    try { await Task.Delay(5000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }
        }

        private bool CanApplyPoll(CancellationToken ct, long version) =>
            !ct.IsCancellationRequested && _discoveryCts is null && !_changingSetup
            && version == Interlocked.Read(ref _presentationVersion);

        private void Apply(MediaSetupStatus status)
        {
            _status = status;
            MediaSetupCardModel card = MediaSetupPresenter.Present(status, _label, PaRuX.Services.UiText.IsItalian);
            Visibility = card.Visible ? Visibility.Visible : Visibility.Collapsed;
            _headline.Text = card.Headline;
            _detail.Text = card.Detail;
            if (status.CheckpointOfferName is { } name)
            {
                _detail.Text += Environment.NewLine + (status.CheckpointOfferSource == "discovered"
                    ? T("Discovered checkpoint: ", "Checkpoint rilevato: ")
                    : T("Bundled catalogue fallback: ", "Alternativa del catalogo integrato: ")) + name;
            }
            if (MediaSetupPresenter.CanRefreshCatalogue(_type, status))
                _detail.Text += Environment.NewLine + MediaSetupPresenter.DiscoveryCatalogueNote(status, PaRuX.Services.UiText.IsItalian);
            _button.Content = card.ButtonLabel;
            _button.IsEnabled = card.ButtonEnabled && _discoveryCts is null && !_changingSetup;
            bool canRefresh = MediaSetupPresenter.CanRefreshCatalogue(_type, status);
            _refresh.Visibility = canRefresh ? Visibility.Visible : Visibility.Collapsed;
            _refresh.IsEnabled = canRefresh && _discoveryCts is null && !_changingSetup;
            _progress.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            _progress.IsIndeterminate = card.Indeterminate;
            if (!card.Indeterminate) _progress.Value = card.Progress;
            StatusChanged?.Invoke(status);
        }

        private async Task RefreshCatalogueAsync()
        {
            if (_status is null || _discoveryCts is not null || _changingSetup
                || !MediaSetupPresenter.CanRefreshCatalogue(_type, _status)) return;

            var cts = _discoveryCts = new CancellationTokenSource();
            Interlocked.Increment(ref _presentationVersion);
            _button.IsEnabled = _refresh.IsEnabled = false;
            _discoveryFeedback.Text = T("Checking public Hugging Face listings. No models are being downloaded.",
                "Controllo degli elenchi pubblici di Hugging Face. Nessun modello verrà scaricato.");
            MediaSetupStatus? refreshed = null;
            try
            {
                var result = await MediaCheckpointsClient.Current.RefreshDiscoveryAsync(cts.Token);
                refreshed = await MediaSetupClient.Current.GetGuidedAsync(_type, cts.Token);
                if (cts.IsCancellationRequested) return;
                _discoveryFeedback.Text = MediaSetupPresenter.DiscoveryRefreshFeedback(result.Outcome, PaRuX.Services.UiText.IsItalian);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!cts.IsCancellationRequested)
                {
                    _status = null; // No assumptions about a result that may have reached Core.
                    _discoveryFeedback.Text = T("Catalogue refresh could not be confirmed. Waiting for the current setup offer.",
                        "Aggiornamento del catalogo non confermato. Attendo la proposta di configurazione attuale.");
                }
            }
            finally
            {
                _discoveryCts = null;
                Interlocked.Increment(ref _presentationVersion);
                if (!cts.IsCancellationRequested && refreshed is not null) Apply(refreshed);
                cts.Dispose();
            }
        }

        private async Task ButtonClickedAsync()
        {
            MediaSetupStatus? shown = _status;
            if (shown is null || _discoveryCts is not null || _changingSetup) return;
            _changingSetup = true;
            long version = Interlocked.Increment(ref _presentationVersion);
            _button.IsEnabled = _refresh.IsEnabled = false;
            MediaSetupStatus? next = null;
            try
            {
                next = shown.State == "running"
                    ? await MediaSetupClient.Current.CancelAsync(_type, CancellationToken.None)
                    : await MediaSetupClient.Current.StartGuidedAsync(_type, shown.CheckpointOffer, CancellationToken.None, verifyOnly: shown.InventoryReady);
            }
            catch (Exception ex)
            {
                if (version == Interlocked.Read(ref _presentationVersion))
                    _discoveryFeedback.Text = T("The setup request failed: ", "La richiesta di configurazione non è riuscita: ") + ex.Message;
            }
            finally
            {
                bool stillCurrent = version == Interlocked.Read(ref _presentationVersion);
                _changingSetup = false;
                Interlocked.Increment(ref _presentationVersion);
                if (stillCurrent) Apply(next ?? shown);
            }
        }
    }
}
