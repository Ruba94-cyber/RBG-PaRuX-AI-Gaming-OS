using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private Button? _simpleManualAdoption;
    private Button? _simplePairValidation;
    private bool _simpleAdoptionUnknown;
    private Button? _simpleStoredAdoptionObservation;
    private sealed record UnconfirmedSimpleAdoption(WorkflowQueueIdentity Core, ReviewedProofStoredObservationRequest Exact);
    private UnconfirmedSimpleAdoption? _unconfirmedSimpleAdoption;

    private Button BuildSimpleManualAdoptionButton()
    {
        var button = new Button
        {
            Content = T("Review Chat recommendation…", "Esamina la raccomandazione Chat…"),
            Visibility = Visibility.Collapsed,
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_Start_ReviewManualRecommendation");
        button.Click += async (_, _) => await ReviewSimpleManualAdoptionAsync(button);
        return _simpleManualAdoption = button;
    }

    private Button BuildSimplePairValidationButton()
    {
        var button = new Button
        {
            Content = T("Review Windows validation inputs…", "Esamina i dati per il collaudo Windows…"),
            Visibility = Visibility.Collapsed,
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_Start_ReviewWindowsPairValidation");
        button.Click += async (_, _) => await ReviewSimpleManualAdoptionAsync(button, validationOnly: true);
        return _simplePairValidation = button;
    }

    private Button BuildStoredAdoptionObservationButton()
    {
        var button = new Button
        {
            Content = T("Check saved recommendation state…", "Controlla lo stato salvato della raccomandazione…"),
            Visibility = Visibility.Collapsed, MinHeight = 40
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_Start_CheckStoredReviewedRecommendation");
        button.Click += async (_, _) => await CheckStoredAdoptionAsync(button);
        return _simpleStoredAdoptionObservation = button;
    }

    private async Task CheckStoredAdoptionAsync(Button source)
    {
        if (!_simpleAdoptionUnknown || _unconfirmedSimpleAdoption is not { } captured
            || _simpleEvaluationOperation is not null || _simpleTrendingOperation is not null
            || _recommendationTransitionInFlight || XamlRoot is not { } root
            || _simpleTrendingResult is not { } result || !OwnsSimpleEvaluation(source, root)) return;

        int view = _refreshGeneration;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        _simpleEvaluationOperation = operation;
        bool Owns() => ReferenceEquals(operation, _simpleEvaluationOperation) && ReferenceEquals(captured, _unconfirmedSimpleAdoption)
            && _simpleAdoptionUnknown && !_refreshBusy && _refreshGeneration == view
            && !_recommendationTransitionInFlight && OwnsSimpleEvaluation(source, root);
        string unconfirmed = T("Still unconfirmed. This check made no change and will not retry the earlier request.",
            "Ancora non confermato. Il controllo non ha apportato modifiche e non riproverà la richiesta precedente.");
        try
        {
            if (!Owns() || PaRuXServerController.TryReadReviewedCoreIdentity() != captured.Core
                || !captured.Exact.IsFreshAt(DateTimeOffset.UtcNow))
            {
                if (Owns()) result.Text = unconfirmed;
                return;
            }

            bool stored = await ModelDownloadClient.Current.ReadPreviouslyConfirmedStoredRecommendationAsync(
                captured.Core, captured.Exact, operation.Token);
            if (!Owns() || operation.IsCancellationRequested) return;
            result.Text = stored && PaRuXServerController.TryReadReviewedCoreIdentity() == captured.Core
                && captured.Exact.IsFreshAt(DateTimeOffset.UtcNow)
                ? T("Core currently stores the exact reviewed recommendation. This does not confirm the earlier request or a running model. Nothing was changed or retried.",
                    "Core conserva ora esattamente la raccomandazione esaminata. Questo non conferma l’esito della richiesta precedente né che il modello sia in esecuzione. Nessuna modifica o nuovo tentativo.")
                : unconfirmed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Owns()) result.Text = unconfirmed;
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
        }
    }

    private SimpleEvaluationComparison? CurrentSimpleManualAdoption() =>
        _simpleCohort is { } batch ? batch.RecommendationReview
        : !_simpleEvaluationReadOnly && _simpleEvaluationComparison is { } single && single.Receipt == _simpleEvaluationReceipt ? single : null;

    private void RenderSimpleManualAdoption()
    {
        Visibility visibility = CurrentSimpleManualAdoption() is null ? Visibility.Collapsed : Visibility.Visible;
        if (_simpleManualAdoption is not null) _simpleManualAdoption.Visibility = visibility;
        if (_simplePairValidation is not null) _simplePairValidation.Visibility = visibility;
        if (_simpleStoredAdoptionObservation is not null)
            _simpleStoredAdoptionObservation.Visibility = _simpleAdoptionUnknown && _unconfirmedSimpleAdoption is not null
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ReviewSimpleManualAdoptionAsync(Button source, bool validationOnly = false)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null
            || _recommendationTransitionInFlight || CurrentSimpleManualAdoption() is not { } completed
            || XamlRoot is not { } root || _simpleTrendingResult is not { } result || !OwnsSimpleEvaluation(source, root))
            return;

        string unknown = T("Outcome not confirmed. You can check whether Core now stores the exact reviewed recommendation. Nothing will retry.",
            "Esito non confermato. Puoi controllare se Core conserva ora la raccomandazione esatta esaminata. Nessun nuovo tentativo automatico.");
        if (_simpleAdoptionUnknown) { result.Text = unknown; return; }

        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        int visit = _refreshGeneration;
        bool ownsDispatch = false;
        SimpleTrendingEvaluationCohort? capturedBatch = _simpleCohort;
        bool CanShow() => ReferenceEquals(operation, _simpleEvaluationOperation)
            && ReferenceEquals(capturedBatch, _simpleCohort) && OwnsSimpleEvaluation(source, root);
        bool Current() => CanShow() && !_refreshBusy && !_catalogStale && visit == _refreshGeneration
            && (!_recommendationTransitionInFlight || ownsDispatch)
            && ReferenceEquals(completed, CurrentSimpleManualAdoption())
            && TryGetShortlistInventoryPeer() == completed.Receipt.Peer
            && (capturedBatch is not { } batch || batch.Review.Peer == completed.Receipt.Peer
                && (ownsDispatch || batch.OwnsFreshRecommendation(completed, DateTime.UtcNow))
                && batch.Review.Matches(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview))
            && SimpleTrendingReview.CaptureEvaluatedFile(_discoveryCatalog, DateTime.UtcNow, completed.Receipt.Peer,
                completed.File, GetCandidateManualChatReview) is not null;

        var client = ModelDownloadClient.Current;
        var ports = new SimpleManualAdoptionReview.Ports(PaRuXServerController.TryReadReviewedCoreIdentity,
            client.ReadReviewedProofPromotionCapabilityAsync, (_, receipt, ct) => ReadSimpleEvaluationStatusAsync(receipt, ct),
            client.ReadSimpleManualAdoptionStatusAsync,
            (peer, request, ct) => client.CompareCandidateUtilityAsync(request, peer, ct),
            async (peer, request, expectedStored, ct) =>
            {
                if (validationOnly) throw new InvalidOperationException("The read-only validation handoff cannot request adoption.");
                ownsDispatch = true;
                _recommendationTransitionInFlight = true;
                _simpleAdoptionUnknown = true; // Set before dispatch, including if the page is retired in flight.
                _unconfirmedSimpleAdoption = new(peer, expectedStored);
                try { return await client.PromoteReviewedProofAsync(request, peer, ct); }
                finally { _recommendationTransitionInFlight = false; }
            }, client.ReadPreviouslyConfirmedStoredRecommendationAsync, () => DateTimeOffset.UtcNow);
        var workflow = new SimpleManualAdoptionReview(completed);
        async Task<bool> ConfirmCurrentCohortAsync()
        {
            if (capturedBatch is null) return true;
            var reads = new SimpleTrendingEvaluationCohort.Ports(PaRuXServerController.TryReadReviewedCoreIdentity,
                static (_, _) => throw new InvalidOperationException("The recommendation review cannot request evaluation capability."),
                static (_, _, _, _) => throw new InvalidOperationException("The recommendation review cannot start an evaluation."),
                ReadSimpleEvaluationStatusAsync,
                (peer, requests, ct) => client.ReadMeasuredShortlistAsync(requests, peer, ct, trending: true),
                () => DateTime.UtcNow);
            if (await capturedBatch.ReconfirmRecommendationAsync(completed, reads, Current, operation.Token)) return true;
            capturedBatch.WithdrawRecommendation(completed);
            if (CanShow()) result.Text = DescribeSimpleAdoptionGate("cohort_changed");
            return false;
        }
        try
        {
            result.Text = T("Checking the exact candidate against the active reference…",
                "Controllo del candidato esatto rispetto al modello di riferimento attivo…");
            if (!await ConfirmCurrentCohortAsync()) return;
            var prepared = await workflow.PrepareAsync(ports, Current, operation.Token);
            if (!CanShow()) return;
            if (prepared.Match is not { } review)
            {
                result.Text = DescribeSimpleAdoptionGate(prepared.Reason);
                return;
            }

            if (capturedBatch is { } compared
                && !compared.PairMatchesRecommendation(completed, review.Witness.ReferenceCandidateKey, review.Speed, DateTime.UtcNow))
            {
                compared.WithdrawRecommendation(completed);
                result.Text = DescribeSimpleAdoptionGate("cohort_changed");
                return;
            }

            var target = completed.File.File;
            string? speed = ModelDiscoverPolicy.VerifiedPairSpeedText(review.Speed, DateTimeOffset.UtcNow, StartItalian);
            if (speed is null || !Current()) { result.Text = DescribeSimpleAdoptionGate("review_changed"); return; }
            if (validationOnly)
            {
                string? input = workflow.CreateWindowsValidationInput(review, DateTimeOffset.UtcNow);
                if (input is null || !Current()) { result.Text = DescribeSimpleAdoptionGate("review_changed"); return; }
                var instructions = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = T(
                    "This is private input for the Windows test, not a result. Save it yourself to a local JSON file and run check-reviewed-shortlist.ps1 with -ReviewExactExistingPair and -ExactReviewedPairInputPath. Provide the bootstrap and Core paths separately. Use it within 15 minutes. Nothing was copied, saved, started or changed.",
                    "Sono dati privati per il collaudo Windows, non un risultato. Salvali in un file JSON locale e usa check-reviewed-shortlist.ps1 con -ReviewExactExistingPair e -ExactReviewedPairInputPath. Indica a parte i percorsi del bootstrap e del Core. Usalo entro 15 minuti. Nessun dato è stato copiato o salvato, nessun modello avviato o modificato.") };
                var validation = new ContentDialog
                {
                    XamlRoot = root, Title = T("Exact Windows validation inputs", "Dati esatti per il collaudo Windows"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 420, Content = new StackPanel
                        {
                            Spacing = 8, Children = { instructions, new TextBlock
                            { Text = input, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap } }
                        }
                    },
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(validation, "ModelHub_Start_WindowsPairValidationInputs");
                if (!Current() || workflow.CreateWindowsValidationInput(review, DateTimeOffset.UtcNow) != input) return;
                await validation.ShowAsync();
                if (CanShow()) result.Text = T("No model or recommendation was changed.", "Nessun modello o raccomandazione è stato modificato.");
                return;
            }

            var models = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Text = T("Candidate: ", "Candidato: ") + target.RepoId + " · " + target.LocalFile.FileName
                    + "\n" + T("Revision: ", "Revisione: ") + target.Revision + "\nSHA-256: " + target.Sha256
                    + "\n\n" + T("Current reference: ", "Riferimento attuale: ") + review.Witness.ReferenceManagedFileName
                    + "\n" + T("Revision: ", "Revisione: ") + review.Witness.ReferenceRevision
                    + "\nSHA-256: " + review.Witness.ReferencePublisherPin.Sha256 + "\n\n" + speed + "\n\n"
                    + T("The complete General Chat comparison met the configured margins. Confirming can replace the running model and set the Standard/Balanced Chat recommendation. It does not enable automatic promotion or modify your manual choices.",
                        "Il confronto completo Chat generale ha raggiunto i margini configurati. La conferma può sostituire il modello in esecuzione e impostare la raccomandazione Chat Standard/Bilanciata. Non abilita la promozione automatica e non modifica le tue scelte manuali.")
            };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Make this exact model recommended for Chat?", "Consigliare questo modello esatto per la chat?"),
                Content = new ScrollViewer { Content = models, MaxHeight = 420 },
                PrimaryButtonText = T("Make recommended", "Rendi consigliato"),
                CloseButtonText = T("Not now", "Non ora"), DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_Start_ConfirmManualRecommendation");
            if (!SimpleManualAdoptionReview.ReviewIsFresh(review.Speed.VerifiedUtc, DateTimeOffset.UtcNow))
            {
                result.Text = DescribeSimpleAdoptionGate("review_expired");
                return;
            }

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                if (CanShow()) result.Text = T("No recommendation requested.", "Nessuna raccomandazione richiesta.");
                return;
            }
            if (!CanShow()) return;
            result.Text = T("Rechecking the exact comparison before requesting the change…",
                "Nuova verifica del confronto esatto prima di richiedere la modifica…");
            if (!await ConfirmCurrentCohortAsync()) return;
            var outcome = await workflow.ConfirmAsync(review, true, ports, Current, operation.Token);
            if (outcome.State is "committed" or "refused" or "restored")
            {
                _simpleAdoptionUnknown = false;
                _unconfirmedSimpleAdoption = null;
            }
            if (CanShow()) result.Text = outcome.State switch
            {
                "committed" => T("PaRuX saved the exact reviewed recommendation for Standard/Balanced Chat. This does not verify a running model.",
                    "PaRuX ha salvato la raccomandazione esatta esaminata per la chat Standard/Bilanciata. Questo non verifica che il modello sia in esecuzione."),
                "restored" => T("The candidate was not promoted. Core confirmed the previous model was kept or restored. Nothing was retried.",
                    "Il candidato non è stato promosso. Core ha confermato che il modello precedente è rimasto in uso o è stato ripristinato. Nessun nuovo tentativo."),
                "refused" => T("Core refused the change. No model was promoted by this request.",
                    "Core ha rifiutato la modifica. Questa richiesta non ha promosso alcun modello."),
                "not_sent" => DescribeSimpleAdoptionGate(outcome.Reason),
                _ => unknown
            };
        }
        catch (Exception)
        {
            if (CanShow()) result.Text = _simpleAdoptionUnknown ? unknown : DescribeSimpleAdoptionGate("unavailable");
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
            RenderSimpleManualAdoption();
        }
    }

    private static string DescribeSimpleAdoptionGate(string? reason) => reason switch
    {
        "no_winner" => T("The comparison found no eligible winner. No recommendation requested.",
            "Il confronto non ha trovato un vincitore idoneo. Nessuna raccomandazione richiesta."),
        "unsupported" => T("The reviewed Core did not confirm the dedicated recommendation capability. Nothing was requested.",
            "Il Core esaminato non ha confermato la funzione dedicata di raccomandazione. Nessuna richiesta inviata."),
        "cohort_changed" => T("The exact shortlist result changed, expired or could not be verified. Review the current shortlist again. No recommendation requested.",
            "Il risultato esatto della rosa di modelli è cambiato, è scaduto o non è verificabile. Esamina di nuovo la rosa attuale. Nessuna raccomandazione richiesta."),
        "review_changed" or "review_expired" => T("The exact review changed or expired. Nothing was requested.",
            "La verifica esatta è cambiata o è scaduta. Nessuna richiesta inviata."),
        _ => T("A complete verified recommendation proof and paired measurements are unavailable. Nothing was requested.",
            "La prova completa verificata e le misure comparabili non sono disponibili. Nessuna richiesta inviata.")
    };
}
