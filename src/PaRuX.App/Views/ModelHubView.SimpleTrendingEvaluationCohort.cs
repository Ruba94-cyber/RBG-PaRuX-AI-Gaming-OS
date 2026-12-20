using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;
using PaRuX.Contracts;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private SimpleTrendingEvaluationCohort? _simpleCohort;
    private Button? _simpleCohortSetup, _simpleCohortNext, _simpleCohortCheck, _simpleCohortStop, _simpleCohortCompare,
        _simpleCohortRecovery, _simpleCohortLeave;

    private StackPanel BuildSimpleCohortControls()
    {
        var panel = new StackPanel { Spacing = 4 };
        Button Add(string en, string it, string id, Func<Button, Task> action)
        {
            var button = new Button { Content = T(en, it), MinHeight = 40 };
            AutomationProperties.SetAutomationId(button, "ModelHub_Start_Cohort_" + id);
            button.Click += async (_, _) => await action(button);
            panel.Children.Add(button);
            return button;
        }

        _simpleCohortSetup = Add("Set up a local Chat comparison batch…", "Prepara un gruppo di confronto Chat locale…",
            "Setup", SetUpSimpleCohortAsync);
        _simpleCohortNext = Add("Review next evaluation…", "Esamina la prossima valutazione…", "Next",
            button => UseSimpleCohortAsync(button, "next"));
        _simpleCohortCheck = Add("Check current evaluation", "Controlla la valutazione in corso", "Check",
            button => UseSimpleCohortAsync(button, "check"));
        _simpleCohortStop = Add("Stop this evaluation…", "Interrompi questa valutazione…", "Stop",
            button => UseSimpleCohortAsync(button, "stop"));
        _simpleCohortCompare = Add("Compare saved evidence for these files…", "Confronta le evidenze salvate per questi file…", "Compare",
            button => UseSimpleCohortAsync(button, "compare"));
        _simpleCohortRecovery = Add("Prepare one missing evaluation…", "Prepara una valutazione mancante…", "Recovery",
            button => UseSimpleCohortAsync(button, "recovery"));
        _simpleCohortLeave = Add("Leave batch review", "Lascia il gruppo", "Leave", _ =>
        {
            if (_simpleCohort is not null)
            {
                RetireSimpleCohort();
                var operation = _simpleEvaluationOperation;
                _simpleEvaluationOperation = null;
                operation?.Cancel();
                if (_simpleTrendingResult is { } result)
                    result.Text = T("Batch review closed. Any accepted Core evaluation was not cancelled.",
                        "Gruppo chiuso. Le eventuali valutazioni accettate da Core non sono state annullate.");
            }
            return Task.CompletedTask;
        });
        RenderSimpleCohort();
        return panel;
    }

    private void RetireSimpleCohort()
    {
        _simpleCohort = null;
        RenderSimpleCohort();
    }

    private void RenderSimpleCohort()
    {
        static void Show(Button? button, bool shown)
        { if (button is not null) button.Visibility = shown ? Visibility.Visible : Visibility.Collapsed; }
        Show(_simpleCohortSetup, _simpleCohort is null);
        Show(_simpleCohortNext, _simpleCohort?.Next is not null);
        Show(_simpleCohortCheck, _simpleCohort?.Waiting == true);
        Show(_simpleCohortStop, _simpleCohort?.Stoppable is not null);
        Show(_simpleCohortCompare, _simpleCohort?.CanCompare == true);
        Show(_simpleCohortRecovery, _simpleCohort?.RecoveryOptions(DateTime.UtcNow).Count > 0);
        Show(_simpleCohortLeave, _simpleCohort is not null);
        RenderSimpleManualAdoption();
    }

    private async Task SetUpSimpleCohortAsync(Button source)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null || _simpleCohort is not null
            || _recommendationTransitionInFlight || _simpleTrendingResult is not { } result || XamlRoot is not { } root
            || !OwnsSimpleEvaluation(source, root)) return;

        if (_simpleEvaluationUnconfirmed)
        {
            result.Text = DescribeSimpleCohortResult("start_unconfirmed");
            return;
        }
        if (_refreshBusy || _catalogStale || TryGetShortlistInventoryPeer() is not { } peer
            || PaRuXServerController.TryReadReviewedCoreIdentity() != peer
            || SimpleTrendingReview.CaptureBatchOptions(_discoveryCatalog, DateTime.UtcNow, peer, GetCandidateManualChatReview) is not { } offered)
        {
            result.Text = T("No current installed Standard batch is available from Trending.",
                "Nessun gruppo Standard installato disponibile dalle Tendenze correnti.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        var generation = _refreshGeneration;
        bool CanShow() => ReferenceEquals(operation, _simpleEvaluationOperation) && OwnsSimpleEvaluation(source, root);
        try
        {
            var content = new StackPanel { Spacing = 6 };
            content.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = T("Choose one or two exact files, with one run per file by default. Optionally plan five runs per file. Each run requires separate confirmation. Core still checks the reference model, evidence and policy independently.",
                    "Scegli uno o due file esatti, con una prova per file come impostazione iniziale. Puoi pianificarne cinque per file. Ogni prova richiede una conferma separata. Il Core verifica a parte il riferimento, le evidenze e i criteri.")
            });
            var repeat = new CheckBox
            {
                Content = T("Plan five separate runs per selected file", "Pianifica cinque prove separate per file selezionato")
            };
            content.Children.Add(repeat);
            string[] labels = offered.Labels.ToArray();
            var first = new ComboBox
            {
                Header = T("First file", "Primo file"), ItemsSource = labels,
                MaxDropDownHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var second = new ComboBox
            {
                Header = T("Second file (optional)", "Secondo file (facoltativo)"),
                ItemsSource = new[] { T("No second file", "Nessun secondo file") }.Concat(labels).ToArray(),
                SelectedIndex = 0, MaxDropDownHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(first, "ModelHub_Start_CohortFirstFile");
            AutomationProperties.SetAutomationId(second, "ModelHub_Start_CohortSecondFile");
            content.Children.Add(first);
            if (labels.Length > 1) content.Children.Add(second);
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Choose the local comparison batch", "Scegli il gruppo di confronto locale"),
                Content = content, PrimaryButtonText = T("Review this batch", "Esamina questo gruppo"),
                CloseButtonText = T("Cancel", "Annulla"), IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            bool ValidSelection() => first.SelectedIndex >= 0
                && second.SelectedIndex >= 0 && first.SelectedIndex != second.SelectedIndex - 1;
            first.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = ValidSelection();
            second.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = ValidSelection();
            AutomationProperties.SetAutomationId(dialog, "ModelHub_Start_CohortSelection");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !CanShow() || !ValidSelection()) return;
            int[] selected = second.SelectedIndex == 0 ? [first.SelectedIndex]
                : [first.SelectedIndex, second.SelectedIndex - 1];
            if (offered.Select(selected) is not { } batch || generation != _refreshGeneration || _refreshBusy || _catalogStale
                || TryGetShortlistInventoryPeer() != peer || PaRuXServerController.TryReadReviewedCoreIdentity() != peer
                || !batch.Matches(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview))
            { result.Text = DescribeSimpleCohortResult("not_sent"); return; }

            PublishSimpleEvaluationComparison(null);
            _simpleCohort = new(batch, repeat.IsChecked == true);
            result.Text = _simpleCohort.DescribeProgress(StartItalian) + "\n" + T("Batch ready; no evaluation started. Review the next exact file to start one run.",
                "Gruppo pronto; nessuna valutazione avviata. Esamina il prossimo file esatto per avviare una prova.");
            RenderSimpleCohort();
        }
        catch (Exception)
        {
            if (CanShow()) result.Text = DescribeSimpleCohortResult("not_sent");
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
        }
    }

    private async Task UseSimpleCohortAsync(Button source, string action)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null || _simpleCohort is not { } batch
            || _recommendationTransitionInFlight || _simpleTrendingResult is not { } result || XamlRoot is not { } root
            || !OwnsSimpleEvaluation(source, root)) return;
        using var operation = new CancellationTokenSource();
        _simpleEvaluationOperation = operation;
        int generation = _refreshGeneration;
        bool CanShow() => ReferenceEquals(operation, _simpleEvaluationOperation)
            && ReferenceEquals(batch, _simpleCohort) && OwnsSimpleEvaluation(source, root);
        bool OwnsStop() => CanShow() && PaRuXServerController.TryReadReviewedCoreIdentity() == batch.Review.Peer;
        bool Owns() => CanShow() && !_refreshBusy && !_catalogStale && generation == _refreshGeneration
            && !_recommendationTransitionInFlight && TryGetShortlistInventoryPeer() == batch.Review.Peer
            && batch.MatchesCurrentReview(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview);
        var ports = new SimpleTrendingEvaluationCohort.Ports(PaRuXServerController.TryReadReviewedCoreIdentity,
            CheckEvaluationOnlyCapabilityAsync, (peer, key, request, ct) =>
            {
                _simpleEvaluationUnconfirmed = true;
                return StartReviewedSimpleEvaluationAsync(peer, key, request, ct);
            }, ReadSimpleEvaluationStatusAsync,
            (peer, requests, ct) => ModelDownloadClient.Current.ReadMeasuredShortlistAsync(requests, peer, ct, trending: true),
            () => DateTime.UtcNow);
        try
        {
            string message;
            if (action == "next" && batch.Next is { } next)
            {
                var file = next.File;
                if (!Owns() || _simpleEvaluationUnconfirmed) { result.Text = DescribeSimpleCohortResult("not_sent"); return; }
                if (!await ConfirmSimpleCohortAsync(root, "Run one evaluation?", "Avviare una valutazione?",
                    batch.DescribeProgress(StartItalian) + "\n" + file.RepoId + " · " + file.LocalFile.FileName + "\n" + file.Revision + "\nSHA-256: " + file.Sha256 + "\n\n"
                    + T("One 30-task local General Chat run. Connect external power and leave Gaming Mode. No download, promotion, or routing change.",
                        "Una prova Chat generale locale di 30 attività. Collega l’alimentazione ed esci dalla modalità Gaming. Nessun download, promozione o modifica dell’instradamento."),
                    "Run once", "Esegui una volta")) return;

                string status = await batch.StartNextAsync(next, true, ports, Owns, operation.Token);
                if (!batch.UnknownStart) _simpleEvaluationUnconfirmed = false;
                message = DescribeSimpleCohortResult(status);
            }
            else if (action == "stop" && batch.Stoppable is { ReviewedCandidate: { } candidate } receipt)
            {
                if (!OwnsStop()) return;
                var file = candidate.File;
                if (!await ConfirmSimpleCohortAsync(root, "Stop this exact evaluation?", "Interrompere questa valutazione esatta?",
                    file.RepoId + " · " + file.LocalFile.FileName + "\nSHA-256: " + file.Sha256 + "\n\n" +
                    T("Core will be asked to stop just this accepted run. No retry, further evaluation or comparison will start.",
                        "Verrà chiesto a Core di interrompere solo questa prova accettata. Nessun nuovo tentativo, valutazione o confronto sarà avviato."),
                    "Request stop", "Chiedi interruzione")) return;
                string outcome = await batch.StopAsync(receipt, true, ports, SendSimpleCohortStopAsync, OwnsStop, operation.Token);
                if (!OwnsStop()) return;
                message = DescribeSimpleCohortResult(outcome);
            }
            else if (action == "check")
            {
                string observed = await batch.CheckAsync(ports, OwnsStop, Owns, operation.Token);
                message = DescribeSimpleCohortResult(observed);
            }
            else if (action == "recovery")
            {
                var options = batch.RecoveryOptions(DateTime.UtcNow);
                if (!Owns() || _simpleEvaluationUnconfirmed || options.Count == 0)
                { result.Text = DescribeSimpleCohortResult("recovery_unavailable"); return; }
                var picker = new ComboBox
                {
                    Header = T("Exact reviewed challenger", "Candidato esatto esaminato"),
                    MaxDropDownHeight = 220,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = options.Select(option =>
                    {
                        var file = option.Reviewed.File;
                        return file.RepoId + " · " + file.LocalFile.FileName
                            + "\n" + file.Revision + " · SHA-256: " + file.Sha256 + "\n"
                            + (option.Need == "fresh_quality_runs"
                                ? T("Needs fresh-process quality evidence", "Servono prove di qualità con processi nuovi")
                                : T("Needs completed performance evidence", "Serve una prova prestazionale completa"));
                    }).ToArray(),
                    SelectedIndex = options.Count == 1 ? 0 : -1
                };
                AutomationProperties.SetAutomationId(picker, "ModelHub_Start_CohortRecoveryFile");
                var explanation = new TextBlock
                {
                    Text = T("Recheck both exact files and today's evidence before preparing one evaluation. This does not start a run, change Chat, download or promote anything. The full comparison may still need other evidence.",
                        "Ricontrolla entrambi i file esatti e le prove correnti prima di preparare una valutazione. Non avvia prove, non modifica la chat, non scarica né promuove nulla. Per completare il confronto potrebbero servire altre prove."),
                    TextWrapping = TextWrapping.Wrap
                };
                var dialog = new ContentDialog
                {
                    XamlRoot = root, Title = T("Prepare one follow-up evaluation", "Prepara una valutazione di verifica"),
                    Content = new StackPanel { Spacing = 6, Children = { explanation, picker } },
                    PrimaryButtonText = T("Recheck and prepare", "Ricontrolla e prepara"),
                    CloseButtonText = T("Cancel", "Annulla"), IsPrimaryButtonEnabled = picker.SelectedIndex >= 0,
                    DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(dialog, "ModelHub_Start_CohortRecoveryDialog");
                picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Owns()
                    || picker.SelectedIndex < 0 || picker.SelectedIndex >= options.Count) return;
                result.Text = T("Rechecking the exact comparison before preparing…",
                    "Verifica del confronto esatto prima della preparazione…");
                var prepared = await batch.PrepareRecoveryAsync(options[picker.SelectedIndex], true, ports, Owns, operation.Token);
                if (!CanShow()) return;
                if (prepared is null || !Owns())
                { result.Text = DescribeSimpleCohortResult("recovery_unavailable"); return; }
                PublishSimpleEvaluationComparison(null);
                _simpleCohort = prepared;
                result.Text = prepared.DescribeProgress(StartItalian) + "\n" + T(
                    "Follow-up ready. Nothing has started. Review and confirm the exact run separately.",
                    "Valutazione preparata. Non è stato avviato nulla. Esamina e conferma separatamente la prova esatta.");
                return;
            }
            else if (action == "compare" && batch.CanCompare)
            {
                if (!await ConfirmSimpleCohortAsync(root, "Compare these exact files?", "Confrontare questi file esatti?",
                    batch.DescribeProgress(StartItalian) + "\n\n" + T("Core compares eligible saved measurements for these exact files against the verified active reference. This can include earlier runs outside this batch. Completing the planned runs does not qualify a model or change your recommendation.",
                        "Il Core confronta le misure salvate idonee per questi file con il riferimento attivo verificato. Può includere prove precedenti esterne a questo gruppo. Completare le prove pianificate non qualifica un modello né modifica la raccomandazione."),
                    "Compare", "Confronta")) return;

                message = await batch.ReadMeasurementsAsync(true, ports, Owns, StartItalian, operation.Token)
                    ?? DescribeSimpleCohortResult(batch.CanCompare ? "comparison_can_retry" : "comparison_unavailable");
                if (Owns() && batch.RecommendationReview is not null)
                    message += "\n" + T("You can now review this exact model for Chat. This requires a separate confirmation.",
                        "Ora puoi esaminare questo modello esatto per la chat. Serve una conferma separata.");
            }
            else return;
            if (CanShow()) result.Text = batch.DescribeProgress(StartItalian) + "\n" + message;
        }
        catch (Exception)
        {
            if (CanShow()) result.Text = DescribeSimpleCohortResult("status_unavailable");
        }
        finally
        {
            if (ReferenceEquals(operation, _simpleEvaluationOperation)) _simpleEvaluationOperation = null;
            RenderSimpleCohort();
        }
    }

    private static async Task<bool> ConfirmSimpleCohortAsync(XamlRoot root, string title, string itTitle,
        string detail, string action, string itAction)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T(title, itTitle),
            Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = T(action, itAction), CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static Task<CandidateEvaluationJobStatus> SendSimpleCohortStopAsync(
        SimpleCandidateEvaluation.Receipt receipt, CancellationToken ct) =>
        MediaCheckpointsClient.SendReviewedAsync<CandidateEvaluationJobStatus>(receipt.Peer,
            "/api/v1/models/evaluation-jobs/" + Uri.EscapeDataString(receipt.JobId) + "/cancel", null, ct,
            method: HttpMethod.Post, maximumResponseBytes: SimpleCandidateEvaluation.MaximumStatusResponseBytes, timeout: TimeSpan.FromSeconds(10),
            readResponse: SimpleCandidateEvaluation.ReadStatusResponseAsync);

    private static string DescribeSimpleCohortResult(string result) => result switch
    {
        "accepted" => T("Core accepted this one evaluation. Check it here; no other run was requested.",
            "Core ha accettato questa sola valutazione. Controllala qui; nessun’altra prova richiesta."),
        "running" => T("This evaluation is still active. No next run was requested.", "La valutazione è ancora attiva. Nessuna prova successiva richiesta."),
        "running_observation_only" => T("Core reports this exact evaluation is still active. The Trending review is no longer current, so this check does not update batch progress.",
            "Il Core indica che questa valutazione è ancora attiva. Le Tendenze esaminate non sono più attuali: il controllo non aggiorna l’avanzamento del gruppo."),
        "completed_observation_only" => T("Core reports this exact evaluation completed, but the Trending review is no longer current. This batch ended without counting the run. Refresh Model Hub before choosing another batch.",
            "Il Core indica che questa valutazione è terminata, ma le Tendenze esaminate non sono più attuali. Il gruppo si è chiuso senza conteggiare la prova. Aggiorna il Centro modelli prima di scegliere un altro gruppo."),
        "stop_finished_observation_only" => T("This evaluation completed before Stop was confirmed. The Trending review is no longer current, so the batch ended without counting the run.",
            "La valutazione si è conclusa prima della conferma dello stop. Le Tendenze esaminate non sono più attuali: il gruppo si è chiuso senza conteggiare la prova."),
        "next_ready" => T("This evaluation completed. Review the next file; it will not start by itself.",
            "Questa valutazione è completata. Esamina il prossimo file; non partirà da solo."),
        "batch_complete" => T("The planned evaluations are complete. You can now request a comparison of saved measurements; this is not qualification.",
            "Le valutazioni pianificate sono complete. Ora puoi chiedere un confronto delle misure salvate; non è una qualificazione."),
        "stop_not_sent" => T("No stop was sent; the reviewed evaluation is no longer available.",
            "Nessuna interruzione inviata: la valutazione esaminata non è più disponibile."),
        "stop_requested" => T("Core accepted the stop request. Use Check to verify whether it stopped.",
            "Core ha accettato la richiesta di interruzione. Usa Controlla per verificare se si è fermata."),
        "stop_confirmed" => T("Core confirmed this evaluation stopped. No further evaluation or comparison was requested.",
            "Core ha confermato l’interruzione di questa valutazione. Nessun’altra valutazione o confronto richiesti."),
        "stop_unconfirmed" => T("This stop is unconfirmed. Use Check to read the same evaluation; no retry will be sent.",
            "Interruzione non confermata. Usa Controlla per leggere la stessa valutazione; non verrà inviato un nuovo tentativo."),
        "stop_finished_first" => T("The evaluation completed before stopping. The batch will not continue.",
            "La valutazione si è conclusa prima dell’interruzione. Il gruppo non proseguirà."),
        "batch_no_winner_power" => T("No winner. The evaluation stopped because external power could not be confirmed. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione si è fermata perché non è stato possibile confermare l’alimentazione esterna. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_duplicate_quality" => T("No winner. Core reported the same quality run for two evaluations. The duplicate did not count; no further run or comparison was requested.",
            "Nessun vincitore. Core ha riportato la stessa prova di qualità per due valutazioni. Il duplicato non è stato contato; nessun’altra prova o confronto richiesto."),
        "batch_no_winner_quality" => T("No winner. The evaluation did not pass the required quality checks. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione non ha superato le verifiche di qualità richieste. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_performance" => T("No winner. The evaluation did not complete its performance measurement. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione non ha completato la misurazione delle prestazioni. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_cancelled" => T("No winner. The evaluation was cancelled. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione è stata annullata. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_failed" => T("No winner. The evaluation failed. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione non è riuscita. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_interrupted" => T("No winner. The evaluation was interrupted. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione è stata interrotta. Nessun’altra prova o confronto richiesti."),
        "batch_no_winner_unavailable" => T("No winner. The evaluation could not produce evidence. No further run or comparison was requested.",
            "Nessun vincitore. La valutazione non ha prodotto evidenze. Nessun’altra prova o confronto richiesti."),
        "start_unconfirmed" => T("Start unconfirmed; a run could be active. No retry or next run. Check Advanced history.",
            "Avvio non confermato; una prova potrebbe essere attiva. Nessun nuovo tentativo o prova successiva. Controlla la cronologia in Avanzata."),
        "previous_evidence_changed" => T("No winner. A previously completed evaluation no longer has the same evidence. Leave this batch and review the exact files again. No further run was requested.",
            "Nessun vincitore. Una valutazione già completata non ha più la stessa evidenza. Lascia questo gruppo ed esamina di nuovo i file esatti. Nessun’altra prova richiesta."),
        "status_unavailable" or "previous_unverified" => T("The exact evaluation status is unavailable. No next run was requested.",
            "Lo stato della valutazione esatta non è disponibile. Nessuna prova successiva richiesta."),
        "recovery_unavailable" => T("The same evidence gap could not be reconfirmed. Nothing was started. Open a new comparison to review current evidence.",
            "Non è stato possibile riconfermare la stessa prova mancante. Non è stato avviato nulla. Apri un nuovo confronto per verificare le prove correnti."),
        "comparison_can_retry" => T("The exact comparison did not return a result. You can explicitly retry once without repeating the evaluations.",
            "Il confronto esatto non ha restituito un risultato. Puoi riprovare una volta senza ripetere le valutazioni."),
        "comparison_unavailable" => T("The exact batch comparison is unavailable; no winner was inferred.",
            "Il confronto esatto del gruppo non è disponibile; nessun vincitore dedotto."),
        "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown" or "candidate_license_evidence_missing"
            or "candidate_license_metadata_changed" or "candidate_license_review_required"
            or "candidate_evaluation_reviewed_pin_changed" or "candidate_provenance_unavailable"
            or "evaluation_history_unavailable" or "server_stopping" or GeneralChatPublisherPipeline.EvaluationRefusal
                => CandidateEvaluationStartRejectionMessage(result),
        "AI paused by Gaming — Return to AI." => T("Gaming Mode is active. No run started.", "La modalità Gaming è attiva. Nessuna prova avviata."),
        "evaluation_busy" => T("Another evaluation is active. No run started.", "Un’altra valutazione è attiva. Nessuna prova avviata."),
        "evaluation_only_not_supported" => T("The same Core did not confirm evaluation-only support. No run requested.",
            "Lo stesso Core non ha confermato il supporto per la sola valutazione. Nessuna prova richiesta."),
        _ => T("The exact batch review changed. No new run was requested.", "La verifica esatta del gruppo è cambiata. Nessuna nuova prova richiesta.")
    };
}
