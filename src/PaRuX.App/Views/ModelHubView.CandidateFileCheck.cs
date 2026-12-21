using System;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class ModelHubView
    {
        private bool _candidateLocalFileCheckInFlight;

        private void AddReviewedCandidateFileCheck(StackPanel card, GeneralChatCandidateReview review, WorkflowQueueIdentity peer)
        {
            long scope = _candidateUtilityStateVersion;
            object visit = _measuredShortlistVisit.Capture();
            AddInstalledCandidateFileCheck(card, review, peer, "ModelHub_CandidateCheckLocalFile_",
                () => _isAdvancedMode && scope == _candidateUtilityStateVersion
                    && _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text),
                () => TryGetShortlistInventoryPeer() == peer && GetCandidateManualChatReview(review.File.CandidateKey) == review);
        }

        private void AddInstalledCandidateFileCheck(StackPanel card, GeneralChatCandidateReview review, WorkflowQueueIdentity peer,
            string automationIdPrefix, Func<bool> ownsView, Func<bool> currentReviewedFile, Func<bool>? extraBusy = null)
        {
            var button = new Button
            {
                Content = WrappedCardActionLabel(T("Check installed file integrity", "Verifica l’integrità del file installato")),
                MinHeight = 40,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            string key = review.File.CandidateKey;
            AutomationProperties.SetAutomationId(button, automationIdPrefix + key);
            AutomationProperties.SetName(button, T("Check installed file integrity", "Verifica l’integrità del file installato"));
            AutomationProperties.SetHelpText(button, T(
                "Reads one installed file. Does not download, run, choose, or promote a model.",
                "Legge un file installato. Non scarica, avvia, seleziona o promuove alcun modello."));
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
            bool OwnsCard() => button.IsLoaded && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(button.XamlRoot, XamlRoot) && button.XamlRoot is not null && ownsView();
            bool CurrentReview() => OwnsCard() && currentReviewedFile() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;

            button.Click += async (_, _) =>
            {
                if (!OwnsCard()) return;
                if (_candidateLocalFileCheckInFlight || _discoverUseInFlight || extraBusy?.Invoke() == true) { Show("busy"); return; }
                if (!CurrentReview()) { Show("changed"); return; }
                _candidateLocalFileCheckInFlight = true;
                button.IsEnabled = false;
                using var lifetime = new CancellationTokenSource();
                RoutedEventHandler cancel = (_, _) => lifetime.Cancel();
                button.Unloaded += cancel;
                Show("reading");
                try
                {
                    var target = review.File;
                    string status = await MediaCheckpointsClient.SendReviewedAsync<string>(
                        peer, "/api/v1/models/candidate-utility/check-local-file", new
                        {
                            candidateKey = key,
                            managedFileName = target.LocalFile.FileName,
                            reviewedPublisherSha256 = target.Sha256,
                            reviewedPublisherSizeBytes = target.LocalFile.SizeBytes
                        }, lifetime.Token, maximumResponseBytes: CandidateManualChatReview.MaximumFileCheckResponseBytes,
                        timeout: TimeSpan.FromSeconds(35), readResponse: CandidateManualChatReview.ReadFileCheckReplyAsync);
                    Show(!lifetime.IsCancellationRequested && CurrentReview() ? status : "changed");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Show(CurrentReview() ? "unavailable" : "changed");
                }
                finally
                {
                    button.Unloaded -= cancel;
                    _candidateLocalFileCheckInFlight = false;
                    if (OwnsCard()) button.IsEnabled = true;
                }
            };
            card.Children.Add(button);
            card.Children.Add(result);

            void Show(string status)
            {
                if (!OwnsCard()) return;
                result.Text = status switch
                {
                    "reading" => T("Reading the installed file…", "Lettura del file installato…"),
                    "matched" => T("The bytes read matched the recorded publisher SHA-256. This does not verify a runtime load.",
                        "I dati letti corrispondono allo SHA-256 del publisher registrato. Questo non verifica il caricamento nel runtime."),
                    "mismatch" => T("The bytes read did not match the recorded publisher SHA-256. Review this file before using it.",
                        "I dati letti non corrispondono allo SHA-256 del publisher registrato. Verifica il file prima di usarlo."),
                    "changed" => T("This review changed. Refresh Model Hub before checking again.",
                        "Questa verifica non è più attuale. Aggiorna il Centro modelli prima di riprovare."),
                    "busy" => T("A local evidence check is already running. Try again when it finishes.",
                        "È già in corso una verifica locale. Riprova quando è terminata."),
                    "gaming" => T("The check did not finish in Gaming. Return to AI before retrying.",
                        "Verifica non completata in modalità Gaming. Torna all’IA prima di riprovare."),
                    "timed_out" => T("The file could not be checked within the time limit. Its integrity is unconfirmed.",
                        "Impossibile verificare il file entro il limite di tempo. La sua integrità non è confermata."),
                    _ => T("File integrity is unconfirmed. No model or selection was changed.",
                        "Integrità del file non confermata. Nessun modello o selezione modificati.")
                };
                result.Visibility = Visibility.Visible;
            }
        }

    }
}
