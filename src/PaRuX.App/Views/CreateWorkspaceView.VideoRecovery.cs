using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class CreateWorkspaceView
{
    private readonly StackPanel _videoJobReviewPanel = new() { Visibility = Visibility.Collapsed, Spacing = 4 };
    private readonly Button _videoJobReviewButton = new();
    private readonly Button _videoJobStopButton = new() { Visibility = Visibility.Collapsed };
    private readonly Button _videoJobSaveButton = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _videoJobReviewText = new() { TextWrapping = TextWrapping.Wrap };
    private CreateVideoJobReview? _interruptedVideoJob;
    private CancellationTokenSource? _videoJobReviewRead;

    private UIElement BuildInterruptedVideoReview()
    {
        _videoJobReviewButton.Content = new TextBlock { Text = T("Check interrupted video job", "Controlla il job video interrotto"),
            TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_videoJobReviewButton, "Create_Video_CheckInterruptedJob");
        AutomationProperties.SetHelpText(_videoJobReviewButton, T("Check only the last accepted job. Nothing will start or be saved.",
            "Controlla solo l’ultimo job accettato. Non avvia nulla e non salva file."));
        AutomationProperties.SetLiveSetting(_videoJobReviewText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _videoJobReviewButton.Click += async (_, _) => await CheckInterruptedVideoAsync();
        _videoJobStopButton.Content = new TextBlock { Text = T("Stop this video job", "Ferma questo job video"), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_videoJobStopButton, "Create_Video_StopInterruptedJob");
        AutomationProperties.SetHelpText(_videoJobStopButton, T("Request cancellation of this exact original video. It does not start another job.",
            "Richiedi l’annullamento di questo esatto video originale. Non avvia un altro job."));
        _videoJobStopButton.Click += async (_, _) => await StopInterruptedVideoAsync();
        _videoJobReviewPanel.Children.Add(_videoJobReviewButton);
        _videoJobReviewPanel.Children.Add(_videoJobStopButton);
        _videoJobSaveButton.Content = new TextBlock { Text = T("Save completed video", "Salva il video completato"), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_videoJobSaveButton, "Create_Video_SaveInterruptedResult");
        AutomationProperties.SetHelpText(_videoJobSaveButton, T("Save only the exact existing finished video to your local PaRuX videos folder.",
            "Salva solo il video completato originale nella cartella locale dei video PaRuX."));
        _videoJobSaveButton.Click += async (_, _) => await SaveInterruptedVideoAsync();
        _videoJobReviewPanel.Children.Add(_videoJobSaveButton);
        _videoJobReviewPanel.Children.Add(_videoJobReviewText);
        return _videoJobReviewPanel;
    }

    private bool OwnsInterruptedVideoVisit(long visit) => _createLoaded && Visibility == Visibility.Visible
        && _selectedMode == "Video" && _videoInputVisit == visit && !GamingManager.Current.IsActive;

    private void ClearInterruptedVideoReview()
    {
        _interruptedVideoJob = null;
        var pending = _videoJobReviewRead;
        _videoJobReviewRead = null;
        try { pending?.Cancel(); }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        _videoJobReviewText.Text = string.Empty;
        _videoJobStopButton.Visibility = Visibility.Collapsed;
        _videoJobSaveButton.Visibility = Visibility.Collapsed;
        _videoJobReviewPanel.Visibility = Visibility.Collapsed;
    }

    private void OfferInterruptedVideoReview(CreateVideoJobReview review, long visit)
    {
        if (!OwnsInterruptedVideoVisit(visit)) return;
        _interruptedVideoJob = review;
        _videoJobStopButton.Visibility = Visibility.Collapsed;
        _videoJobSaveButton.Visibility = Visibility.Collapsed;
        _videoJobReviewText.Text = T("This job was accepted. Check its state before starting another video.",
            "Il job è stato accettato. Controlla il suo stato prima di avviare un altro video.");
        _videoJobReviewButton.IsEnabled = true;
        _videoJobReviewPanel.Visibility = Visibility.Visible;
    }

    private async Task CheckInterruptedVideoAsync()
    {
        if (_interruptedVideoJob is not { } review || _videoJobReviewRead is not null || _operations.IsBusy) return;
        long visit = _videoInputVisit;
        if (!OwnsInterruptedVideoVisit(visit)) return;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        _videoJobReviewRead = lifetime;
        _videoJobReviewButton.IsEnabled = false;
        _videoJobStopButton.Visibility = Visibility.Collapsed;
        _videoJobSaveButton.Visibility = Visibility.Collapsed;
        bool OwnsReview() => OwnsInterruptedVideoVisit(visit) && !_operations.IsBusy
            && ReferenceEquals(_interruptedVideoJob, review) && ReferenceEquals(_videoJobReviewRead, lifetime);
        _videoJobReviewText.Text = T("Checking the original local job…", "Controllo del job locale originale…");
        CreateVideoJobReview.StatusResponse? observed = null;
        try
        {
            observed = await review.ReadStatusAsync(OwnsReview, PaRuXServerController.TryReadReviewedCoreIdentity,
                MediaJobClient.ReadReviewedVideoJobAsync, lifetime.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException
            or IOException or InvalidOperationException or LocalAiException or UnauthorizedAccessException) { }
        finally
        {
            if (OwnsReview())
            {
                string? status = observed?.Status;
                _videoJobReviewText.Text = status switch
                {
                    "queued" => T("Original video job: queued.", "Job video originale: in coda."),
                    "running" => T("Original video job: running.", "Job video originale: in esecuzione."),
                    "cancelling" => T("Original video job: cancellation still pending.", "Job video originale: annullamento ancora in corso."),
                    "completed" => T("Core reports completion. This check did not retrieve or save the video.", "Il Core segnala il completamento. Questo controllo non ha recuperato né salvato il video."),
                    "failed" => T("Original video job: failed.", "Job video originale: non riuscito."),
                    "cancelled" => T("Original video job: Core confirmed cancellation.", "Job video originale: il Core ha confermato l’annullamento."),
                    _ => T("The original job could not be confirmed on the same local Core. No new job was started.", "Non è stato possibile confermare il job originale sullo stesso Core locale. Nessun nuovo job è stato avviato.")
                };
                _videoJobReviewButton.IsEnabled = true;
                _videoJobStopButton.Visibility = !review.StopAttempted && CreateVideoJobReview.IsStoppable(status)
                    ? Visibility.Visible : Visibility.Collapsed;
                _videoJobSaveButton.Visibility = !review.ResultSaveUnavailable
                    && observed is { Status: "completed", MobileContentAvailability: "inline" }
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            if (ReferenceEquals(_videoJobReviewRead, lifetime)) _videoJobReviewRead = null;
        }
    }

    private async Task SaveInterruptedVideoAsync()
    {
        if (_videoJobSaveButton.Visibility != Visibility.Visible || _interruptedVideoJob is not { } review
            || review.ResultSaveUnavailable || _videoJobReviewRead is not null || _operations.IsBusy) return;
        long visit = _videoInputVisit;
        long resultVersion = _resultVersion;
        if (!OwnsInterruptedVideoVisit(visit)) return;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _videoJobReviewRead = lifetime;
        _videoJobReviewButton.IsEnabled = false;
        _videoJobSaveButton.Visibility = Visibility.Collapsed;
        bool OwnsSave() => OwnsInterruptedVideoVisit(visit) && !LocalAiController.Current.IsGameActive() && !_operations.IsBusy
            && _resultVersion == resultVersion && ReferenceEquals(_interruptedVideoJob, review)
            && ReferenceEquals(_videoJobReviewRead, lifetime);
        _videoJobReviewText.Text = T("Saving the original completed video locally…", "Salvataggio locale del video originale completato…");
        string? path = null;
        try { path = await CreateVideoResultSaver.SaveAsync(review, OwnsSave, lifetime.Token); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException
            or IOException or InvalidOperationException or LocalAiException or UnauthorizedAccessException or NotSupportedException) { }
        finally
        {
            if (ReferenceEquals(_videoJobReviewRead, lifetime))
            {
                bool repaint = OwnsSave();
                _videoJobReviewRead = null;
                if (OwnsInterruptedVideoVisit(visit) && ReferenceEquals(_interruptedVideoJob, review))
                    _videoJobReviewButton.IsEnabled = true;
                if (repaint && path is not null)
                {
                    _lastOutput.Text = T("Output: ", "Output: ") + path;
                    ShowResult(path);
                    SetProvenance(new MediaProvenanceRecord { EngineFamily = "Local Media Engine",
                        Model = T("Not recorded", "Non registrato"), IsLocal = true });
                    _videoJobReviewText.Text = T("Saved the original video locally. No new job was started.",
                        "Video originale salvato in locale. Non è stato avviato un altro job.");
                }
                else if (repaint)
                {
                    _videoJobReviewText.Text = review.ResultSaveSpent
                        ? T("Saving the original video was not confirmed. To avoid a duplicate, this save cannot be repeated. No new job was started.",
                            "Il salvataggio del video originale non è stato confermato. Per evitare duplicati, non può essere ripetuto. Nessun nuovo job è stato avviato.")
                        : T("The video could not be retrieved before any local save. Check the original job again to retry saving.",
                            "Non è stato possibile recuperare il video prima del salvataggio locale. Controlla di nuovo il job originale per riprovare.");
                }
            }
        }
    }

    private async Task StopInterruptedVideoAsync()
    {
        if (_videoJobStopButton.Visibility != Visibility.Visible || _interruptedVideoJob is not { } review
            || review.StopAttempted || _videoJobReviewRead is not null || _operations.IsBusy) return;
        long visit = _videoInputVisit;
        if (!OwnsInterruptedVideoVisit(visit)) return;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _videoJobReviewRead = lifetime;
        _videoJobReviewButton.IsEnabled = false;
        _videoJobStopButton.Visibility = Visibility.Collapsed;
        _videoJobSaveButton.Visibility = Visibility.Collapsed;
        bool OwnsReview() => OwnsInterruptedVideoVisit(visit) && !_operations.IsBusy
            && ReferenceEquals(_interruptedVideoJob, review) && ReferenceEquals(_videoJobReviewRead, lifetime);
        _videoJobReviewText.Text = T("Rechecking the original video before requesting cancellation…",
            "Verifica del video originale prima di richiedere l’annullamento…");
        var result = CreateVideoJobReview.StopResult.NotSent;
        try
        {
            result = await review.StopAsync(OwnsReview, PaRuXServerController.TryReadReviewedCoreIdentity,
                MediaJobClient.ReadReviewedVideoJobAsync, MediaJobClient.StopReviewedVideoJobAsync, lifetime.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException
            or IOException or InvalidOperationException or LocalAiException or UnauthorizedAccessException)
        {
            if (review.StopAttempted) result = CreateVideoJobReview.StopResult.Unconfirmed;
        }
        finally
        {
            if (OwnsReview())
            {
                _videoJobReviewText.Text = result switch
                {
                    CreateVideoJobReview.StopResult.Requested => T("Cancellation was requested. Check this job to confirm whether it stopped.",
                        "Annullamento richiesto. Controlla questo job per verificare se si è fermato."),
                    CreateVideoJobReview.StopResult.NotSent => T("No cancellation request was sent. Check the original job's current state.",
                        "Non è stata inviata alcuna richiesta di annullamento. Controlla lo stato attuale del job originale."),
                    _ => T("The cancellation request could not be confirmed. Check the original job before assuming it stopped.",
                        "Non è stato possibile confermare la richiesta di annullamento. Controlla il job originale prima di considerarlo fermo.")
                };
                _videoJobReviewButton.IsEnabled = true;
            }
            if (ReferenceEquals(_videoJobReviewRead, lifetime)) _videoJobReviewRead = null;
        }
    }

}
