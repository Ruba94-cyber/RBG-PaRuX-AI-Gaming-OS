using System;
using System.Collections.Generic;
using System.Linq;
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
    private StackPanel? _simpleTrendingPanel;
    private TextBlock? _simpleTrendingResult;
    private CancellationTokenSource? _simpleTrendingOperation;

    private StackPanel BuildSimpleTrendingReview()
    {
        var panel = new StackPanel { Spacing = 4 };
        var button = new Button
        {
            Content = T("Compare saved Trending Chat measurements…", "Confronta misure Chat salvate dalle Tendenze…"),
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_Start_CompareSavedTrending");
        button.Click += async (_, _) => await ReviewSimpleTrendingAsync(button);
        panel.Children.Add(button);
        var otherInstalled = new Button
        {
            Content = T("Compare other installed Chat models…", "Confronta altri modelli Chat installati…"),
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(otherInstalled, "ModelHub_Start_CompareOtherInstalledChat");
        otherInstalled.Click += async (_, _) => await ReviewSimpleTrendingAsync(otherInstalled, otherInstalled: true);
        panel.Children.Add(otherInstalled);
        panel.Children.Add(BuildSimpleEvaluationButton());
        _simpleTrendingResult = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(_simpleTrendingResult);
        return _simpleTrendingPanel = panel;
    }

    private void RetireSimpleTrendingReview()
    {
        var running = _simpleTrendingOperation;
        _simpleTrendingOperation = null;
        running?.Cancel();
        if (_simpleTrendingResult is not null) _simpleTrendingResult.Text = string.Empty;
        RetireSimpleEvaluation();
    }

    private async Task ReviewSimpleTrendingAsync(Button source, SimpleEvaluationComparison? completed = null,
        bool otherInstalled = false)
    {
        if ((otherInstalled && completed is not null) || _simpleEvaluationOperation is not null || _simpleTrendingOperation is not null || XamlRoot is not { } root || _simpleTrendingResult is not { } result)
            return;
        bool OwnsStart() => !_isAdvancedMode && !CorporateMode.IsActive && _activeTab == ModelHubTab.Start
            && IsLoaded && Visibility == Visibility.Visible && source.IsLoaded && ReferenceEquals(root, XamlRoot)
            && ReferenceEquals(root, source.XamlRoot)
            && (!otherInstalled || (ReferenceEquals(result, _simpleTrendingResult)
                && _simpleTrendingPanel?.Children.Contains(source) == true));
        if (!OwnsStart()) return;
        result.Text = string.Empty;
        if (_refreshBusy || _catalogStale || TryGetShortlistInventoryPeer() is not { } peer
            || PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
        {
            result.Text = T("Comparison unavailable. Refresh Model Hub with the same local Core running.",
                "Confronto non disponibile. Aggiorna il Centro modelli con lo stesso Core locale in esecuzione.");
            return;
        }

        var observedGeneration = _refreshGeneration;
        bool OwnsCompletedStatus() => completed is null || ReferenceEquals(completed, _simpleEvaluationComparison)
            && completed.Receipt == _simpleEvaluationReceipt && completed.Receipt.Peer == peer;
        if (!OwnsCompletedStatus()) return;
        var offered = completed is null
            ? otherInstalled
                ? SimpleTrendingReview.CaptureOtherInstalledOptions(_discoveryCatalog, DateTime.UtcNow, peer,
                    GetCandidateManualChatReview)
                : SimpleTrendingReview.CaptureBatchOptions(_discoveryCatalog, DateTime.UtcNow, peer, GetCandidateManualChatReview)
            : SimpleTrendingReview.CaptureEvaluatedFile(_discoveryCatalog, DateTime.UtcNow, peer,
                completed.File, GetCandidateManualChatReview);
        if (offered is null)
        {
            result.Text = completed is null
                ? otherInstalled
                    ? T("No other installed Standard Chat file has a current verified publisher listing. No comparison was made.",
                        "Nessun altro file Chat Standard installato ha una scheda verificata e attuale. Nessun confronto eseguito.")
                    : T("No current installed Standard shortlist from Trending. No comparison was made.",
                        "Nessuna selezione Standard installata dalle Tendenze correnti. Nessun confronto eseguito.")
                : T("The evaluated file or its Trending observation is no longer current. No comparison was made.",
                    "Il file valutato o la sua osservazione tra le Tendenze non è più attuale. Nessun confronto eseguito.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _simpleTrendingOperation = operation;
        bool OwnsOperation() => OwnsStart() && ReferenceEquals(operation, _simpleTrendingOperation);
        SimpleTrendingReview? selectedReview = null;
        bool ReviewCurrent() => selectedReview is not null && OwnsOperation() && OwnsCompletedStatus() && !_refreshBusy && !_catalogStale
            && _refreshGeneration == observedGeneration && TryGetShortlistInventoryPeer() == selectedReview.Peer
            && PaRuXServerController.TryReadReviewedCoreIdentity() == selectedReview.Peer
            && selectedReview.Matches(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview);

        string unavailable = T("Comparison unavailable: the reviewed models or conditions changed.",
            "Confronto non disponibile: i modelli o le condizioni esaminati sono cambiati.");
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Compare existing local measurements", "Confronta misure locali esistenti"),
                PrimaryButtonText = T("Compare", "Confronta"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, otherInstalled
                ? "ModelHub_Start_OtherInstalledChatReview" : "ModelHub_Start_SavedTrendingReview");
            Func<SimpleTrendingReview?> reviewedSelection;
            string description = T("Compare the selected exact installed files against the currently verified reference. This does not start an evaluation, choose a model for Chat, download anything or change routing.",
                "Confronta i file installati selezionati con il riferimento verificato al momento. Non avvia valutazioni, non sceglie un modello per la chat, non scarica nulla e non cambia l’instradamento.");
            if (otherInstalled)
                description += "\n\n" + T(
                    "Shows up to six eligible non-Trending files with publisher evidence from the past 24 hours. Measurements are saved results, not a live benchmark.",
                    "Mostra fino a sei file idonei fuori dalle Tendenze con dati verificati del publisher delle ultime 24 ore. Le misure sono salvate, non un benchmark dal vivo.");
            if (completed is null)
                reviewedSelection = BuildSavedTrendingPicker(dialog, offered, description);
            else
            {
                dialog.Content = new TextBlock
                {
                    Text = string.Join("\n", offered.Labels) + "\n" + offered.ObservedUtc.ToString("u")
                        + "\n" + T("Evaluation completed: ", "Valutazione completata: ") + completed.CompletedUtc.ToString("u")
                        + "\n" + T("Publisher revision: ", "Revisione del publisher: ") + completed.File.File.Revision
                        + "\n\n" + description,
                    TextWrapping = TextWrapping.Wrap
                };
                reviewedSelection = () => offered;
            }
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsOperation()) return;
            var review = reviewedSelection();
            selectedReview = review;
            if (review is null || !ReviewCurrent()) { result.Text = unavailable; return; }
            result.Text = T("Checking existing measurements…", "Verifica delle misure esistenti…");
            Task<CandidateMeasuredShortlistRead> ReadComparison(
                IReadOnlyList<CandidateUtilityComparisonRequest> requests,
                CancellationToken cancel) => ModelDownloadClient.Current.ReadMeasuredShortlistAsync(requests, review.Peer,
                    cancel, trending: review.IsTrending);
            string? summary = completed is null
                ? await review.CompareAsync(true, ReviewCurrent, ReadComparison, StartItalian, operation.Token)
                : await completed.CompareAsync(true, review, ReviewCurrent,
                    ct => ReadSimpleEvaluationStatusAsync(completed.Receipt, ct), ReadComparison, StartItalian, operation.Token);
            if (OwnsOperation()) result.Text = ReviewCurrent() && summary is not null ? summary : unavailable;
        }
        catch (Exception)
        {
            if (OwnsOperation()) result.Text = unavailable;
        }
        finally
        {
            if (ReferenceEquals(_simpleTrendingOperation, operation)) _simpleTrendingOperation = null;
        }
    }

    private Func<SimpleTrendingReview?> BuildSavedTrendingPicker(ContentDialog dialog, SimpleTrendingReview offered, string description)
    {
        string[] labels = offered.Labels.ToArray();
        var first = new ComboBox
        {
            Header = T("First file", "Primo file"), ItemsSource = labels,
            SelectedIndex = offered.IsTrending && labels.Length == 1 ? 0 : -1,
            MaxDropDownHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var second = new ComboBox
        {
            Header = T("Second file (optional)", "Secondo file (facoltativo)"),
            ItemsSource = new[] { T("No second file", "Nessun secondo file") }.Concat(labels).ToArray(),
            SelectedIndex = 0, MaxDropDownHeight = 220, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(first, offered.IsTrending
            ? "ModelHub_Start_SavedTrendingFirstFile" : "ModelHub_Start_OtherInstalledChatFirstFile");
        AutomationProperties.SetAutomationId(second, offered.IsTrending
            ? "ModelHub_Start_SavedTrendingSecondFile" : "ModelHub_Start_OtherInstalledChatSecondFile");
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap }, first }
        };
        if (labels.Length > 1) panel.Children.Add(second);
        panel.Children.Add(details);
        dialog.Content = panel;

        (int First, int Second) CurrentIndices() => (first.SelectedIndex, second.SelectedIndex);
        SimpleTrendingReview? ReadSelection((int First, int Second) indices) => indices.First >= 0 && indices.Second >= 0
            ? offered.Select(indices.Second == 0 ? [indices.First] : [indices.First, indices.Second - 1])
            : null;

        string Pin(GeneralChatCandidateReview row) => row.File.RepoId + " · " + row.File.LocalFile.FileName
            + "\n" + T("Publisher revision: ", "Revisione del publisher: ") + row.File.Revision + "\nSHA-256: " + row.File.Sha256
            + (offered.IsTrending ? string.Empty : "\n" + row.CandidateObservedUtc.ToString("u"));
        void Update()
        {
            var selected = ReadSelection(CurrentIndices());
            dialog.IsPrimaryButtonEnabled = selected is not null;
            details.Text = selected?.ReviewedAt(0) is { } one
                ? Pin(one) + (selected.ReviewedAt(1) is { } two ? "\n\n" + Pin(two) : string.Empty)
                    + (offered.IsTrending ? "\n\n" + offered.ObservedUtc.ToString("u") : string.Empty)
                : T("Choose one file, or two different files.", "Scegli un file oppure due file diversi.");
        }
        (int First, int Second)? confirmed = null;
        void SelectionChanged()
        {
            confirmed = null; // A later selection, even A → B → A, needs a fresh click.
            Update();
        }
        first.SelectionChanged += (_, _) => SelectionChanged();
        second.SelectionChanged += (_, _) => SelectionChanged();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var indices = CurrentIndices();
            confirmed = ReadSelection(indices) is not null ? indices : null;
            args.Cancel = confirmed is null;
        };
        Update();
        return () => confirmed is { } indices && indices == CurrentIndices() ? ReadSelection(indices) : null;
    }

}
