using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Microsoft.UI.Xaml.Automation.Peers;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private sealed record PreparedPairOffer(PreparedEvidenceReview Prepared, GeneralChatCandidateReview Source);
    private object? _preparedPairVisit;

    private void AddPreparedEvidencePairReview()
    {
        if (!_isAdvancedMode || CorporateMode.IsActive || _catalogStale || _managedModels.Count < 2
            || _candidateUtilityPolicy is not { Configured: true, Readiness: "WellFormed", Policy: not null })
            return;
        long cards = _preparedEvidenceCardsEpoch;
        var panel = new StackPanel { Spacing = 5 };
        var trigger = new Button
        {
            Content = T("Review saved evidence for two files…", "Esamina le prove salvate di due file…"),
            MinHeight = 40
        };
        var cancel = new Button
        {
            Content = T("Cancel evidence review", "Annulla la verifica delle prove"),
            Visibility = Visibility.Collapsed
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        AutomationProperties.SetAutomationId(trigger, "ModelHub_PreparedPair");
        AutomationProperties.SetAutomationId(cancel, "ModelHub_PreparedPairCancel");
        AutomationProperties.SetAutomationId(status, "ModelHub_PreparedPairStatus");
        AutomationProperties.SetHelpText(trigger, T("Two independent historical checks. No evaluation or download.",
            "Due verifiche storiche indipendenti. Nessuna valutazione o download."));
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        trigger.Click += async (_, _) => await ReviewPreparedEvidencePairAsync(cards, trigger, cancel, status);
        status.Unloaded += (_, _) =>
        {
            if (ReferenceEquals(_preparedEvidenceStatus, status)) RetirePreparedEvidenceView();
        };
        panel.Children.Add(trigger);
        panel.Children.Add(cancel);
        panel.Children.Add(status);
        _candidates.Children.Add(panel);
    }

    private PreparedPairOffer? CapturePreparedPairOffer(string key) =>
        GetPreparedEvidenceReview(key) is { } prepared && GetCandidateManualChatReview(key) is { } source
        && source.File == prepared.File ? new(prepared, source) : null;

    private async Task ReviewPreparedEvidencePairAsync(long cards, Button trigger, Button cancel, TextBlock status)
    {
        if (_preparedPairVisit is not null || _preparedEvidenceRequest is not null || XamlRoot is not { } root
            || _candidateUtilityPolicy?.Policy is not { } policy || _discoveryCatalog is not { } catalog
            || TryGetShortlistInventoryPeer() is not { } core) return;
        long state = _candidateUtilityStateVersion;
        int refresh = _refreshGeneration;
        var visit = new object();
        bool OwnsVisit() => ReferenceEquals(_preparedPairVisit, visit) && !_refreshBusy && !_catalogStale
            && _isAdvancedMode && !CorporateMode.IsActive && _activeTab == ModelHubTab.Text
            && cards == _preparedEvidenceCardsEpoch && refresh == _refreshGeneration && state == _candidateUtilityStateVersion
            && IsLoaded && Visibility == Visibility.Visible && trigger.IsLoaded && status.IsLoaded
            && ReferenceEquals(root, XamlRoot) && ReferenceEquals(root, trigger.XamlRoot)
            && TryGetShortlistInventoryPeer() == core && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        string unavailable = T("No pair could be confirmed. Refresh Model Hub and reopen the review if needed.",
            "Non è stato possibile confermare la coppia. Se necessario, aggiorna il Centro modelli e riapri la verifica.");
        _preparedPairVisit = visit;
        if (!OwnsVisit()) { _preparedPairVisit = null; return; }
        if (_preparedEvidenceStatus is { } old) old.Text = string.Empty;
        _preparedEvidenceStatus = status;
        status.Text = string.Empty;
        trigger.IsEnabled = false;
        try
        {
            // No passive hashing or requests: bound the chooser to the already
            // listed installed names and capture only exact current reviewed rows.
            const int MaxOptions = 24;
            var names = _managedModels.Select(model => model.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var options = catalog.Candidates
                .Where(candidate => candidate.Disposition == "active" && CandidateManagedFileName(candidate) is { } name && names.Contains(name))
                .Select(candidate => CapturePreparedPairOffer(candidate.Key))
                .OfType<PreparedPairOffer>().Take(MaxOptions).ToArray();
            if (options.Length < 2)
            {
                status.Text = T("Two exact eligible installed Standard files are needed. No check was started.",
                    "Servono due file Standard esatti, installati e idonei. Nessuna verifica avviata.");
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Review two files’ saved evidence", "Esamina le prove salvate di due file"),
                PrimaryButtonText = T("Check both files", "Verifica entrambi i file"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_PreparedPairDialog");
            string[] labels = options.Select(option => option.Prepared.File.LocalFile.FileName
                + " · " + option.Prepared.File.RepoId).ToArray();
            ComboBox Pick(string label, string id)
            {
                var control = new ComboBox
                {
                    Header = label, ItemsSource = labels, SelectedIndex = -1,
                    MaxDropDownHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetAutomationId(control, id);
                return control;
            }
            var first = Pick(T("First installed file", "Primo file installato"), "ModelHub_PreparedPairFirst");
            var second = Pick(T("Second installed file", "Secondo file installato"), "ModelHub_PreparedPairSecond");
            var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var form = new StackPanel { Spacing = 6, Children =
            {
                new TextBlock
                {
                    Text = T("Choose two of up to 24 exact installed files. PaRuX checks existing saved records in order, within the 16 GiB combined and 32-second review limits. This does not start a model, download or change routing.",
                        "Scegli due tra un massimo di 24 file esatti già installati. PaRuX controlla in ordine le prove già salvate, entro 16 GiB complessivi e 32 secondi. Non avvia modelli o download e non cambia l’instradamento."),
                    TextWrapping = TextWrapping.Wrap
                },
                first, second, detail
            } };
            dialog.Content = new ScrollViewer { Content = form, MaxHeight = 390 };
            string digest = CandidatePreparedEvaluationRead.Digest(policy);
            string Pin(PreparedPairOffer item) => item.Prepared.File.LocalFile.FileName + " · " + item.Prepared.File.LocalFile.SizeBytes
                + " bytes\n" + T("Publisher revision: ", "Revisione del fornitore: ") + item.Prepared.File.Revision
                + "\nSHA-256: " + item.Prepared.File.Sha256;
            (CandidatePreparedEvidencePair? Pair, PreparedPairOffer? First, PreparedPairOffer? Second) Selected()
            {
                if (first.SelectedIndex < 0 || first.SelectedIndex >= options.Length
                    || second.SelectedIndex < 0 || second.SelectedIndex >= options.Length)
                    return default;
                var left = options[first.SelectedIndex];
                var right = options[second.SelectedIndex];
                if (left.Prepared.Core != core || right.Prepared.Core != core
                    || left.Prepared.PolicyDigest != digest || right.Prepared.PolicyDigest != digest)
                    return default;
                return (CandidatePreparedEvidencePair.Capture(left.Prepared.File, right.Prepared.File, core, digest), left, right);
            }
            void UpdatePicker()
            {
                var (pair, left, right) = Selected();
                dialog.IsPrimaryButtonEnabled = pair is not null && OwnsVisit();
                detail.Text = left is null || right is null ? string.Empty : pair is null
                    ? T("Choose distinct files within the combined 16 GiB limit.",
                        "Scegli file distinti entro il limite complessivo di 16 GiB.")
                    : Pin(left) + "\n\n" + Pin(right);
            }
            long chooserRevision = 0;
            void UpdateSelection() { chooserRevision++; UpdatePicker(); }
            first.SelectionChanged += (_, _) => UpdateSelection();
            second.SelectionChanged += (_, _) => UpdateSelection();
            UpdatePicker();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsVisit()) return;
            var (exact, reviewedFirst, reviewedSecond) = Selected();
            if (exact is null || reviewedFirst is null || reviewedSecond is null) return;
            long acceptedChooserRevision = chooserRevision;
            bool SameChoices() => OwnsVisit() && chooserRevision == acceptedChooserRevision
                && Selected() == (exact, reviewedFirst, reviewedSecond)
                && CapturePreparedPairOffer(exact.First.CandidateKey) == reviewedFirst
                && CapturePreparedPairOffer(exact.Second.CandidateKey) == reviewedSecond;
            if (!SameChoices() || _preparedEvidenceRequest is not null) return;

            using var request = new PreparedEvidenceReadLifetime(
                _refreshCts?.Token ?? CancellationToken.None, TimeSpan.FromSeconds(32));
            _preparedEvidenceRequest = request;
            _preparedEvidenceStopButton = cancel;
            bool OwnsRead() => ReferenceEquals(request, _preparedEvidenceRequest)
                && ReferenceEquals(status, _preparedEvidenceStatus) && SameChoices();
            RoutedEventHandler stop = (_, _) =>
            {
                if (request.TryStopFromOwner(OwnsRead()))
                    cancel.IsEnabled = false;
            };
            cancel.Click += stop;
            cancel.IsEnabled = true;
            cancel.Visibility = Visibility.Visible;
            status.Text = T("Checking saved evidence for the two exact files…", "Verifica delle prove salvate dei due file esatti…");
            try
            {
                var observations = await exact.ReadAsync(policy, OwnsRead,
                    (selection, peer, ct) => ModelDownloadClient.Current.ReadPreparedCandidateEvaluationAsync(selection, peer, ct),
                    request.Token);
                if (!OwnsRead())
                {
                    if (OwnsVisit() && ReferenceEquals(status, _preparedEvidenceStatus)) status.Text = unavailable;
                    return;
                }
                if (request.OwnerStopRequested)
                    status.Text = T("Review cancelled. No result was accepted.", "Verifica annullata. Nessun risultato accettato.");
                else if (observations is null || request.Token.IsCancellationRequested)
                    status.Text = unavailable;
                else
                {
                    string Row(PreparedPairOffer offer, CandidatePreparedEvaluation? observation) =>
                        observation is not null ? CandidatePreparedEvaluationPresentation.Describe(observation, StartItalian, policy)
                        : Pin(offer) + "\n" + T("No saved evidence could be confirmed.", "Non è stato possibile confermare prove salvate.");
                    status.Text = T("Separate saved observations. This is not a speed ranking, winner or recommendation.",
                        "Osservazioni storiche separate. Non sono una classifica di velocità, un vincitore o una raccomandazione.")
                        + "\n\n" + Row(reviewedFirst, observations.First) + "\n\n" + Row(reviewedSecond, observations.Second);
                }
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
            {
                if (OwnsRead())
                    status.Text = request.OwnerStopRequested
                        ? T("Review cancelled. No result was accepted.", "Verifica annullata. Nessun risultato accettato.")
                        : unavailable;
            }
            finally
            {
                cancel.Click -= stop;
                cancel.Visibility = Visibility.Collapsed;
                if (ReferenceEquals(_preparedEvidenceStopButton, cancel)) _preparedEvidenceStopButton = null;
                if (ReferenceEquals(_preparedEvidenceRequest, request)) _preparedEvidenceRequest = null;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (OwnsVisit()) status.Text = unavailable;
        }
        finally
        {
            if (!OwnsVisit()) status.Text = string.Empty;
            if (ReferenceEquals(_preparedPairVisit, visit)) _preparedPairVisit = null;
            trigger.IsEnabled = true;
        }
    }
}
