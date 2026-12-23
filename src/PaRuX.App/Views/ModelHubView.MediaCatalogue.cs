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

namespace PaRuX.Views
{
    /// <summary>Media catalogue part of the Model Hub: best-fit model per capability, Standard / Uncensored lanes, and
    /// downloads through the existing consent, revision-pinned and hash-verified lane. Kept apart from the rest of the view.</summary>
    public sealed partial class ModelHubView
    {
        private MediaCatalogueResponse? _mediaCatalogue;
        private (string CheckpointFamilyName, List<InstalledLoraChoice> Choices)? _mediaLoras;
        private readonly StackPanel _mediaLoraList = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 0) };
        private string _mediaLane = MediaHubPresenter.Standard;
        private long _mediaSelectionEpoch;

        private bool _mediaLaneInitialised;
        private string _globalMediaLane = "Standard";
        private readonly MediaSearchSelection _mediaSearchSelection = new();
        private MediaDiscoverySearchResponse? _mediaSearchResults;
        private bool _mediaSearching;
        private readonly ModelHubSearchRequest _mediaSearchRequest = new();
        private TextBox? _mediaSearchInput;
        private Button? _mediaSearchButton;
        private TextBlock? _mediaSearchStatusLine;
        private TextBlock? _mediaDiscoveryReceiptLine;
        private StackPanel? _mediaSearchResultPanel;
        private string _mediaSearchFeedback = string.Empty;

        private async Task<MediaCatalogueResponse?> TryGetMediaCatalogueAsync(CancellationToken ct)
        {
            try { _mediaLoras = await MediaCheckpointsClient.Current.GetInstalledLorasAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _mediaLoras = null; }
            try
            {
                // The global content lane decides which group opens first (once; the user's own tab clicks win afterwards).
                MediaLaneStatus lane = await MediaCheckpointsClient.Current.GetLaneAsync(ct);
                _globalMediaLane = lane.Lane;
                if (!_mediaLaneInitialised) { _mediaLane = MediaHubPresenter.InitialTabFor(lane.Lane); _mediaLaneInitialised = true; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            try { return await MediaCheckpointsClient.Current.GetCatalogueAsync(_mediaLane, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep diagnostics useful without recording endpoint URLs, tokens, or server payloads.
                Log.Write("Media catalogue fetch failed (" + ex.GetType().Name + ").");
                return null;
            }
        }

        /// <summary>Installed LoRAs under the media catalogue, each marked against the active image model's family.</summary>
        private void RenderInstalledLoras()
        {
            _mediaLoraList.Children.Clear();
            AutomationProperties.SetAutomationId(_mediaLoraList, "ModelHub_Media_InstalledLoras");
            if (_mediaLoras is not { } loras)
            {
                _mediaLoraList.Children.Add(new TextBlock { Text = T("Installed LoRAs could not be read from PaRuX Core.", "Impossibile leggere le LoRA installate da PaRuX Core."), Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
                _media.Children.Add(_mediaLoraList);
                return;
            }
            _mediaLoraList.Children.Add(new TextBlock
            {
                Text = CreateLoraStackPresenter.HubHeader(loras.Choices.Count, loras.CheckpointFamilyName),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            foreach (InstalledLoraChoice choice in loras.Choices)
                _mediaLoraList.Children.Add(new TextBlock { Text = CreateLoraStackPresenter.HubLine(choice), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 });
            _mediaLoraList.Children.Add(new TextBlock
            {
                Text = T("Pick up to ", "Scegli fino a ") + CreateLoraStackPresenter.MaxSlots + T(" of these in Create > Image. A LoRA only works with the model family it was made for.", " di queste in Crea > Immagine. Una LoRA funziona solo con la famiglia di modelli per cui è stata creata."),
                TextWrapping = TextWrapping.Wrap, FontSize = 11, Opacity = 0.65
            });
            _media.Children.Add(_mediaLoraList);
        }

        /// <summary>Renders the catalogue UI into the media panel. False when the catalogue is unavailable, so the
        /// older same-family list is shown instead of nothing.</summary>
        private bool RenderMediaCatalogue(IReadOnlyList<MediaCheckpointStatus> current)
        {
            _mediaDiscoveryReceiptLine = null;
            if (_mediaCatalogue == null) return false;
            if (_mediaLane != MediaHubPresenter.Standard || CorporateMode.IsActive) RetireMediaStartImageGuide();
            _media.Children.Clear();
            _media.Children.Add(new TextBlock
            {
                Text = T("Best model per capability for this PC (", "Miglior modello per capacità su questo PC (") + _mediaCatalogue.HardwareSummary + T("). Fit is an estimate and the tier is declared by the catalogue, not measured. Models PaRuX cannot run yet are listed but cannot be downloaded.", "). La compatibilità è una stima e il livello è dichiarato dal catalogo, non misurato. I modelli che PaRuX non può ancora eseguire sono elencati ma non scaricabili."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });
            foreach (MediaCheckpointStatus status in current.OrderBy(s => s.Type, StringComparer.OrdinalIgnoreCase))
            {
                string label = status.Type switch { "image" => T("Image", "Immagini"), "video" => "Video", "edit" => T("Image Edit", "Modifica immagini"), _ => status.Type };
                _media.Children.Add(new TextBlock
                {
                    Text = label + T(" · active: ", " · attivo: ") + (string.IsNullOrWhiteSpace(status.CurrentFile) ? T("not configured", "non configurato") : status.CurrentFile)
                        + " · " + MediaSelectionPresenter.SummarySource(status, StartItalian),
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
            }

            // Discovery: the user decides when to look on Hugging Face; this only lists models and never downloads one.
            var discoveryRow = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
            var refresh = new Button { Content = WrappedCardActionLabel(T("Refresh from Hugging Face", "Aggiorna da Hugging Face")) };
            AutomationProperties.SetName(refresh, T("Refresh media models from Hugging Face", "Aggiorna i modelli multimediali da Hugging Face"));
            AutomationProperties.SetAutomationId(refresh, "ModelHub_MediaDiscoveryRefresh");
            var refreshLine = new TextBlock
            {
                Text = MediaHubPresenter.DiscoveryStatusLine(_mediaCatalogue, PaRuX.Services.UiText.IsItalian), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(refreshLine, "ModelHub_MediaDiscoveryStatus");
            var receiptLine = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(receiptLine, "ModelHub_MediaDiscoveryReceipt");
            _mediaDiscoveryReceiptLine = receiptLine;
            refresh.Click += async (_, _) => await RefreshMediaDiscoveryAsync(refresh, receiptLine);
            discoveryRow.Children.Add(refresh);
            discoveryRow.Children.Add(refreshLine);
            discoveryRow.Children.Add(receiptLine);
            _media.Children.Add(discoveryRow);

            if (!_mediaStartImageGuide)
            {
                var searchBox = new TextBox { PlaceholderText = T("Search media checkpoints on Hugging Face", "Cerca checkpoint multimediali su Hugging Face"), HorizontalAlignment = HorizontalAlignment.Stretch, Text = _mediaSearchSelection.Draft };
                AutomationProperties.SetAutomationId(searchBox, "ModelHub_MediaDiscovery_Search");
                _mediaSearchInput = searchBox;
                searchBox.TextChanged += (_, _) =>
                {
                    if (_activeTab != ModelHubTab.Media || !ReferenceEquals(_mediaSearchInput, searchBox)
                        || !_mediaSearchSelection.EditDraft(searchBox.Text)) return;
                    InvalidatePendingMediaSearch();
                    SetMediaSearchFeedback(T("Query changed. Search to see matching listings.",
                        "Ricerca modificata. Avvia la ricerca per vedere i modelli corrispondenti."));
                };
                string searchLabel = T("Search", "Cerca");
                var searchButton = new Button { Content = WrappedCardActionLabel(searchLabel), IsEnabled = !_mediaSearching };
                AutomationProperties.SetName(searchButton, searchLabel);
                AutomationProperties.SetAutomationId(searchButton, "ModelHub_MediaDiscovery_Search_Button");
                _mediaSearchButton = searchButton;
                searchButton.Click += async (_, _) => await SearchMediaDiscoveryAsync(searchBox.Text, searchButton);
                _media.Children.Add(new DiscoverCardPanel(searchBox, searchButton)
                {
                    Margin = new Thickness(0, 6, 0, 0)
                });
                _mediaSearchStatusLine = new TextBlock
                {
                    Text = _mediaSearchFeedback,
                    Visibility = _mediaSearchFeedback.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 4, 0, 0)
                };
                AutomationProperties.SetAutomationId(_mediaSearchStatusLine, "ModelHub_MediaDiscovery_Search_Status");
                _media.Children.Add(_mediaSearchStatusLine);
                _mediaSearchResultPanel = new StackPanel();
                _media.Children.Add(_mediaSearchResultPanel);
                RenderMediaSearchResults();
            }
            else
            {
                _mediaSearchInput = null;
                _mediaSearchButton = null;
                _mediaSearchStatusLine = null;
                _mediaSearchResultPanel = null;
            }

            var laneRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            foreach (string lane in new[] { MediaHubPresenter.Standard, MediaHubPresenter.Uncensored })
            {
                string captured = lane;
                var tab = new Button
                {
                    Content = MediaHubPresenter.LaneLabel(lane, StartItalian),
                    FontWeight = lane == _mediaLane ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                    Opacity = lane == _mediaLane ? 1.0 : 0.65
                };
                AutomationProperties.SetName(tab, T("Media lane ", "Corsia multimediale ") + MediaHubPresenter.LaneLabel(lane, StartItalian));
                AutomationProperties.SetAutomationId(tab, "ModelHub_MediaLane_" + MediaHubPresenter.LaneLabel(lane));
                tab.Click += (_, _) =>
                {
                    if (!string.Equals(_mediaLane, captured, StringComparison.OrdinalIgnoreCase))
                    {
                        InvalidatePendingMediaSearch();
                        RetireMediaStartImageGuide();
                        _mediaSelectionEpoch++;
                    }
                    _mediaLane = captured;
                    RenderMediaCatalogue(current);
                };
                laneRow.Children.Add(tab);
            }
            _media.Children.Add(laneRow);
            if (_mediaLane == MediaHubPresenter.Standard && !CorporateMode.IsActive)
            {
                RenderMediaStartImageGuide(_mediaCatalogue, current);
                if (_mediaStartImageGuide) return true;
            }
            if (_mediaLane == MediaHubPresenter.Standard)
            {
                string pointer = MediaHubPresenter.UncensoredPointer(_mediaCatalogue, _globalMediaLane, StartItalian);
                if (pointer.Length > 0)
                {
                    var pointerLine = new TextBlock { Text = pointer, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72 };
                    AutomationProperties.SetAutomationId(pointerLine, "ModelHub_UncensoredPointer");
                    _media.Children.Add(pointerLine);
                }
            }

            foreach (MediaHubCapabilityModel cap in MediaHubPresenter.Build(_mediaCatalogue, _mediaLane, StartItalian))
            {
                _media.Children.Add(new TextBlock
                {
                    Text = cap.Label,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 12, 0, 0)
                });
                _media.Children.Add(new TextBlock { Text = cap.AutomaticLine, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72 });
                string? capType = MediaSelectionPresenter.TypeFor(cap.CapabilityId);
                MediaCheckpointStatus? capCurrent = capType == null ? null
                    : current.FirstOrDefault(s => string.Equals(s.Type, capType, StringComparison.OrdinalIgnoreCase));
                if (capType != null) _media.Children.Add(BuildMediaSelectionHeader(capType, capCurrent));
                if (cap.EmptyMessage.Length > 0)
                    _media.Children.Add(new TextBlock { Text = cap.EmptyMessage, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
                if (cap.Best != null) _media.Children.Add(BuildMediaCatalogueCard(cap.Best, capCurrent));
                if (cap.Alternatives.Count > 0)
                {
                    _media.Children.Add(new TextBlock { Text = T("Alternatives", "Alternative"), FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 6, 0, 0) });
                    foreach (MediaHubCard alt in cap.Alternatives) _media.Children.Add(BuildMediaCatalogueCard(alt, capCurrent));
                }
                _media.Children.Add(new TextBlock
                {
                    Text = T("Found on Hugging Face (", "Trovati su Hugging Face (") + T(MediaHubPresenter.DiscoveredNote, MediaHubPresenter.DiscoveredNoteItalian) + ")", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 6, 0, 0)
                });
                if (cap.DiscoveredCards.Count == 0)
                    _media.Children.Add(new TextBlock { Text = cap.DiscoveredMessage, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72 });
                if (cap.DiscoveredCards.Count > 0) _media.Children.Add(BuildDiscoveredWindow(cap, capCurrent));
            }
            RenderLegacyCheckpointCopy();
            RenderInstalledLoras();
            return true;
        }

        private void RenderMediaSearchResults()
        {
            if (_mediaSearchResultPanel is not { } panel) return;
            panel.Children.Clear();
            if (_mediaSearchResults is not { } search || _mediaSearchSelection.Current is not { } lease
                || !_mediaSearchSelection.IsCurrent(lease, _mediaLane)) return;
            XamlRoot? anchor = XamlRoot;
            bool IsCurrent() => _activeTab == ModelHubTab.Media && IsLoaded && Visibility == Visibility.Visible
                && panel.IsLoaded && anchor != null && ReferenceEquals(XamlRoot, anchor)
                && ReferenceEquals(panel.XamlRoot, anchor) && ReferenceEquals(_mediaSearchResultPanel, panel)
                && ReferenceEquals(_mediaSearchResults, search) && _mediaSearchSelection.IsCurrent(lease, _mediaLane);
            foreach (MediaDiscoverySearchCandidateDto candidate in search.Candidates)
                panel.Children.Add(BuildMediaCatalogueCard(MediaHubPresenter.Card(SearchEntry(candidate), best: false, StartItalian), null, IsCurrent));
        }

        private static MediaCatalogueEntryDto SearchEntry(MediaDiscoverySearchCandidateDto c) => new()
        {
            VariantId = c.Key,
            FamilyId = c.RegistryFamilyId,
            Title = string.IsNullOrWhiteSpace(c.Title) ? c.Path : c.Title,
            CapabilityId = c.Capability,
            Lane = c.Lane,
            Precision = c.Precision,
            Repository = c.RepoId,
            FileName = c.Path.Contains('/') ? c.Path[(c.Path.LastIndexOf('/') + 1)..] : c.Path,
            DownloadUrl = c.DownloadUrl,
            SizeBytes = c.SizeBytes,
            SizeBasis = c.SizeBytes > 0 ? "exact_listing" : string.Empty,
            License = c.License,
            Support = c.ExecutionBlockedReason is null ? "resolver_only" : "blocked",
            SupportReason = c.ExecutionBlockedReason
                ?? T("Fit has not been measured for this PC; review hardware requirements before downloading.", "La compatibilità con questo PC non è stata misurata: controlla i requisiti prima di scaricare."),
            BundledVideoGraphAcceptsStartImage = c.ExecutionBlockedReason is null ? c.BundledVideoGraphAcceptsStartImage : null,
            Downloadable = c.Downloadable && c.ExecutionBlockedReason is null,
            Reason = T("Explicit Hugging Face search; review licence before download.", "Ricerca su Hugging Face: leggi la licenza prima di scaricare."),
            Evidence = c.LaneEvidence is null ? new List<string>() : new List<string> { c.LaneEvidence },
            Discovered = true,
            Revision = c.Revision,
            Sha256 = c.Sha256 ?? string.Empty,
            Downloads = c.Downloads,
            Likes = c.Likes,
            LastModifiedUtc = c.LastModifiedUtc,
            SourceLabel = "discovered, not curated",
            LaneEvidence = c.LaneEvidence ?? string.Empty
        };

        private readonly Dictionary<string, int> _discoveredLimits = new(StringComparer.Ordinal);

        /// <summary>Discovered candidates are windowed (default 6, best first, installed always shown) and cards are built
        /// lazily: only the visible ones exist, so ~700 candidates no longer make the page slow to scroll.</summary>
        private UIElement BuildDiscoveredWindow(MediaHubCapabilityModel cap, MediaCheckpointStatus? capCurrent)
        {
            string key = cap.CapabilityId + "_" + _mediaLane;
            var host = new StackPanel { Spacing = 0 };
            void Rebuild()
            {
                host.Children.Clear();
                int limit = _discoveredLimits.TryGetValue(key, out int l) ? l : DiscoveredListWindow.DefaultLimit;
                DiscoveredWindowResult<MediaHubCard> w = DiscoveredListWindow.Compute(cap.DiscoveredCards, c => c.Action == MediaHubAction.Installed, limit);
                foreach (MediaHubCard found in w.Visible) host.Children.Add(BuildMediaCatalogueCard(found, capCurrent));
                if (!w.CanShowMore && !w.CanShowFewer) return;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
                if (w.CanShowMore)
                {
                    var more = new Button { Content = w.ShowMoreText(StartItalian) };
                    AutomationProperties.SetName(more, T("Show more discovered ", "Mostra altri modelli scoperti: ") + cap.Label + T(" models", " modelli"));
                    AutomationProperties.SetAutomationId(more, "ModelHub_Discovered_ShowMore_" + cap.CapabilityId + "_" + _mediaLane);
                    more.Click += (_, _) => { _discoveredLimits[key] = DiscoveredListWindow.Expand(limit); Rebuild(); };
                    row.Children.Add(more);
                }
                if (w.CanShowFewer)
                {
                    var fewer = new Button { Content = w.ShowFewerText(StartItalian) };
                    AutomationProperties.SetName(fewer, T("Show fewer discovered ", "Mostra meno modelli scoperti: ") + cap.Label + T(" models", " modelli"));
                    AutomationProperties.SetAutomationId(fewer, "ModelHub_Discovered_ShowFewer_" + cap.CapabilityId + "_" + _mediaLane);
                    fewer.Click += (_, _) => { _discoveredLimits[key] = DiscoveredListWindow.Collapse(limit); Rebuild(); };
                    row.Children.Add(fewer);
                }
                host.Children.Add(row);
            }
            Rebuild();
            return host;
        }

        private UIElement BuildMediaCatalogueCard(MediaHubCard card, MediaCheckpointStatus? current, Func<bool>? isSearchCurrent = null)
        {
            var panel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
            string cardLane = _mediaLane;
            bool retired = false;
            panel.Unloaded += (_, _) => retired = true;
            bool OwnsListing() => !retired && IsLoaded && Visibility == Visibility.Visible
                && panel.IsLoaded && XamlRoot is { } root && ReferenceEquals(panel.XamlRoot, root)
                && _activeTab == ModelHubTab.Media && _mediaLane == cardLane && isSearchCurrent?.Invoke() != false;

            panel.Children.Add(new TextBlock
            {
                Text = (card.IsBestProposed && card.Entry.Lane == "standard" && card.Entry.ManagedComfyCapacityFit is not null
                    ? T("Recommended by capacity estimate · ", "Consigliato in base alla capacità stimata · ")
                    : card.Badge.Length > 0 ? card.Badge + " · " : card.IsBest ? T("Recommended · ", "Consigliato · ") : string.Empty) + card.Title,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock { Text = card.Subtitle, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            if (MediaHubPresenter.BundledVideoGraphInputLine(card.Entry, PaRuX.Services.UiText.IsItalian) is { } videoInput)
                panel.Children.Add(new TextBlock { Text = videoInput, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            panel.Children.Add(new TextBlock
            {
                Text = MediaHubPresenter.ManagedComfyCapacityLine(card.Entry, PaRuX.Services.UiText.IsItalian) ?? card.Reason,
                TextWrapping = TextWrapping.Wrap, Opacity = 0.76
            });
            if (card.Status.Length > 0)
                panel.Children.Add(new TextBlock { Text = card.Status, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72 });

            if (MediaHubPresenter.PublisherListingText(card.Entry, PaRuX.Services.UiText.IsItalian) is { } listing)
            {
                var details = new Expander
                {
                    Header = T("Publisher file evidence", "Evidenze del file del publisher"),
                    Content = new TextBlock { Text = listing, FontSize = 12, TextWrapping = TextWrapping.Wrap },
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetAutomationId(details, "ModelHub_MediaPublisherEvidence");
                panel.Children.Add(details);
            }

            AddBundledWorkflowRequirementsReview(panel, card, OwnsListing);

            MediaSelectionModel selection = MediaSelectionPresenter.ForCard(card.Entry, current, StartItalian);
            if (selection.ShowUse)
            {
                if (selection.ActiveLine.Length > 0)
                    panel.Children.Add(new TextBlock { Text = selection.ActiveLine, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var use = new Button { Content = selection.UseLabel, IsEnabled = selection.UseEnabled };
                AutomationProperties.SetName(use, T("Use ", "Usa ") + card.Title);
                AutomationProperties.SetAutomationId(use, "ModelHub_UseModel_" + card.VariantId);
                string useType = MediaSelectionPresenter.TypeFor(card.Entry.CapabilityId)!;
                string useFile = card.Entry.FileName;
                use.Click += async (_, _) =>
                {
                    if (isSearchCurrent?.Invoke() == false) return;
                    await ChangeMediaCheckpointAsync(useType, useFile, card.Title, use, isSearchCurrent);
                };
                panel.Children.Add(use);
            }

            RecommendedCheckpoint? download = MediaHubPresenter.ToDownload(card.Entry);
            MediaDiscoverTransfer.CatalogueTransfer? transfer = card.Entry.Discovered && download is not null
                ? MediaDiscoverTransfer.ForCatalogue(download, _downloadJobs, StartItalian) : null;
            if (transfer is { } known && download is not null)
            {
                panel.Children.Add(new TextBlock { Text = known.StatusText, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
                string currentLane = _mediaLane;
                string jobId = known.Job.Id;
                var track = new Button { Content = WrappedCardActionLabel(T("Show transfer in Downloads", "Mostra il trasferimento in Download")) };
                AutomationProperties.SetName(track, T("Show transfer in Downloads", "Mostra il trasferimento in Download"));
                AutomationProperties.SetAutomationId(track, "ModelHub_MediaTransfer_" + jobId);
                track.Click += (_, _) =>
                {
                    if (isSearchCurrent?.Invoke() == false || !_media.IsLoaded || !panel.IsLoaded || _activeTab != ModelHubTab.Media
                        || Visibility != Visibility.Visible || panel.XamlRoot != XamlRoot || _mediaLane != currentLane) return;
                    if (MediaDiscoverTransfer.ForCatalogue(download, _downloadJobs, StartItalian) is not { } latest
                        || latest.Job.Id != jobId)
                    {
                        _status.Text = T("This exact transfer is no longer confirmed. Refresh the catalogue.",
                            "Questo trasferimento non è più confermato. Aggiorna il catalogo.");
                        return;
                    }
                    ShowHubTab(ModelHubTab.Downloads);
                    RenderDownloads(_downloadJobs, latest.Job);
                    _downloads.StartBringIntoView();
                };
                panel.Children.Add(track);
                // Continue an existing queued, active or paused transfer in its owner workspace.
                // A completed receipt alone never installs or activates a checkpoint.
                if (known.HasExistingWork) return panel;
            }
            if (card.Action == MediaHubAction.Download && download != null)
            {
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var get = new Button { Content = "1. " + card.ActionLabel };
                AutomationProperties.SetName(get, T("Download ", "Scarica ") + card.Title);
                get.Click += async (_, _) =>
                {
                    if (!OwnsListing()) return;
                    long reviewedEpoch = _mediaSelectionEpoch;
                    int reviewedGeneration = _refreshGeneration;
                    await DownloadMediaCheckpointAsync(download, get, () => OwnsListing()
                        && _mediaSelectionEpoch == reviewedEpoch && _refreshGeneration == reviewedGeneration);
                };
                buttons.Children.Add(get);
                if (MediaCatalogueActionPolicy.CanInstallAutomatically(card.Entry.Support, card.Entry.Downloadable))
                {
                    var install = new Button { Content = T("2. Install for automatic use", "2. Installa per l'uso automatico") };
                    AutomationProperties.SetName(install, T("Install ", "Installa ") + card.Title + T(" for automatic use", " per l'uso automatico"));
                    install.Click += async (_, _) =>
                    {
                        if (!OwnsListing()) return;
                        await InstallMediaCheckpointForAutomaticAsync(download);
                    };
                    buttons.Children.Add(install);
                }
                else
                {
                    buttons.Children.Add(new TextBlock
                    {
                        Text = T("Download only: fit/workflow compatibility is not verified.", "Solo download: compatibilità e requisiti hardware non verificati."),
                        TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                panel.Children.Add(buttons);
            }
            else
            {
                panel.Children.Add(new TextBlock { Text = card.ActionLabel, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            }
            return panel;
        }

        /// <summary>Per capability: which model is active and the "Automatic" choice that clears the pinned override.</summary>
        private UIElement BuildMediaSelectionHeader(string type, MediaCheckpointStatus? current)
        {
            (string activeLine, bool automaticEnabled, string automaticLabel) = MediaSelectionPresenter.ForCapability(current, StartItalian);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var line = new TextBlock { Text = activeLine, TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            AutomationProperties.SetAutomationId(line, "ModelHub_ActiveModel_" + type);
            var automatic = new Button { Content = automaticLabel, IsEnabled = automaticEnabled };
            AutomationProperties.SetName(automatic, T("Use Automatic model for ", "Usa il modello automatico per ") + type);
            AutomationProperties.SetAutomationId(automatic, "ModelHub_Automatic_" + type);
            automatic.Click += async (_, _) => await ChangeMediaCheckpointAsync(type, null, string.Empty, automatic);
            row.Children.Add(automatic);
            row.Children.Add(line);
            return row;
        }

        private async Task ChangeMediaCheckpointAsync(string type, string? fileName, string title, Button button,
            Func<bool>? cardCurrent = null)
        {
            if (_activeTab != ModelHubTab.Media || Visibility != Visibility.Visible || !IsLoaded || _refreshBusy
                || XamlRoot is not { } root || !button.IsLoaded || button.XamlRoot != root || !button.IsEnabled
                || cardCurrent?.Invoke() == false) return;
            long visit = ++_mediaSelectionEpoch;
            string lane = _mediaLane;
            int requestGeneration = _refreshGeneration;
            bool retired = false;
            RoutedEventHandler unloaded = (_, _) => retired = true;
            Unloaded += unloaded;
            long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) retired = true;
            });
            bool OwnsVisit() => !retired && visit == _mediaSelectionEpoch && lane == _mediaLane
                && _activeTab == ModelHubTab.Media && Visibility == Visibility.Visible && IsLoaded && XamlRoot == root;
            bool OwnsSource() => OwnsVisit() && requestGeneration == _refreshGeneration
                && button.IsLoaded && button.XamlRoot == root && cardCurrent?.Invoke() != false;

            button.IsEnabled = false;
            try
            {
                MediaCheckpointStatus? receipt;
                try
                {
                    receipt = fileName is null
                        ? await MediaCheckpointsClient.Current.ResetCheckpointAsync(type, CancellationToken.None)
                        : await MediaCheckpointsClient.Current.SetCheckpointAsync(type, fileName, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    if (OwnsSource())
                        _status.Text = T("Model selection could not be confirmed. Refresh the catalogue before trying again: ",
                            "Impossibile confermare la selezione del modello. Aggiorna il catalogo prima di riprovare: ")
                            + CustomCheckpointPresenter.ExtractServerError(ex.Message);
                    return;
                }
                if (!OwnsSource()) return;
                string result = MediaSelectionPresenter.DescribeMutation(type, fileName, title, receipt, StartItalian);
                Task refresh = RefreshAllAsync();
                int expectedRefresh = _refreshGeneration;
                try { await refresh; }
                catch (Exception)
                {
                    if (OwnsVisit() && expectedRefresh == _refreshGeneration)
                        _status.Text = result + " " + T("Catalogue refresh could not be confirmed.",
                            "Impossibile confermare l’aggiornamento del catalogo.");
                    return;
                }
                // The refresh may rebuild the card itself. It cannot authorize output
                // after a tab/lane/view switch or after a newer action/refresh.
                if (OwnsVisit() && expectedRefresh == _refreshGeneration) _status.Text = result;
            }
            finally
            {
                Unloaded -= unloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
            }
        }

        private async Task RefreshMediaDiscoveryAsync(Button button, TextBlock receiptLine)
        {
            if (_activeTab != ModelHubTab.Media || Visibility != Visibility.Visible || !IsLoaded || _refreshBusy
                || XamlRoot is not { } root || !button.IsLoaded || button.XamlRoot != root || !button.IsEnabled
                || !ReferenceEquals(_mediaDiscoveryReceiptLine, receiptLine)) return;
            long visit = _mediaSelectionEpoch;
            string lane = _mediaLane;
            int requestGeneration = _refreshGeneration;
            bool retired = false;
            RoutedEventHandler unloaded = (_, _) => retired = true;
            Unloaded += unloaded;
            long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) retired = true;
            });
            bool OwnsVisit() => !retired && visit == _mediaSelectionEpoch && lane == _mediaLane
                && _activeTab == ModelHubTab.Media && Visibility == Visibility.Visible && IsLoaded && XamlRoot == root;
            bool OwnsSource() => OwnsVisit() && requestGeneration == _refreshGeneration
                && ReferenceEquals(_mediaDiscoveryReceiptLine, receiptLine) && button.IsLoaded && button.XamlRoot == root;

            button.IsEnabled = false;
            SetReceipt(receiptLine, T("Reading Hugging Face (public listings only, this can take a minute)…",
                "Lettura di Hugging Face (solo elenchi pubblici, può richiedere un minuto)…"));
            try
            {
                MediaDiscoveryRefreshResultDto result;
                try { result = await MediaCheckpointsClient.Current.RefreshDiscoveryAsync(CancellationToken.None); }
                catch (Exception)
                {
                    if (OwnsSource())
                        SetReceipt(receiptLine, T("The discovery request could not be confirmed.",
                            "Non è stato possibile confermare la richiesta di ricerca."));
                    return;
                }
                if (!OwnsSource()) return;
                string outcome = T("Discovery request: ", "Richiesta di ricerca: ")
                    + MediaHubPresenter.RefreshResultLine(result, StartItalian)
                    + " " + T("This does not confirm the displayed list was reloaded.",
                        "Questo esito non conferma che l’elenco mostrato sia stato ricaricato.");
                SetReceipt(receiptLine, outcome);

                try
                {
                    Task refresh = RefreshAllAsync();
                    int expectedRefresh = _refreshGeneration;
                    await refresh;
                    // Publish only the remote request receipt, separately from
                    // the displayed list and the global reload result. Do not
                    // treat a deferred, failed or retained catalogue as reloaded.
                    if (OwnsVisit() && expectedRefresh == _refreshGeneration
                        && _mediaDiscoveryReceiptLine is { Parent: not null } currentReceipt)
                        SetReceipt(currentReceipt, outcome);
                }
                catch (Exception)
                {
                    // The receipt explicitly does not certify the local reload.
                    // Leave the global reload status to RefreshAllAsync.
                }
            }
            finally
            {
                button.IsEnabled = true; // Restore only the button disabled by this request.
                Unloaded -= unloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
            }

            static void SetReceipt(TextBlock target, string text)
            {
                target.Text = text;
                target.Visibility = Visibility.Visible;
            }
        }

        private async Task SearchMediaDiscoveryAsync(string? query, Button button)
        {
            if (_activeTab != ModelHubTab.Media || _mediaSearching || !ReferenceEquals(_mediaSearchButton, button)) return;
            string q = (query ?? string.Empty).Trim();
            if (q.Length < 2 || q.Length > 100)
            {
                SetMediaSearchFeedback(T("Enter 2 to 100 characters.", "Inserisci da 2 a 100 caratteri."));
                return;
            }

            string requestedLane = _mediaLane;
            var lease = _mediaSearchSelection.Begin(q, requestedLane);
            _mediaSearchResults = null;
            _mediaSearching = true;
            button.IsEnabled = false;
            SetMediaSearchFeedback(T("Searching public model listings…", "Ricerca negli elenchi pubblici dei modelli…"));
            RenderMediaSearchResults();
            await _mediaSearchRequest.RunAsync(
                ct => MediaCheckpointsClient.Current.SearchDiscoveryAsync(lease.Query, lease.Lane, ct),
                result =>
                {
                    _mediaSearchResults = result;
                    _mediaSearchFeedback = MediaSearchResultLine(result);
                },
                ex => _mediaSearchFeedback = T("Media search failed: ", "Ricerca media non riuscita: ")
                    + CustomCheckpointPresenter.ExtractServerError(ex.Message),
                () =>
                {
                    // A hub refresh may already have replaced the button and status
                    // that started this request. Finish on the currently rendered controls.
                    _mediaSearching = false;
                    if (_mediaSearchButton is { } currentButton) currentButton.IsEnabled = true;
                    SetMediaSearchFeedback(_mediaSearchFeedback);
                    RenderMediaSearchResults();
                },
                () => _activeTab == ModelHubTab.Media && _mediaSearchSelection.IsCurrent(lease, _mediaLane));
        }

        private void InvalidatePendingMediaSearch()
        {
            bool wasSearching = _mediaSearching;
            _mediaSearchRequest.Invalidate();
            _mediaSearchSelection.Retire();
            _mediaSearchResults = null;
            _mediaSearching = false;
            if (_mediaSearchButton is { } button) button.IsEnabled = true;
            SetMediaSearchFeedback(wasSearching
                ? T("Media search was interrupted.", "La ricerca multimediale è stata interrotta.")
                : string.Empty);
            RenderMediaSearchResults();
        }

        private void SetMediaSearchFeedback(string message)
        {
            _mediaSearchFeedback = message;
            if (_mediaSearchStatusLine is { } line)
            {
                line.Text = message;
                line.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private static string MediaSearchResultLine(MediaDiscoverySearchResponse result) => result.Status switch
        {
            "internet_disabled" => T("Internet access is disabled.", "L'accesso Internet è disabilitato."),
            "offline" => T("Offline mode is active.", "La modalità offline è attiva."),
            "skipped_gaming" => T("Media search is paused during Gaming mode.", "La ricerca media è sospesa durante la modalità Gaming."),
            "cancelled_internet_off" => T("Search cancelled because Internet was switched off.", "Ricerca annullata perché Internet è stato disattivato."),
            "empty" => T("No runnable media checkpoint matched.", "Nessun checkpoint multimediale eseguibile trovato."),
            "search_timeout" => T("Search incomplete: time limit reached before any model could be verified. This is not a \"no results\" answer; try again or refine the query.",
                "Ricerca incompleta: tempo limite raggiunto prima di verificare un modello. Non significa \"nessun risultato\"; riprova o affina la ricerca."),
            "partial_timeout" => T("Search incomplete: time limit reached. Only the shown listings passed the metadata checks; others may be missing.",
                "Ricerca incompleta: tempo limite raggiunto. Solo gli elenchi mostrati hanno superato le verifiche dei metadati; potrebbero mancarne altri."),
            "partial" or "search_incomplete" => T("Some results may be missing. ", "Potrebbero mancare alcuni risultati. ") + result.Message,
            "search_failed" => T("Search incomplete: Hugging Face could not be queried. This is not a \"no results\" answer.",
                "Ricerca incompleta: impossibile interrogare Hugging Face. Non significa \"nessun risultato\"."),
            "ok" => T("Search complete. Metadata only; nothing was downloaded.", "Ricerca completata. Solo metadati; nessun download eseguito.")
                + (string.IsNullOrWhiteSpace(result.Message) ? string.Empty : " (" + result.Message + ")"),
            _ => T("Search finished with status ", "Ricerca terminata con stato ") + result.Status + ". " + result.Message
        };

        private async Task InstallMediaCheckpointForAutomaticAsync(RecommendedCheckpoint checkpoint)
        {
            try
            {
                SetBusy(true, "Installing " + checkpoint.Title + "…");
                await MediaCheckpointsClient.Current.InstallForAutomaticAsync(checkpoint.Type, checkpoint.FileName, CancellationToken.None);
                _status.Text = checkpoint.Title + T(" is installed. Automatic mode for ", " è installato. La modalità automatica per ") + checkpoint.CapabilityId + T(" can now choose it.", " ora può sceglierlo.");
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                _status.Text = T("Install failed. Download the checkpoint completely first. ", "Installazione non riuscita. Scarica prima completamente il checkpoint. ") + ex.Message;
                SetBusy(false, _status.Text);
            }
        }
    }
}
