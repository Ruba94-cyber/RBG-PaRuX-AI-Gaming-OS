using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;
using PaRuX.Contracts;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private long _measuredDiscoverSearchRevision;

    private Button BuildMeasuredFileDiscoverHandoff(DiscoverSpeedTarget target, WorkflowQueueIdentity peer)
    {
        var button = new Button
        {
            Content = T("Show this file in Discover", "Mostra questo file in Scopri"),
            MinHeight = 36,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(button, "ModelHub_MeasuredFileInDiscover_" + target.CandidateKey);
        AutomationProperties.SetHelpText(button, T("Shows the exact file and its existing speed check. Does not start a check.",
            "Mostra il file esatto e il controllo della velocità già disponibile. Non avvia il controllo."));
        object reviewVisit = _measuredShortlistVisit.Capture();
        long utilityVersion = _candidateUtilityStateVersion;
        button.Click += (_, _) => ShowMeasuredFileInDiscover(target, peer, reviewVisit, utilityVersion, button);
        return button;
    }

    private void ShowMeasuredFileInDiscover(DiscoverSpeedTarget target, WorkflowQueueIdentity peer,
        object reviewVisit, long utilityVersion, Button button)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || CorporateMode.IsActive || _refreshBusy
            || _candidateUtilityStateVersion != utilityVersion || !button.IsLoaded
            || XamlRoot is not { } root || !ReferenceEquals(button.XamlRoot, root)
            || !_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)
            || !OwnsReviewedPairPeer(peer) || GetPinnedShortlistChallenger(target.CandidateKey) != target) return;

        // This text change filters the locally rendered catalogue only. The provider search
        // requires its distinct button; no speed check or benchmark is dispatched here.
        _discoverFilter = DiscoverTask.Chat;
        _discoverSearch.Text = target.LocalFile.FileName;
        ShowHubTab(ModelHubTab.Discover);

        object discoverVisit = _discoverOnlineVisit;
        string query = target.LocalFile.FileName;
        long searchRevision = _measuredDiscoverSearchRevision;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!OwnsDiscoverOnlineView() || _refreshBusy || !ReferenceEquals(XamlRoot, root)
                || !ReferenceEquals(_discoverOnlineVisit, discoverVisit)
                || _measuredDiscoverSearchRevision != searchRevision
                || !string.Equals(_discoverSearch.Text, query, StringComparison.Ordinal)
                || _discoverFilter is not (null or DiscoverTask.Chat)) return;

            DiscoverCardView[] exact = _discoverCards.Values.Where(card => card.SpeedTarget == target
                && CurrentDiscoverSpeedTarget(card.Entry) == target
                && ReviewedDiscoverInventoryPeer(card.Entry) == peer).Take(2).ToArray();
            if (exact.Length != 1 || !OwnsReviewedPairPeer(peer))
            {
                _discoverStatus.Text = T("The exact installed file is not available for speed review. Refresh Model Hub.",
                    "Il file installato esatto non è disponibile per verificare la velocità. Aggiorna il Centro modelli.");
                return;
            }
            exact[0].Root.StartBringIntoView();
            if (exact[0].CheckSpeed.IsEnabled && exact[0].CheckSpeed.Visibility == Visibility.Visible)
                exact[0].CheckSpeed.Focus(FocusState.Programmatic);
        });
    }
}
