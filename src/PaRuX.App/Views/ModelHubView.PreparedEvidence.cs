using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class ModelHubView
    {
        private sealed record PreparedEvidenceReview(DiscoverSpeedTarget File, string PolicyDigest,
            WorkflowQueueIdentity Core, string? JobId, string? JobStatus, DateTime? CompletedUtc);
        private PreparedEvidenceReadLifetime? _preparedEvidenceRequest;
        private Button? _preparedEvidenceStopButton;
        private TextBlock? _preparedEvidenceStatus;
        private long _preparedEvidenceViewEpoch;
        private long _preparedEvidenceCardsEpoch;

        private void RetirePreparedEvidenceView()
        {
            _preparedEvidenceViewEpoch++;
            _preparedPairVisit = null;
            if (_preparedEvidenceStopButton is { } stop) stop.Visibility = Visibility.Collapsed;
            _preparedEvidenceStopButton = null;
            _preparedEvidenceRequest?.Retire();
            if (_preparedEvidenceStatus is { } current)
                current.Text = string.Empty;
            _preparedEvidenceStatus = null;
        }

        private PreparedEvidenceReview? GetPreparedEvidenceReview(string key)
        {
            if (!_isAdvancedMode || CorporateMode.IsActive || _catalogStale
                || _candidateUtilityPolicyUnavailable || _candidateUtilityPolicyMutationInFlight
                || _candidateEvaluationStartInFlight || _candidateIgnoreInFlight.Count > 0
                || _candidateUtilityPolicy is not { Configured: true, Readiness: "WellFormed", Policy: { } policy }
                || _candidateStatusRefreshFailures.Contains(key) || _candidateDownloadUnknown.Contains(key)
                || _candidateDownloadInFlight.Contains(key) || TryGetShortlistInventoryPeer() is not { } core)
                return null;
            // History survives Core restart. A terminal job is a fence when present, not a prerequisite.
            _candidateJobStatuses.TryGetValue(key, out var job);
            if (job is not null && (job.CandidateKey != key
                || !Guid.TryParseExact(job.JobId, "N", out Guid id) || id == Guid.Empty
                || job.CompletedUtc is not { Kind: DateTimeKind.Utc } completed
                || completed == default || completed < job.StartedUtc
                || NormalizeCandidateJobValue(job.Status) is not ("completed" or "failed" or "cancelled")))
                return null;
            var matches = _discoveryCatalog?.Candidates.Where(candidate => candidate.Key == key).Take(2).ToArray();
            if (matches is not { Length: 1 } || CandidateManagedFileName(matches[0]) is not { } fileName
                || !IsCandidatePinnedSourceValid(matches[0], fileName)
                || _downloadJobs.Any(download => IsActive(download)
                    && string.Equals(download.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                || ModelDiscoverPolicy.BindShortlistChallenger(matches[0], fileName, _managedModels) is not { } file)
                return null;
            // UI's latest terminal job is only an ownership fence. The response's two stages
            // may be from different runs and are not tied to this job ID.
            return new(file, CandidatePreparedEvaluationRead.Digest(policy), core, job?.JobId, job?.Status, job?.CompletedUtc);
        }

        private void AddPreparedEvidenceReview(StackPanel card, string candidateKey)
        {
            if (GetPreparedEvidenceReview(candidateKey) is not { } review) return;
            long cardEpoch = _preparedEvidenceCardsEpoch;
            var button = new Button { Content = StartItalian ? "Verifica prove salvate" : "Check saved evidence" };
            var cancel = new Button
            {
                Content = StartItalian ? "Annulla questa verifica" : "Cancel this check",
                Visibility = Visibility.Collapsed
            };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            AutomationProperties.SetAutomationId(cancel, "ModelHub_CandidatePreparedEvidenceCancel_" + candidateKey);
            AutomationProperties.SetAutomationId(button, "ModelHub_CandidatePreparedEvidence_" + candidateKey);
            AutomationProperties.SetAutomationId(status, "ModelHub_CandidatePreparedEvidenceStatus_" + candidateKey);
            AutomationProperties.SetHelpText(button, StartItalian
                ? "Controlla il file esatto e legge le prove storiche. Non avvia test o download."
                : "Checks the exact file and reads its historical evidence. Does not start tests or downloads.");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Unloaded += (_, _) =>
            {
                if (ReferenceEquals(_preparedEvidenceStatus, status)) RetirePreparedEvidenceView();
            };
            button.Click += async (_, _) => await ReviewPreparedEvidenceAsync(cardEpoch, review, button, cancel, status);
            card.Children.Add(button);
            card.Children.Add(cancel);
            card.Children.Add(status);
        }

        private async Task ReviewPreparedEvidenceAsync(long cardEpoch, PreparedEvidenceReview review,
            Button check, Button cancel, TextBlock status)
        {
            // No startup, refresh or polling path may dispatch this bounded byte read.
            if (_preparedPairVisit is not null || _preparedEvidenceRequest is not null || cardEpoch != _preparedEvidenceCardsEpoch
                || _refreshBusy || _activeTab != ModelHubTab.Text
                || !IsLoaded || Visibility != Visibility.Visible || !status.IsLoaded
                || GetPreparedEvidenceReview(review.File.CandidateKey) != review
                || _candidateUtilityPolicy?.Policy is not { } policy) return;

            if (_preparedEvidenceStatus is { } old) old.Text = string.Empty;
            _preparedEvidenceStatus = status;
            using var request = new PreparedEvidenceReadLifetime(
                _refreshCts?.Token ?? CancellationToken.None, TimeSpan.FromSeconds(32));
            _preparedEvidenceRequest = request;
            _preparedEvidenceStopButton = cancel;
            int generation = _refreshGeneration;
            long utilityState = _candidateUtilityStateVersion;
            long viewEpoch = _preparedEvidenceViewEpoch;
            bool OwnsView() => ReferenceEquals(_preparedEvidenceRequest, request)
                && ReferenceEquals(_preparedEvidenceStatus, status) && viewEpoch == _preparedEvidenceViewEpoch
                && cardEpoch == _preparedEvidenceCardsEpoch && !_refreshBusy
                && generation == _refreshGeneration && utilityState == _candidateUtilityStateVersion
                && IsLoaded && Visibility == Visibility.Visible && status.IsLoaded && _activeTab == ModelHubTab.Text
                && GetPreparedEvidenceReview(review.File.CandidateKey) == review;

            var selection = new CandidateUtilityComparisonRequest(review.File.CandidateKey, review.File.LocalFile.FileName)
            {
                ReviewedPublisherSha256 = review.File.Sha256,
                ReviewedPublisherSizeBytes = review.File.LocalFile.SizeBytes
            };
            status.Text = StartItalian ? "Verifica del file e delle prove salvate… Nessun test verrà avviato."
                : "Checking the file and saved evidence… No test will start.";
            string unavailable = StartItalian ? "Nessuna prova salvata confermata per questo file e questi criteri."
                : "No saved evidence could be confirmed for this file and these criteria.";
            string refreshCore = StartItalian ? "Core è cambiato o non è disponibile. Aggiorna Model Hub e riprova."
                : "Core changed or is unavailable. Refresh Model Hub and try again.";
            string CancelledOrUnavailable() => request.OwnerStopRequested
                ? StartItalian ? "Verifica annullata in Model Hub. Nessun risultato è stato accettato."
                    : "Check cancelled in Model Hub. No result was accepted."
                : unavailable;
            // This handler closes over this exact operation, not any later read on the same card.
            RoutedEventHandler stop = (_, _) =>
            {
                if (!request.TryStopFromOwner(OwnsView()) || !OwnsView()) return;
                cancel.IsEnabled = false;
                status.Text = StartItalian ? "Annullamento della richiesta…" : "Cancelling the request…";
            };
            cancel.Click += stop;
            check.IsEnabled = false;
            cancel.IsEnabled = true;
            cancel.Visibility = Visibility.Visible;
            try
            {
                DateTimeOffset requestedUtc = DateTimeOffset.UtcNow;
                CandidatePreparedEvaluationRead? read = await CandidateUtilityReadFence.ReadAsync(
                    ct => ModelDownloadClient.Current.ReadPreparedCandidateEvaluationAsync(selection, review.Core, ct),
                    request.Token, OwnsView);
                if (!OwnsView()) return;
                if (read is null || request.Token.IsCancellationRequested)
                {
                    status.Text = CancelledOrUnavailable();
                    return;
                }
                if (read.Status == "review_core_changed"
                    || PaRuXServerController.TryReadReviewedCoreIdentity() != review.Core)
                {
                    status.Text = refreshCore;
                    return;
                }
                status.Text = CandidatePreparedEvaluationPresentation.Match(read, review.File, policy,
                    requestedUtc, DateTimeOffset.UtcNow) is { } valid
                    ? CandidatePreparedEvaluationPresentation.Describe(valid, StartItalian, policy)
                    : read.Status switch
                    {
                        "gaming" => StartItalian ? "Verifica non disponibile in modalità Gaming." : "Check unavailable in Gaming Mode.",
                        "busy" => StartItalian ? "Core sta già verificando un file. Riprova tra poco." : "Core is already checking a file. Try again shortly.",
                        _ => unavailable
                    };
            }
            catch (Exception)
            {
                if (OwnsView()) status.Text = CancelledOrUnavailable();
            }
            finally
            {
                if (!OwnsView()) status.Text = string.Empty;
                cancel.Click -= stop;
                cancel.Visibility = Visibility.Collapsed;
                check.IsEnabled = true;
                if (ReferenceEquals(_preparedEvidenceStopButton, cancel))
                    _preparedEvidenceStopButton = null;
                // Keep single flight until the original HTTP request actually returns.
                _preparedEvidenceRequest = null;
            }
        }
    }
}
