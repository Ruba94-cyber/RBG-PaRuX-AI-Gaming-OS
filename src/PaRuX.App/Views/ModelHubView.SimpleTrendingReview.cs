using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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
            Content = T("Compare saved Chat measurements…", "Confronta misure Chat salvate…"),
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_Start_CompareSavedTrending");
        button.Click += async (_, _) => await ReviewSimpleTrendingAsync(button);
        panel.Children.Add(button);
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

    private async Task ReviewSimpleTrendingAsync(Button source)
    {
        if (_simpleEvaluationOperation is not null || _simpleTrendingOperation is not null || XamlRoot is not { } root || _simpleTrendingResult is not { } result)
            return;
        bool OwnsStart() => !_isAdvancedMode && !CorporateMode.IsActive && _activeTab == ModelHubTab.Start
            && IsLoaded && Visibility == Visibility.Visible && source.IsLoaded && ReferenceEquals(root, XamlRoot)
            && ReferenceEquals(root, source.XamlRoot);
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
        var review = SimpleTrendingReview.Capture(_discoveryCatalog, DateTime.UtcNow, peer, GetCandidateManualChatReview);
        if (review is null)
        {
            result.Text = T("No current installed Standard shortlist from Trending. No comparison was made.",
                "Nessuna selezione Standard installata dalle Tendenze correnti. Nessun confronto eseguito.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _simpleTrendingOperation = operation;
        bool OwnsOperation() => OwnsStart() && ReferenceEquals(operation, _simpleTrendingOperation);
        bool ReviewCurrent() => OwnsOperation() && !_refreshBusy && !_catalogStale
            && _refreshGeneration == observedGeneration && TryGetShortlistInventoryPeer() == review.Peer
            && PaRuXServerController.TryReadReviewedCoreIdentity() == review.Peer
            && review.Matches(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview);

        string unavailable = T("Comparison unavailable: the reviewed models or conditions changed.",
            "Confronto non disponibile: i modelli o le condizioni esaminati sono cambiati.");
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Compare existing local measurements", "Confronta misure locali esistenti"),
                Content = new TextBlock
                {
                    Text = string.Join("\n", review.Labels) + "\n" + review.ObservedUtc.ToString("u") + "\n\n"
                        + T("Compare these exact installed files against the currently verified reference. This does not start an evaluation, choose a model for Chat, download anything or change routing.",
                            "Confronta questi file installati con il riferimento verificato al momento. Non avvia valutazioni, non sceglie un modello per la chat, non scarica nulla e non cambia l’instradamento."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = T("Compare", "Confronta"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_Start_SavedTrendingReview");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsOperation()) return;
            if (!ReviewCurrent()) { result.Text = unavailable; return; }
            result.Text = T("Checking existing measurements…", "Verifica delle misure esistenti…");
            string? summary = await review.CompareAsync(true, ReviewCurrent,
                (requests, cancel) => ModelDownloadClient.Current.ReadMeasuredShortlistAsync(requests, review.Peer, cancel,
                    trending: true), StartItalian, operation.Token);
            if (OwnsOperation()) result.Text = summary ?? unavailable;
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
}
