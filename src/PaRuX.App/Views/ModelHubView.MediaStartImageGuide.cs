using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private bool _mediaStartImageGuide;
    private MediaCatalogueResponse? _mediaStartImageGuideCatalogue;
    private Button? _mediaStartImageGuideToggle;

    private void RetireMediaStartImageGuide()
    {
        _mediaStartImageGuide = false;
        _mediaStartImageGuideToggle = null;
    }

    private void RenderMediaStartImageGuide(MediaCatalogueResponse catalogue, IReadOnlyList<MediaCheckpointStatus> current)
    {
        long epoch = _mediaSelectionEpoch;
        int generation = _refreshGeneration;
        XamlRoot? root = XamlRoot;
        bool guide = _mediaStartImageGuide;
        var panel = new StackPanel { Spacing = 6 };
        var toggle = new Button
        {
            MinHeight = 40,
            Content = WrappedCardActionLabel(guide
                ? T("Back to all media models", "Torna a tutti i modelli multimediali")
                : T("Find video models for a start image", "Trova modelli video per un’immagine iniziale"))
        };
        AutomationProperties.SetAutomationId(toggle, "ModelHub_Media_StartImageGuide");
        _mediaStartImageGuideToggle = toggle;
        bool Owns()
            => IsLoaded && Visibility == Visibility.Visible && !CorporateMode.IsActive
                && _activeTab == ModelHubTab.Media && _mediaLane == MediaHubPresenter.Standard
                && _mediaStartImageGuide == guide && _mediaSelectionEpoch == epoch && _refreshGeneration == generation
                && ReferenceEquals(_mediaCatalogue, catalogue) && ReferenceEquals(_mediaStartImageGuideToggle, toggle)
                && root is not null && panel.IsLoaded && ReferenceEquals(panel.XamlRoot, root) && ReferenceEquals(XamlRoot, root)
                && _media.Children.Contains(panel);

        toggle.Click += (_, _) =>
        {
            if (!Owns() || !toggle.IsLoaded || !toggle.IsEnabled || !ReferenceEquals(toggle.XamlRoot, root)) return;
            _mediaSelectionEpoch++;
            _mediaStartImageGuide = !guide;
            RenderMediaCatalogue(current);
            if (_mediaStartImageGuideToggle is { IsLoaded: true } next && ReferenceEquals(next.XamlRoot, root))
                _ = next.Focus(FocusState.Programmatic);
        };
        panel.Children.Add(toggle);
        _media.Children.Add(panel);
        if (!guide) return;

        panel.Children.Add(new TextBlock
        {
            Text = T("Lists reviewed recently with a bundled graph that accepts a start image and a positive managed ComfyUI capacity estimate. Checked again when opened. Local readiness and audio input are not verified.",
                "File esaminati di recente, con un grafo integrato che accetta un’immagine iniziale e una stima positiva per ComfyUI gestito. Ricontrollati all’apertura. Runtime locale e ingresso audio non verificati."),
            TextWrapping = TextWrapping.Wrap
        });
        var items = new StackPanel { Spacing = 8 };
        panel.Children.Add(items);
        int limit = DiscoveredListWindow.DefaultLimit;
        IReadOnlyList<MediaCatalogueEntryDto> CurrentOffers() => ReferenceEquals(_mediaStartImageGuideCatalogue, catalogue)
            ? MediaHubPresenter.StartImageGuideOffers(catalogue, DateTime.UtcNow) : Array.Empty<MediaCatalogueEntryDto>();
        void Populate()
        {
            items.Children.Clear();
            IReadOnlyList<MediaCatalogueEntryDto> offers = CurrentOffers();
            if (offers.Count == 0)
            {
                items.Children.Add(new TextBlock
                {
                    Text = T("No current Standard listing can be confirmed for this task with the available capacity evidence. Nothing was selected. You can return to all media models.",
                        "Nessun file Standard attuale è confermabile per questa attività con i dati di capacità disponibili. Non è stato selezionato nulla. Puoi tornare a tutti i modelli multimediali."),
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }
            foreach (MediaCatalogueEntryDto offer in offers.Take(limit))
            {
                var card = new StackPanel { Spacing = 4 };
                card.Children.Add(new TextBlock { Text = offer.Title, TextWrapping = TextWrapping.Wrap });
                card.Children.Add(new TextBlock
                {
                    Text = offer.Repository + " · " + offer.FileName,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12
                });
                if (MediaHubPresenter.ManagedComfyCapacityLine(offer, StartItalian) is { } fit)
                    card.Children.Add(new TextBlock { Text = fit, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
                AddBundledWorkflowRequirementsReview(card, MediaHubPresenter.Card(offer, best: false), () =>
                {
                    if (!Owns() || !card.IsLoaded || !ReferenceEquals(card.XamlRoot, root)
                        || !items.Children.Contains(card)) return false;
                    if (CurrentOffers().Any(entry => ReferenceEquals(entry, offer))) return true;
                    Populate();
                    return false;
                });
                items.Children.Add(card);
            }

            if (offers.Count <= limit) return;
            var more = new Button
            {
                Content = WrappedCardActionLabel(T("Show more matching listings", "Mostra altri file compatibili"))
            };
            AutomationProperties.SetAutomationId(more, "ModelHub_Media_StartImageGuide_ShowMore");
            more.Click += (_, _) =>
            {
                if (!Owns() || !more.IsLoaded || !ReferenceEquals(more.XamlRoot, root) || !items.Children.Contains(more)) return;
                limit = DiscoveredListWindow.Expand(limit);
                Populate();
            };
            items.Children.Add(more);
        }
        Populate();
    }
}
