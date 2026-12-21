using System;
using System.Linq;
using System.Net.Http;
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
    private CancellationTokenSource? _simpleEvaluationOperation;
    private SimpleCandidateEvaluation.Receipt? _simpleEvaluationReceipt;
    private Button? _simpleEvaluationCheck;
    private Button? _simpleEvaluationStop;
    private SimpleCandidateEvaluation.StopRequest? _simpleEvaluationStopRequest;
    private bool _simpleEvaluationUnconfirmed;
    private SimpleEvaluationComparison? _simpleEvaluationComparison;
    private bool _simpleEvaluationReadOnly;
    private Button? _simpleEvaluationCompare;

    private StackPanel BuildSimpleEvaluationButton()
    {
        var panel = new StackPanel { Spacing = 4 };
        var start = new Button { Content = T("Evaluate one installed model…", "Valuta un modello installato…"), MinHeight = 40 };
        AutomationProperties.SetAutomationId(start, "ModelHub_Start_EvaluateStandard");
        start.Click += async (_, _) => await ReviewSimpleEvaluationAsync(start);
        panel.Children.Add(start);
        _simpleEvaluationCheck = new Button
        {
            Content = T("Check this evaluation", "Controlla questa valutazione"),
            Visibility = _simpleEvaluationReceipt is null ? Visibility.Collapsed : Visibility.Visible, MinHeight = 40
        };
        AutomationProperties.SetAutomationId(_simpleEvaluationCheck, "ModelHub_Start_CheckEvaluation");
        _simpleEvaluationCheck.Click += async (_, _) => await CheckSimpleEvaluationAsync();
        panel.Children.Add(_simpleEvaluationCheck);
        var stop = new Button { Content = T("Stop this evaluation…", "Interrompi questa valutazione…"), MinHeight = 40 };
        AutomationProperties.SetAutomationId(stop, "ModelHub_Start_StopEvaluation");
        _simpleEvaluationStop = stop;
        RenderSimpleEvaluationStop();
        stop.Click += async (_, _) => await StopSimpleEvaluationAsync(stop);
        panel.Children.Add(stop);
        _simpleEvaluationCompare = new Button
        {
            Content = T("Compare this model’s saved measurements…", "Confronta le misure salvate di questo modello…"),
            Visibility = Visibility.Collapsed, MinHeight = 40
        };
        AutomationProperties.SetAutomationId(_simpleEvaluationCompare, "ModelHub_Start_CompareEvaluatedFile");
        _simpleEvaluationCompare.Click += async (_, _) =>
        {
            if (_simpleEvaluationCompare is { } button && _simpleEvaluationComparison is { } completed)
                await ReviewSimpleTrendingAsync(button, completed);
        };
        panel.Children.Add(_simpleEvaluationCompare);
        panel.Children.Add(BuildSimpleManualAdoptionButton());
        panel.Children.Add(BuildStoredAdoptionObservationButton());
        panel.Children.Add(BuildSimplePairValidationButton());
        panel.Children.Add(BuildSimpleCohortControls());
        return panel;
    }

    private void PublishSimpleEvaluationComparison(SimpleEvaluationComparison? comparison, bool readOnly = false)
    {
        _simpleEvaluationComparison = comparison;
        _simpleEvaluationReadOnly = comparison is not null && readOnly;
        if (_simpleEvaluationCompare is not null)
            _simpleEvaluationCompare.Visibility = comparison is null ? Visibility.Collapsed : Visibility.Visible;
        RenderSimpleManualAdoption();
    }

    private void RetireSimpleEvaluation()
    {
        RetireSimpleCohort();
        RenderSimpleEvaluationStop();
        PublishSimpleEvaluationComparison(null);
        var operation = _simpleEvaluationOperation;
        _simpleEvaluationOperation = null;
        operation?.Cancel();
    }

    private bool OwnsSimpleEvaluation(Button source, XamlRoot root) =>
        !_isAdvancedMode && !CorporateMode.IsActive && _activeTab == ModelHubTab.Start
        && IsLoaded && Visibility == Visibility.Visible && source.IsLoaded
        && ReferenceEquals(XamlRoot, root) && ReferenceEquals(source.XamlRoot, root);

    private async Task ReviewSimpleEvaluationAsync(Button source)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null
            || XamlRoot is not { } root || _simpleTrendingResult is not { } result || !OwnsSimpleEvaluation(source, root))
            return;
        if (_simpleCohort is not null)
        {
            result.Text = T("Finish or leave the current comparison batch first.", "Completa o lascia prima il gruppo di confronto.");
            return;
        }
        if (_simpleEvaluationUnconfirmed)
        {
            result.Text = T("The previous start is unconfirmed. Check evaluation history in Advanced before starting another run.",
                "L’avvio precedente non è confermato. Controlla la cronologia in Avanzata prima di avviare un’altra prova.");
            return;
        }

        if (_refreshBusy || _catalogStale || TryGetShortlistInventoryPeer() is not { } peer
            || PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
        {
            result.Text = T("Evaluation unavailable. Refresh Model Hub with the same local Core running.",
                "Valutazione non disponibile. Aggiorna il Centro modelli con lo stesso Core locale in esecuzione.");
            return;
        }

        int generation = _refreshGeneration;
        var cohort = SimpleTrendingReview.CaptureBatchOptions(_discoveryCatalog, DateTime.UtcNow, peer, GetCandidateManualChatReview);
        if (cohort is null)
        {
            result.Text = T("No current installed Standard candidate from Trending.", "Nessun candidato Standard installato dalle Tendenze correnti.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        bool Owns() => OwnsSimpleEvaluation(source, root) && ReferenceEquals(operation, _simpleEvaluationOperation);
        try
        {
            var chooser = new ComboBox { ItemsSource = cohort.Labels.ToArray(), MaxDropDownHeight = 220 };
            AutomationProperties.SetName(chooser, T("Choose a model to evaluate", "Scegli un modello da valutare"));
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = T("Run one bounded General Chat assessment (30 text tasks). This starts one local runtime and uses power and memory. Connect AC power and leave Gaming Mode. It does not download, install, recommend, promote or change routing.",
                    "Esegui una sola valutazione Chat generale (30 prove testuali). Avvia un runtime locale e usa energia e memoria. Collega l’alimentazione ed esci dalla modalità Gaming. Non scarica, installa, consiglia, promuove o cambia l’instradamento."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(chooser);
            content.Children.Add(details);
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Review one General Chat evaluation", "Esamina una valutazione Chat generale"),
                Content = content, PrimaryButtonText = T("Run once", "Esegui una volta"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_Start_EvaluateStandardReview");
            GeneralChatCandidateReview? shown = null;
            chooser.SelectionChanged += (_, _) =>
            {
                shown = cohort.ReviewedAt(chooser.SelectedIndex);
                dialog.IsPrimaryButtonEnabled = shown is not null;
                details.Text = shown is null ? string.Empty
                    : T("Publisher revision: ", "Revisione del publisher: ") + shown.File.Revision
                        + "\nSHA-256: " + shown.File.Sha256;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || shown is null || !Owns()) return;
            // The picker is only a list of options. Freeze the one confirmed
            // file and recheck that pin, not the unselected sibling options.
            if (cohort.Select([chooser.SelectedIndex]) is not { } selected || selected.ReviewedAt(0) != shown)
                return;
            bool Current() => Owns() && !_refreshBusy && !_catalogStale && generation == _refreshGeneration
                && !_candidateEvaluationStartInFlight && _candidateUtilityCompareInFlight.Count == 0
                && TryGetShortlistInventoryPeer() == peer && PaRuXServerController.TryReadReviewedCoreIdentity() == peer
                && selected.Matches(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview);
            if (!Current())
            {
                result.Text = T("The review changed. No evaluation was requested.",
                    "La verifica è cambiata. Nessuna valutazione richiesta.");
                return;
            }

            var assessment = new SimpleCandidateEvaluation(shown, peer);
            PublishSimpleEvaluationComparison(null);
            result.Text = T("Checking whether Core supports this evaluation…", "Verifica del supporto di Core per questa valutazione…");
            var outcome = await assessment.StartAsync(true, Current, PaRuXServerController.TryReadReviewedCoreIdentity,
                CheckEvaluationOnlyCapabilityAsync,
                (core, key, request, token) =>
                {
                    // The preceding capability check is read-only. Retain uncertainty only once
                    // the start request might actually have reached the reviewed Core.
                    result.Text = T("Waiting for Core to confirm the start…", "In attesa che Core confermi l’avvio…");
                    _simpleEvaluationUnconfirmed = true;
                    return StartReviewedSimpleEvaluationAsync(core, key, request, token);
                },
                operation.Token);
            if (outcome?.Accepted is { } accepted)
            {
                _simpleEvaluationUnconfirmed = false;
                _simpleEvaluationReceipt = accepted;
                _simpleEvaluationStopRequest = new(accepted);
                RenderSimpleEvaluationStop();
                if (_simpleEvaluationCheck is not null) _simpleEvaluationCheck.Visibility = Visibility.Visible;
                if (Owns()) result.Text = T("Core accepted the evaluation. Check its status or request a stop here.",
                    "Core ha accettato la valutazione. Qui puoi controllarne lo stato o chiedere di interromperla.");
            }
            else if (outcome?.KnownRefusal is { } refusal)
            {
                _simpleEvaluationUnconfirmed = false;
                if (Owns()) result.Text = refusal switch
                {
                    "AI paused by Gaming — Return to AI." => T("No run started: Gaming Mode is active.", "Nessuna prova avviata: modalità Gaming attiva."),
                    "evaluation_only_not_supported" => T("No run requested: this Core did not confirm evaluation-only support.",
                        "Nessuna prova richiesta: questo Core non ha confermato il supporto per la sola valutazione."),
                    "review_changed_before_dispatch" => T("The review changed. No evaluation was requested.",
                        "La verifica è cambiata. Nessuna valutazione richiesta."),
                    "evaluation_busy" => T("No run started: another evaluation is active.", "Nessuna prova avviata: un’altra è in corso."),
                    _ => CandidateEvaluationStartRejectionMessage(refusal)
                };
            }
            else if (Owns()) result.Text = _simpleEvaluationUnconfirmed ? UnconfirmedSimpleEvaluation()
                : T("The evaluation could not be verified before sending. No start was requested.",
                    "Impossibile verificare la valutazione prima dell’invio. Nessun avvio richiesto.");
        }
        catch (Exception)
        {
            if (Owns()) result.Text = _simpleEvaluationUnconfirmed ? UnconfirmedSimpleEvaluation()
                : T("Could not complete the evaluation review. No start was requested.",
                    "Impossibile completare la verifica della valutazione. Nessun avvio richiesto.");
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
        }
    }

    private static Task<SimpleCandidateEvaluation.StartReply> StartReviewedSimpleEvaluationAsync(
        WorkflowQueueIdentity core, string key, StartCandidateEvaluationJobRequest request, CancellationToken ct) =>
        MediaCheckpointsClient.SendReviewedAsync<SimpleCandidateEvaluation.StartReply>(core,
            "/api/v1/models/discovery/" + Uri.EscapeDataString(key) + "/evaluation-jobs", request, ct,
            maximumResponseBytes: SimpleCandidateEvaluation.MaximumStartResponseBytes, timeout: TimeSpan.FromSeconds(15),
            readResponse: SimpleCandidateEvaluation.ReadStartResponseAsync);

    private static async Task<SimpleCandidateEvaluation.Capability?> CheckEvaluationOnlyCapabilityAsync(
        WorkflowQueueIdentity peer, CancellationToken ct)
    {
        try
        {
            return await MediaCheckpointsClient.SendReviewedAsync<SimpleCandidateEvaluation.Capability>(peer,
                "/api/v1/models/evaluation-jobs/evaluation-only-capability", null, ct, method: HttpMethod.Get,
                maximumResponseBytes: 1024, timeout: TimeSpan.FromSeconds(5));
        }
        catch (Exception) { return null; } // No activation request can follow an unverified capability.
    }

    private static string UnconfirmedSimpleEvaluation() =>
        T("Core did not confirm the start. A run may be active; nothing will be retried automatically.",
            "Core non ha confermato l’avvio. Una prova potrebbe essere in corso; nessun nuovo tentativo automatico.");

    private static Task<CandidateEvaluationJobStatus> ReadSimpleEvaluationStatusAsync(
        SimpleCandidateEvaluation.Receipt receipt, CancellationToken ct) =>
        ReadSimpleEvaluationStatusAsync(receipt, ct, includeRepetitions: false);

    private static Task<CandidateEvaluationJobStatus> ReadSimpleEvaluationStatusAsync(
        SimpleCandidateEvaluation.Receipt receipt, CancellationToken ct, bool includeRepetitions) =>
        MediaCheckpointsClient.SendReviewedAsync<CandidateEvaluationJobStatus>(receipt.Peer,
            "/api/v1/models/evaluation-jobs/" + receipt.JobId + (includeRepetitions ? "?includeRepetitions=true" : string.Empty),
            null, ct, method: HttpMethod.Get,
            maximumResponseBytes: SimpleCandidateEvaluation.MaximumStatusResponseBytes, timeout: TimeSpan.FromSeconds(10),
            readResponse: SimpleCandidateEvaluation.ReadStatusResponseAsync);

    private void RenderSimpleEvaluationStop()
    {
        if (_simpleEvaluationStop is { } stop)
            stop.Visibility = _simpleEvaluationStopRequest?.CanRequest == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task StopSimpleEvaluationAsync(Button source)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null || _simpleCohort is not null
            || !ReferenceEquals(_simpleEvaluationStop, source) || _simpleEvaluationStopRequest is not { CanRequest: true } stop
            || stop.Receipt.ReviewedCandidate is not { } candidate || XamlRoot is not { } root
            || _simpleTrendingResult is not { } result || !OwnsSimpleEvaluation(source, root))
            return;

        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        bool Owns() => ReferenceEquals(operation, _simpleEvaluationOperation)
            && ReferenceEquals(stop, _simpleEvaluationStopRequest) && ReferenceEquals(source, _simpleEvaluationStop)
            && ReferenceEquals(result, _simpleTrendingResult) && stop.Receipt == _simpleEvaluationReceipt
            && OwnsSimpleEvaluation(source, root);
        try
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != stop.Receipt.Peer)
            {
                result.Text = DescribeSimpleCohortResult("stop_not_sent");
                return;
            }

            var file = candidate.File;
            if (!await ConfirmSimpleCohortAsync(root, "Stop this exact evaluation?", "Interrompere questa valutazione esatta?",
                file.RepoId + " · " + file.LocalFile.FileName + "\nSHA-256: " + file.Sha256 + "\n\n" +
                T("Core will be asked to stop just this accepted run. No retry or further evaluation will start.",
                    "Verrà chiesto a Core di interrompere solo questa prova accettata. Nessun nuovo tentativo o altra valutazione verrà avviata."),
                "Request stop", "Chiedi interruzione")) return;

            var outcome = await stop.SendOnceAsync(true, Owns, PaRuXServerController.TryReadReviewedCoreIdentity,
                SendSimpleCohortStopAsync, () => DateTime.UtcNow, operation.Token);
            if (!Owns()) return;
            RenderSimpleEvaluationStop();
            result.Text = outcome switch
            {
                SimpleCandidateEvaluation.StopResult.Requested => T("Core reports that this evaluation is stopping. Check its final status.", "Core segnala che questa valutazione è in fase di interruzione. Controlla lo stato finale."),
                SimpleCandidateEvaluation.StopResult.Stopped => DescribeSimpleCohortResult("stop_confirmed"),
                SimpleCandidateEvaluation.StopResult.AlreadyFinished => T(
                    "This evaluation already finished. Check its status for the outcome.",
                    "Questa valutazione è già terminata. Controlla lo stato per conoscerne l’esito."),
                SimpleCandidateEvaluation.StopResult.Unconfirmed => DescribeSimpleCohortResult("stop_unconfirmed"),
                _ => DescribeSimpleCohortResult("stop_not_sent")
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Owns()) result.Text = DescribeSimpleCohortResult(stop.CanRequest ? "stop_not_sent" : "stop_unconfirmed");
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
        }
    }

    private async Task CheckSimpleEvaluationAsync()
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null
            || _simpleCohort is not null || _simpleEvaluationCheck is not { } source || _simpleEvaluationReceipt is not { } receipt
            || XamlRoot is not { } root || _simpleTrendingResult is not { } result || !OwnsSimpleEvaluation(source, root))
            return;
        string unavailable = T("The accepted evaluation’s status could not be verified on its original Core.",
            "Impossibile verificare lo stato della valutazione accettata sul Core di origine.");
        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        bool CanShow() => ReferenceEquals(operation, _simpleEvaluationOperation) && OwnsSimpleEvaluation(source, root);
        bool SameCore() => CanShow() && receipt == _simpleEvaluationReceipt
            && PaRuXServerController.TryReadReviewedCoreIdentity() == receipt.Peer;
        int observedGeneration = _refreshGeneration;
        bool ExactFile(SimpleEvaluationComparison completed) => SameCore() && !_refreshBusy && !_catalogStale
            && _refreshGeneration == observedGeneration && TryGetShortlistInventoryPeer() == receipt.Peer
            && SimpleTrendingReview.CaptureEvaluatedFile(_discoveryCatalog, DateTime.UtcNow, receipt.Peer,
                completed.File, GetCandidateManualChatReview) is not null;
        try
        {
            if (!SameCore()) { PublishSimpleEvaluationComparison(null); result.Text = unavailable; return; }
            var observed = await SimpleEvaluationComparison.ReadStatusAsync(receipt, _simpleEvaluationComparison,
                ct => ReadSimpleEvaluationStatusAsync(receipt, ct, includeRepetitions: true), SameCore, ExactFile,
                () => DateTime.UtcNow, operation.Token);
            if (!CanShow()) return;
            if (SameCore() && _simpleEvaluationStopRequest is { } stop && stop.Receipt == receipt)
            {
                stop.Observe(observed.Status, DateTime.UtcNow);
                RenderSimpleEvaluationStop();
            }
            PublishSimpleEvaluationComparison(observed.Comparison, observed.ReadOnly);
            result.Text = receipt.Matches(observed.Status) ? FormatCandidateJobStatus(observed.Status) : unavailable;
            if (SameCore() && observed.Comparison is { } checkedRun && ExactFile(checkedRun)
                && observed.Status is { } status && receipt.Matches(status))
            {
                string repetitions = CandidateEvaluationStatusText.FormatObservedRepetitions(status, StartItalian);
                result.Text += repetitions.Length > 0 ? repetitions
                    : "\n" + T("Recorded repetitions could not be confirmed for this exact evaluation.",
                        "Le ripetizioni registrate non sono confermate per questa valutazione esatta.");
            }
            if (observed.ReadOnly)
                result.Text += "\n" + T("An earlier check confirmed this exact run. You can request a read-only comparison, which must verify the run again. No recommendation is available from the earlier check.",
                    "Un controllo precedente ha confermato questa prova esatta. Puoi chiedere un confronto in sola lettura, che dovrà verificare di nuovo la prova. Il controllo precedente non abilita una raccomandazione.");
            else if (observed.Comparison is not null)
                result.Text += "\n" + T("This run is complete, not a winner. You can now review saved measurements for this exact model.",
                    "Questa prova è completata, non dichiara un vincitore. Ora puoi esaminare le misure salvate per questo modello esatto.");
        }
        catch (Exception)
        {
            if (CanShow())
            {
                PublishSimpleEvaluationComparison(null);
                result.Text = unavailable;
            }
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
        }
    }
}
