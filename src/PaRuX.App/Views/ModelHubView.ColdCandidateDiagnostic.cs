using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private CancellationTokenSource? _coldDiagnosticOperation;
    private ColdCandidateDiagnostic.Receipt? _coldDiagnosticReceipt;
    private ColdCandidateDiagnostic.Status? _coldDiagnosticStatus;
    private bool _coldDiagnosticStartUnconfirmed;
    private string? _coldDiagnosticPendingKey;
    private bool _coldDiagnosticStopUnconfirmed;
    private long _coldDiagnosticVisit;

    private void RetireColdDiagnosticView()
    {
        _coldDiagnosticVisit++;
        var operation = _coldDiagnosticOperation;
        _coldDiagnosticOperation = null;
        operation?.Cancel();
    }

    private bool ColdDiagnosticBlocksFileMutation(string candidateKey) =>
        (_coldDiagnosticStartUnconfirmed && _coldDiagnosticPendingKey == candidateKey)
        || (_coldDiagnosticReceipt?.File.CandidateKey == candidateKey && _coldDiagnosticStatus?.IsTerminal != true);

    private void AddColdCandidateDiagnostic(StackPanel card, string key, string fileName)
    {
        if (!_isAdvancedMode || CorporateMode.IsActive || _activeTab != ModelHubTab.Text
            || CurrentGeneralChatCandidateReview(key, fileName) is not { } review
            || TryGetShortlistInventoryPeer() is not { } peer) return;

        var panel = new StackPanel { Spacing = 6 };
        var start = new Button { Content = T("Cold-cache diagnostic…", "Diagnostica cache fredda…") };
        var check = new Button { Content = T("Check this diagnostic", "Controlla questa diagnostica") };
        var stop = new Button { Content = T("Stop this diagnostic", "Ferma questa diagnostica") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var history = new Button { Content = T("Review saved cold diagnostic", "Esamina la diagnostica a freddo salvata") };
        var historyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(start, "ModelHub_CandidateColdDiagnostic_" + key);
        AutomationProperties.SetAutomationId(check, "ModelHub_CandidateColdCheck_" + key);
        AutomationProperties.SetAutomationId(stop, "ModelHub_CandidateColdStop_" + key);
        AutomationProperties.SetAutomationId(status, "ModelHub_CandidateColdStatus_" + key);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetHelpText(start, T("Checks support on the running Core before offering a private diagnostic. Does not install models.",
            "Verifica il supporto del Core in esecuzione prima di proporre una diagnostica privata. Non installa modelli."));
        panel.Children.Add(start);
        panel.Children.Add(check);
        panel.Children.Add(stop);
        panel.Children.Add(status);
        AutomationProperties.SetAutomationId(history, "ModelHub_CandidateColdHistory_" + key);
        AutomationProperties.SetLiveSetting(historyStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(history);
        panel.Children.Add(historyStatus);
        card.Children.Add(panel);

        long visit = _coldDiagnosticVisit;
        ColdCandidateDiagnostic.Receipt? OwnReceipt() =>
            _coldDiagnosticReceipt is { } receipt && receipt.File == review.File && receipt.Peer == peer ? receipt : null;
        bool Owns(XamlRoot root) => _coldDiagnosticVisit == visit && _isAdvancedMode && !CorporateMode.IsActive
            && _activeTab == ModelHubTab.Text && IsLoaded && Visibility == Visibility.Visible && panel.IsLoaded
            && ReferenceEquals(XamlRoot, root) && ReferenceEquals(panel.XamlRoot, root)
            && TryGetShortlistInventoryPeer() == peer && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
        void UpdateButtons()
        {
            var recognized = OwnReceipt();
            start.IsEnabled = !_coldDiagnosticStartUnconfirmed
                && (_coldDiagnosticReceipt is null || _coldDiagnosticReceipt.Peer != peer
                    || _coldDiagnosticStatus?.IsTerminal == true);
            check.Visibility = recognized is null ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = recognized is not null && (_coldDiagnosticStatus is null || _coldDiagnosticStatus.IsRunning)
                && !_coldDiagnosticStopUnconfirmed ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateButtons();
        if (_coldDiagnosticStartUnconfirmed)
            status.Text = UnconfirmedColdStart();
        else if (OwnReceipt() is not null)
            status.Text = _coldDiagnosticStatus is { } saved ? DescribeColdDiagnostic(saved) : AcceptedColdDiagnostic();
        start.Click += async (_, _) => await ReviewAndStartAsync();
        check.Click += async (_, _) => await ReadOrStopAsync(false);
        stop.Click += async (_, _) => await ReadOrStopAsync(true);
        history.Click += async (_, _) => await ReviewSavedHistoryAsync();

        async Task ReviewSavedHistoryAsync()
        {
            if (_coldDiagnosticOperation is not null || XamlRoot is not { } root || !Owns(root)) return;
            int generation = _refreshGeneration;
            long reviewScope = _candidateUtilityStateVersion;
            using var operation = new CancellationTokenSource();
            _coldDiagnosticOperation = operation;
            bool Owned() => ReferenceEquals(_coldDiagnosticOperation, operation) && Owns(root);
            bool Current() => Owned() && !_refreshBusy && !_catalogStale && generation == _refreshGeneration
                && reviewScope == _candidateUtilityStateVersion
                && GeneralChatCandidateReview.Matches(review, CurrentGeneralChatCandidateReview(key, fileName));
            string unavailable = T("Saved diagnostic unavailable for this review. No run started.",
                "Diagnostica salvata non disponibile per questa verifica. Nessuna prova avviata.");
            try
            {
                if (!Current()) { if (Owned()) historyStatus.Text = unavailable; return; }
                history.IsEnabled = false;
                historyStatus.Text = T("Checking the retained result for this exact file…",
                    "Verifica dell’esito conservato per questo file esatto…");
                var diagnostic = new ColdCandidateDiagnostic(review, peer);
                var outcome = await diagnostic.ReadHistoryAsync(Current, PaRuXServerController.TryReadReviewedCoreIdentity,
                    ReadColdHistoryAsync, operation.Token);
                if (Owned()) historyStatus.Text = Current() && outcome is not null ? DescribeColdHistory(outcome) : unavailable;
            }
            catch (Exception) { if (Owned()) historyStatus.Text = unavailable; }
            finally
            {
                if (Owned()) history.IsEnabled = true;
                if (ReferenceEquals(_coldDiagnosticOperation, operation)) _coldDiagnosticOperation = null;
            }
        }

        async Task ReviewAndStartAsync()
        {
            if (!start.IsEnabled || _coldDiagnosticOperation is not null || XamlRoot is not { } root || !Owns(root))
                return;
            int generation = _refreshGeneration;
            long reviewScope = _candidateUtilityStateVersion;
            using var operation = new CancellationTokenSource();
            _coldDiagnosticOperation = operation;
            bool Owned() => ReferenceEquals(_coldDiagnosticOperation, operation) && Owns(root);
            bool Current() => Owned() && !_refreshBusy && !_catalogStale
                && generation == _refreshGeneration && reviewScope == _candidateUtilityStateVersion
                && !_candidateEvaluationStartInFlight && _candidateUtilityCompareInFlight.Count == 0
                && _candidateIgnoreInFlight.Count == 0
                && !_candidateJobStatuses.Any(pair => IsCandidateJobActive(pair.Value))
                && GeneralChatCandidateReview.Matches(review, CurrentGeneralChatCandidateReview(key, fileName));
            try
            {
                if (!Current()) return;
                status.Text = T("Checking support on the running Core…", "Verifica del supporto sul Core in esecuzione…");
                var capability = await MediaCheckpointsClient.SendReviewedAsync<ColdCandidateDiagnostic.Capability>(peer,
                    ColdCandidateDiagnostic.CapabilityPath, null, operation.Token, method: HttpMethod.Get,
                    maximumResponseBytes: 1024, timeout: TimeSpan.FromSeconds(5));
                if (!Current()) return;
                if (!capability.Supported)
                {
                    status.Text = T("This Core did not confirm cold diagnostic support. No run was requested.",
                        "Questo Core non ha confermato il supporto alla diagnostica a freddo. Nessuna prova richiesta.");
                    return;
                }

                var dialog = new ContentDialog
                {
                    XamlRoot = root, Title = T("Run one cold-cache diagnostic?", "Eseguire una diagnostica a cache fredda?"),
                    Content = new TextBlock
                    {
                        Text = T("Runs three requests in one private local runtime and occupies the same slot as normal Candidate evaluation. Uses AC power and memory and can take several minutes. No download, installation, ranking, promotion, or routing change.",
                            "Esegue tre richieste in un runtime locale privato e occupa lo stesso slot della valutazione normale. Richiede alimentazione da rete, usa memoria e può impiegare alcuni minuti. Nessun download, installazione, classifica, promozione o cambio di instradamento.")
                            + "\n\n" + fileName + "\n" + T("Publisher revision: ", "Revisione del publisher: ") + review.File.Revision
                            + "\nSHA-256: " + review.File.Sha256,
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = T("Run once", "Esegui una volta"), CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(dialog, "ModelHub_CandidateColdReview_" + key);
                ContentDialogResult consent = await dialog.ShowAsync();
                if (!Current()) return;
                if (consent != ContentDialogResult.Primary)
                {
                    status.Text = T("No diagnostic was requested.", "Nessuna diagnostica richiesta.");
                    return;
                }

                var diagnostic = new ColdCandidateDiagnostic(review, peer);
                var result = await diagnostic.StartAsync(capability, true, Current,
                    PaRuXServerController.TryReadReviewedCoreIdentity, () =>
                    {
                        _coldDiagnosticStartUnconfirmed = true;
                        _coldDiagnosticPendingKey = key;
                        status.Text = T("Waiting for Core to confirm the private run…", "In attesa che Core confermi la prova privata…");
                    }, StartColdDiagnosticAsync, operation.Token);
                if (!Owned()) return;
                if (result?.Receipt is { } receipt)
                {
                    _coldDiagnosticStartUnconfirmed = false;
                    _coldDiagnosticPendingKey = null;
                    _coldDiagnosticStopUnconfirmed = false;
                    _coldDiagnosticReceipt = receipt;
                    _coldDiagnosticStatus = null;
                    status.Text = AcceptedColdDiagnostic();
                }
                else if (result?.KnownRefusal is { } refusal)
                {
                    _coldDiagnosticStartUnconfirmed = false;
                    _coldDiagnosticPendingKey = null;
                    status.Text = refusal switch
                    {
                        "evaluation_busy" => T("No run started. Another evaluation occupies the private slot.",
                            "Nessuna prova avviata. Lo slot privato è occupato da un’altra valutazione."),
                        "AI paused by Gaming — Return to AI." => T("No run started. Leave Gaming Mode first.",
                            "Nessuna prova avviata. Esci prima dalla modalità Gaming."),
                        _ => CandidateEvaluationStartRejectionMessage(refusal)
                    };
                }
                else status.Text = _coldDiagnosticStartUnconfirmed ? UnconfirmedColdStart()
                    : T("The review changed. No diagnostic was requested.", "La verifica è cambiata. Nessuna diagnostica richiesta.");
            }
            catch (Exception)
            {
                if (Owned()) status.Text = _coldDiagnosticStartUnconfirmed ? UnconfirmedColdStart()
                    : T("Support could not be verified. No diagnostic was requested.",
                        "Impossibile verificare il supporto. Nessuna diagnostica richiesta.");
            }
            finally
            {
                if (Owned()) UpdateButtons();
                if (ReferenceEquals(_coldDiagnosticOperation, operation)) _coldDiagnosticOperation = null;
            }
        }

        async Task ReadOrStopAsync(bool cancel)
        {
            if (_coldDiagnosticOperation is not null || OwnReceipt() is not { } exact || XamlRoot is not { } root
                || !Owns(root) || cancel && (_coldDiagnosticStopUnconfirmed
                    || _coldDiagnosticStatus is not null && !_coldDiagnosticStatus.IsRunning)) return;
            using var operation = new CancellationTokenSource();
            _coldDiagnosticOperation = operation;
            bool Current() => ReferenceEquals(_coldDiagnosticOperation, operation) && Owns(root)
                && exact == OwnReceipt()
                && CurrentGeneralChatCandidateReview(key, fileName)?.File == exact.File;
            try
            {
                if (!Current()) return;
                if (cancel) _coldDiagnosticStopUnconfirmed = true;
                var response = await ColdCandidateDiagnostic.ReadOrStopAsync(exact, cancel, Current,
                    PaRuXServerController.TryReadReviewedCoreIdentity, ReadColdDiagnosticAsync, operation.Token);
                if (!Current()) return;
                if (response is null) { status.Text = UnavailableColdStatus(cancel); return; }
                _coldDiagnosticStatus = response;
                _coldDiagnosticStopUnconfirmed = false;
                status.Text = DescribeColdDiagnostic(response);
            }
            catch (Exception) { if (Current()) status.Text = UnavailableColdStatus(cancel); }
            finally
            {
                if (Current()) UpdateButtons();
                if (ReferenceEquals(_coldDiagnosticOperation, operation)) _coldDiagnosticOperation = null;
            }
        }
    }

    private static Task<ColdCandidateDiagnostic.StartReply> StartColdDiagnosticAsync(WorkflowQueueIdentity peer,
        string key, ColdCandidateDiagnostic.StartRequest request, CancellationToken ct) =>
        MediaCheckpointsClient.SendReviewedAsync<ColdCandidateDiagnostic.StartReply>(peer,
            "/api/v1/models/discovery/" + Uri.EscapeDataString(key) + "/evaluation-jobs", request, ct,
            maximumResponseBytes: 4096, timeout: TimeSpan.FromSeconds(15),
            readResponse: ColdCandidateDiagnostic.ReadStartReplyAsync);

    private static Task<ColdCandidateDiagnostic.Status> ReadColdDiagnosticAsync(WorkflowQueueIdentity peer,
        string route, bool stop, CancellationToken ct) =>
        MediaCheckpointsClient.SendReviewedAsync<ColdCandidateDiagnostic.Status>(peer, route, null, ct,
            method: stop ? HttpMethod.Post : HttpMethod.Get, maximumResponseBytes: 4096, timeout: TimeSpan.FromSeconds(10));

    private static Task<CandidateColdHistoryResponse> ReadColdHistoryAsync(WorkflowQueueIdentity peer, string key,
        CandidateColdHistoryRequest request, CancellationToken ct) =>
        MediaCheckpointsClient.SendReviewedAsync<CandidateColdHistoryResponse>(peer,
            "/api/v1/models/discovery/" + Uri.EscapeDataString(key) + "/cold-diagnostic-receipt", request, ct,
            maximumResponseBytes: 2048, timeout: TimeSpan.FromSeconds(35), readResponse: ColdCandidateDiagnostic.ReadHistoryReplyAsync);

    private static string DescribeColdHistory(CandidateColdHistoryResponse value)
    {
        if (value is { Outcome: "retained_receipt", Observation: { } entry })
        {
            string observation = entry.CacheOutcome switch
            {
                "ColdObserved" => T("All three requests reported zero reused prompt tokens and matching prompt counts.",
                    "Tutte e tre le richieste hanno riportato zero token del prompt riutilizzati e conteggi coerenti."),
                "ReuseObserved" => T("The diagnostic recorded some reused prompt tokens.",
                    "La diagnostica ha rilevato alcuni token del prompt riutilizzati."),
                "NotCompleted" => T("The retained attempt did not complete.", "La prova conservata non è stata completata."),
                _ => T("The retained result could not confirm cold cache.", "L’esito conservato non ha confermato la cache fredda.")
            };
            return T("Saved diagnostic (UTC): ", "Diagnostica salvata (UTC): ") + entry.RecordedUtc.ToString("u") + "\n"
                + observation + " " + T("Historical only. No current speed, ranking or runtime was verified.",
                    "Solo storico. Non verifica velocità, classifica o runtime attuali.");
        }

        return value.Outcome switch
        {
            "no_retained_receipt" => T("No diagnostic was retained for this exact reviewed file.",
                "Non è stata conservata una diagnostica per questo file esatto."),
            "reviewed_file_changed" => T("The reviewed file or its publisher evidence changed. Refresh Model Hub.",
                "Il file esaminato o i dati del publisher sono cambiati. Aggiorna il Centro modelli."),
            "history_unavailable" => T("The saved diagnostic could not be verified.", "Impossibile verificare la diagnostica salvata."),
            _ => T("Diagnostic review is unavailable now. No run started.",
                "La verifica della diagnostica non è disponibile ora. Nessuna prova avviata.")
        };
    }

    private static string AcceptedColdDiagnostic() => T("Private diagnostic accepted. Check this exact run here.",
        "Diagnostica privata accettata. Controlla qui questa prova esatta.");
    private static string UnconfirmedColdStart() => T("Core did not confirm the start. A diagnostic may be active; no request will be retried.",
        "Core non ha confermato l’avvio. Una diagnostica potrebbe essere attiva; la richiesta non verrà ripetuta.");
    private static string UnavailableColdStatus(bool stop) => stop
        ? T("Stop was not confirmed. Check this exact diagnostic before requesting Stop again.",
            "Arresto non confermato. Controlla questa diagnostica prima di richiedere un altro arresto.")
        : T("This diagnostic’s exact status was not available on its original Core.",
            "Lo stato esatto della diagnostica non è disponibile sul Core di origine.");

    private static string DescribeColdDiagnostic(ColdCandidateDiagnostic.Status value) => value.State switch
    {
        "Running" => T("Private cold-cache diagnostic running.", "Diagnostica privata a cache fredda in corso."),
        "Cancelling" => T("Stop requested for this diagnostic.", "Arresto richiesto per questa diagnostica."),
        "Cancelled" => T("Diagnostic stopped. No cold result.", "Diagnostica arrestata. Nessun esito a freddo."),
        "Completed" when value.CacheOutcome == "ColdObserved" => T(
            "Receipt: zero reused prompt tokens and matching prompt counts in all 3 runs. This is not a ranking result.",
            "Ricevuta: zero token del prompt riutilizzati e conteggi coerenti in tutte e 3 le prove. Non è un risultato di classifica."),
        "Completed" when value.CacheOutcome == "ReuseObserved" => T(
            "Receipt inconclusive for cold cache: some prompt tokens were reused. No ranking result.",
            "Ricevuta non conclusiva per la cache fredda: alcuni token del prompt sono stati riutilizzati. Nessun risultato di classifica."),
        "Completed" => T("Receipt inconclusive: Core did not confirm all cold-cache observations. No ranking result.",
            "Ricevuta non conclusiva: Core non ha confermato tutte le osservazioni a cache fredda. Nessun risultato di classifica."),
        _ => T("Diagnostic did not complete. No cold result.", "Diagnostica non completata. Nessun esito a freddo.")
    };
}
