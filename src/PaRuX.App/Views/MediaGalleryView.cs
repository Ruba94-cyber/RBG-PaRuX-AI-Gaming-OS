using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Visual gallery and browser for generated images and video outputs.
    /// Shows thumbnails, prompt, model, timestamp, and status. Provides actions to open,
    /// reveal in folder, reuse as edit source, and delete with explicit confirmation.
    /// Outputs are never shown only as a text list.
    /// </summary>
    public sealed class MediaGalleryView : UserControl
    {
        private static string T(string en, string it) =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? it : en;

        private readonly TextBox _searchBox = new()
        {
            PlaceholderText = T("Search outputs by prompt, model, title, or file name…", "Cerca output per prompt, modello, titolo o nome file…"),
            MinWidth = 280
        };
        internal Control SearchInput => _searchBox;

        private readonly ComboBox _filterCombo = new();
        private readonly ComboBox _sortCombo = new();
        private readonly Button _refreshButton = new() { Content = T("Refresh", "Aggiorna") };
        private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly TextBlock _emptyState = new()
        {
            Text = T("No media outputs found in Artifact Workspace or generated folders.", "Nessun output multimediale trovato nell'area di lavoro degli artefatti o nelle cartelle generate."),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Margin = new Thickness(8, 12, 8, 12)
        };
        private readonly StackPanel _cardsPanel = new() { Spacing = 12 };
        private readonly Button _previousPage = new() { Content = T("Previous", "Precedente"), MinHeight = 40 };
        private readonly Button _nextPage = new() { Content = T("Next", "Successivo"), MinHeight = 40 };
        private readonly TextBlock _pageStatus = new() { VerticalAlignment = VerticalAlignment.Center };
        private int _pageIndex;
        private int _pageRenderRevision;
        private readonly MediaGalleryDeleteCoordinator _deleteCoordinator = new();

        private readonly List<MediaGalleryItem> _allItems = new();
        private CancellationTokenSource? _refreshCts;
        private CancellationTokenSource? _thumbnailCts;
        private readonly List<(MediaGalleryItem Item, Border Host, UIElement Placeholder)> _visibleVideoThumbnails = new();

        private long _videoHandoffCards;
        internal event Action<MediaGalleryItem, Func<bool>>? ItemReusedAsVideoStart;
        public event EventHandler<MediaGalleryItem>? ItemReusedAsEditSource;
        public event EventHandler<MediaGalleryItem>? ItemDeleted;

        public MediaGalleryView()
        {
            Content = BuildUi();
            Loaded += async (_, _) =>
            {
                GamingManager.Current.StateChanged += OnThumbnailGamingStateChanged;
                await RefreshAsync();
            };
            Unloaded += (_, _) =>
            {
                ++_videoHandoffCards;
                ++_pageRenderRevision;
                GamingManager.Current.StateChanged -= OnThumbnailGamingStateChanged;
                _refreshCts?.Cancel();
                _thumbnailCts?.Cancel();
            };
        }

        private UIElement BuildUi()
        {
            AutomationProperties.SetAutomationId(this, "MediaGallery_View");

            _searchBox.PlaceholderText = T("Search outputs by prompt, model, title, or file name…", "Cerca output per prompt, modello, titolo o nome file…");
            _refreshButton.Content = T("Refresh", "Aggiorna");
            _emptyState.Text = T("No media outputs found in Artifact Workspace or generated folders.", "Nessun output multimediale trovato nell'area di lavoro degli artefatti o nelle cartelle generate.");
            _previousPage.Content = T("Previous", "Precedente");
            _nextPage.Content = T("Next", "Successivo");

            var root = new StackPanel { Spacing = 12 };

            var headerPanel = new StackPanel { Spacing = 4 };
            var title = new TextBlock
            {
                Text = T("Media Gallery", "Galleria multimediale"),
                FontSize = 20,
                FontWeight = FontWeights.SemiBold
            };
            AutomationProperties.SetAutomationId(title, "MediaGallery_Title");
            headerPanel.Children.Add(title);

            var subtitle = new TextBlock
            {
                Text = T("Browse generated images and videos. Choose Preview for local playback, the full prompt and output details.", "Esplora immagini e video generati. Scegli Anteprima per la riproduzione locale, il prompt completo e i dettagli dell'output."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75,
                FontSize = 13
            };
            headerPanel.Children.Add(subtitle);
            root.Children.Add(headerPanel);

            // Filter bar
            var filterBar = new Grid
            {
                ColumnSpacing = 10,
                RowSpacing = 8,
                Margin = new Thickness(0, 4, 0, 4)
            };
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            filterBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            filterBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            AutomationProperties.SetAutomationId(_searchBox, "MediaGallery_Search_Box");
            _searchBox.TextChanged += (_, _) => { _pageIndex = 0; ApplyFilterAndSort(); };
            _searchBox.MinWidth = 0;
            Grid.SetColumnSpan(_searchBox, 2);
            filterBar.Children.Add(_searchBox);

            _filterCombo.Items.Add(new ComboBoxItem { Content = T("All Media", "Tutti i file multimediali"), Tag = MediaGalleryFilter.All });
            _filterCombo.Items.Add(new ComboBoxItem { Content = T("Images Only", "Solo immagini"), Tag = MediaGalleryFilter.ImagesOnly });
            _filterCombo.Items.Add(new ComboBoxItem { Content = T("Videos Only", "Solo video"), Tag = MediaGalleryFilter.VideosOnly });
            _filterCombo.Items.Add(new ComboBoxItem { Content = T("Final Only", "Solo finali"), Tag = MediaGalleryFilter.FinalOnly });
            _filterCombo.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(_filterCombo, "MediaGallery_Filter_Combo");
            AutomationProperties.SetName(_filterCombo, T("Filter media", "Filtra contenuti multimediali"));
            _filterCombo.SelectionChanged += (_, _) => { _pageIndex = 0; ApplyFilterAndSort(); };
            Grid.SetRow(_filterCombo, 1);
            _filterCombo.HorizontalAlignment = HorizontalAlignment.Stretch;
            filterBar.Children.Add(_filterCombo);

            _sortCombo.Items.Add(new ComboBoxItem { Content = T("Newest First", "I più recenti prima"), Tag = MediaGallerySort.NewestFirst });
            _sortCombo.Items.Add(new ComboBoxItem { Content = T("Oldest First", "I meno recenti prima"), Tag = MediaGallerySort.OldestFirst });
            _sortCombo.Items.Add(new ComboBoxItem { Content = T("Title (A-Z)", "Titolo (A-Z)"), Tag = MediaGallerySort.TitleAscending });
            _sortCombo.Items.Add(new ComboBoxItem { Content = T("File Size", "Dimensione file"), Tag = MediaGallerySort.SizeDescending });
            _sortCombo.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(_sortCombo, "MediaGallery_Sort_Combo");
            AutomationProperties.SetName(_sortCombo, T("Sort media", "Ordina contenuti multimediali"));
            _sortCombo.SelectionChanged += (_, _) => { _pageIndex = 0; ApplyFilterAndSort(); };
            Grid.SetRow(_sortCombo, 1);
            Grid.SetColumn(_sortCombo, 1);
            filterBar.Children.Add(_sortCombo);

            AutomationProperties.SetAutomationId(_refreshButton, "MediaGallery_Refresh_Button");
            _refreshButton.Click += async (_, _) => await RefreshAsync();
            Grid.SetColumn(_refreshButton, 2);
            filterBar.Children.Add(_refreshButton);

            root.Children.Add(filterBar);

            AutomationProperties.SetAutomationId(_status, "MediaGallery_Status_Text");
            root.Children.Add(_status);

            AutomationProperties.SetAutomationId(_emptyState, "MediaGallery_EmptyState_Text");
            root.Children.Add(_emptyState);

            AutomationProperties.SetAutomationId(_cardsPanel, "MediaGallery_Cards_Panel");
            root.Children.Add(_cardsPanel);

            // Avoid materializing every thumbnail into WinUI/decoded-image
            // memory at once; one page of 24 stays fully keyboard accessible.
            AutomationProperties.SetAutomationId(_previousPage, "MediaGallery_PreviousPage_Button");
            AutomationProperties.SetAutomationId(_nextPage, "MediaGallery_NextPage_Button");
            AutomationProperties.SetAutomationId(_pageStatus, "MediaGallery_PageStatus_Text");
            AutomationProperties.SetName(_previousPage, T("Previous media page", "Pagina multimediale precedente"));
            AutomationProperties.SetName(_nextPage, T("Next media page", "Pagina multimediale successiva"));
            _previousPage.Click += (_, _) => NavigateGalleryPage(_previousPage, -1);
            _nextPage.Click += (_, _) => NavigateGalleryPage(_nextPage, 1);
            var pager = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            pager.Children.Add(_previousPage);
            pager.Children.Add(_pageStatus);
            pager.Children.Add(_nextPage);
            root.Children.Add(pager);

            return root;
        }

        public async Task RefreshAsync()
        {
            // The previous request owns its CTS until its own finally block.
            // Disposing it while its HTTP/file operations are still active
            // can race with cancellation registrations in those operations.
            _refreshCts?.Cancel();
            var request = new CancellationTokenSource();
            _refreshCts = request;
            CancellationToken ct = request.Token;

            try
            {
                _status.Text = T("Loading media outputs…", "Caricamento degli output multimediali in corso…");
                List<MediaGalleryItem> discovered = await DiscoverMediaOutputsAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_refreshCts, request)) return;
                _allItems.Clear();
                _allItems.AddRange(discovered);
                ApplyFilterAndSort();
                _status.Text = T($"Gallery updated: {_allItems.Count} media output(s) available.", $"Galleria aggiornata: {_allItems.Count} output multimediali disponibili.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (ReferenceEquals(_refreshCts, request) && !ct.IsCancellationRequested)
                    _status.Text = T("Gallery refresh failed: ", "Aggiornamento galleria non riuscito: ") + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_refreshCts, request)) _refreshCts = null;
                request.Dispose();
            }
        }

        public void SetItems(IEnumerable<MediaGalleryItem> items)
        {
            _allItems.Clear();
            if (items != null) _allItems.AddRange(items);
            ApplyFilterAndSort();
        }

        private async Task<List<MediaGalleryItem>> DiscoverMediaOutputsAsync(CancellationToken ct)
        {
            var results = new List<MediaGalleryItem>();
            var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Query Artifact Workspace for image and video artifacts
            try
            {
                ArtifactListResponse response = await ArtifactWorkspaceClient.Current.ListAsync(null, ct);
                ArtifactDto[] artifacts = response.Artifacts.Where(a =>
                    !string.Equals(a.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(a.ArtifactType, "image", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.ArtifactType, "video", StringComparison.OrdinalIgnoreCase))).ToArray();

                // Fixed-size batches (not one Task per archive item). This
                // allocates at most four concurrent metadata requests even
                // for a 10,000-output library, and cancellation is checked
                // between batches. Keep local ordering stable for paging.
                async Task<MediaGalleryItem> LoadArtifactAsync(ArtifactDto artifact)
                {
                    try
                    {
                        ArtifactVersionListResponse versions = await ArtifactWorkspaceClient.Current
                            .ListVersionsAsync(artifact.Id, ct).ConfigureAwait(false);
                        ArtifactVersionDto? latest = versions.Versions
                            .OrderByDescending(v => v.VersionNumber).FirstOrDefault();
                        return MediaGalleryItemMapper.FromArtifact(artifact, latest);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return MediaGalleryItemMapper.FromArtifact(artifact, null);
                    }
                }

                for (int offset = 0; offset < artifacts.Length; offset += 4)
                {
                    ct.ThrowIfCancellationRequested();
                    ArtifactDto[] batch = artifacts.Skip(offset).Take(4).ToArray();
                    MediaGalleryItem[] loaded = await Task.WhenAll(batch.Select(LoadArtifactAsync));
                    ct.ThrowIfCancellationRequested();
                    foreach (MediaGalleryItem item in loaded)
                    {
                        // Artifact ContentRef is metadata, not a trustworthy
                        // filesystem path. A malformed URL/path must not abort
                        // the rest of a 10,000-item refresh.
                        if (MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out string canonicalPath))
                            knownPaths.Add(canonicalPath);
                        // Keep missing or incomplete assets inspectable so
                        // users can recover them; only exclude them from dedup.
                        results.Add(item);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _status.Text = T("Artifact Workspace media query notice: ", "Notifica query multimediale dell'area di lavoro artefatti: ") + ex.Message;
            }

            // 2. Directory enumeration and FileInfo metadata may involve
            // thousands of files (and slow drives). Scan off the UI thread,
            // but return to the caller's synchronization context afterwards.
            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    AppPaths.EnsureCreated();
                    ScanDirectory(AppPaths.GeneratedImagesDir, ".png", ".jpg", ".jpeg", ".webp");
                    ScanDirectory(AppPaths.GeneratedVideosDir, ".mp4", ".webm", ".mov");
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Write("Media directory scan warning: " + ex.Message);
            }

            void ScanDirectory(string directory, params string[] extensions)
            {
                if (!Directory.Exists(directory)) return;
                var extSet = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(file);
                    if (!extSet.Contains(ext)) continue;

                    string fullPath = Path.GetFullPath(file);
                    if (knownPaths.Add(fullPath))
                    {
                        results.Add(MediaGalleryItemMapper.FromFile(
                            fullPath,
                            prompt: Path.GetFileNameWithoutExtension(fullPath),
                            model: "Local Media Output",
                            createdUtc: File.GetCreationTimeUtc(fullPath),
                            status: "final"));
                    }
                }
            }

            return results;
        }

        private void NavigateGalleryPage(Button outgoing, int direction)
        {
            if (XamlRoot is not { } root || !outgoing.IsEnabled || !OwnsGalleryPagerButton(outgoing, root)) return;
            _pageIndex += direction;
            ApplyFilterAndSort(outgoing);
        }

        private void UpdateGalleryPagerButtons(bool hasPrevious, bool hasNext, Button? requestedBy, int revision)
        {
            if (revision != _pageRenderRevision) return;
            Button? reverse = ReferenceEquals(requestedBy, _nextPage) && !hasNext && hasPrevious ? _previousPage
                : ReferenceEquals(requestedBy, _previousPage) && !hasPrevious && hasNext ? _nextPage : null;

            // Hand off keyboard focus only on an explicit page turn whose
            // outgoing control still owns it, before making that button unavailable.
            if (requestedBy is not null && reverse is not null && XamlRoot is { } root
                && OwnsGalleryPagerButton(requestedBy, root) && OwnsGalleryPagerButton(reverse, root)
                && ReferenceEquals(FocusManager.GetFocusedElement(root), requestedBy))
            {
                reverse.IsEnabled = true;
                if (revision == _pageRenderRevision && OwnsGalleryPagerButton(requestedBy, root)
                    && OwnsGalleryPagerButton(reverse, root)
                    && ReferenceEquals(FocusManager.GetFocusedElement(root), requestedBy))
                    reverse.Focus(FocusState.Programmatic);
            }

            // Focus/enable notifications can render another page synchronously.
            if (revision != _pageRenderRevision) return;
            _previousPage.IsEnabled = hasPrevious;
            if (revision == _pageRenderRevision) _nextPage.IsEnabled = hasNext;
        }

        private bool OwnsGalleryPagerButton(Button button, XamlRoot root)
        {
            if (!IsLoaded || !button.IsLoaded || !ReferenceEquals(XamlRoot, root)
                || !ReferenceEquals(button.XamlRoot, root)) return false;
            bool owns = false;
            DependencyObject? current = button;
            for (int depth = 0; depth < 128 && current is UIElement element; depth++)
            {
                if (element.Visibility != Visibility.Visible) return false;
                if (ReferenceEquals(element, this)) owns = true;
                if (ReferenceEquals(element, root.Content)) return owns;
                current = VisualTreeHelper.GetParent(element);
            }
            return false;
        }

        private void ApplyFilterAndSort(Button? requestedBy = null)
        {
            int revision = ++_pageRenderRevision;
            // A page/filter switch invalidates old thumbnail targets immediately.
            // The in-flight request owns its CTS until its own finally block.
            _thumbnailCts?.Cancel();
            _visibleVideoThumbnails.Clear();
            var filter = MediaGalleryFilter.All;
            if (_filterCombo.SelectedItem is ComboBoxItem fItem && fItem.Tag is MediaGalleryFilter fVal)
                filter = fVal;

            var sort = MediaGallerySort.NewestFirst;
            if (_sortCombo.SelectedItem is ComboBoxItem sItem && sItem.Tag is MediaGallerySort sVal)
                sort = sVal;

            string search = _searchBox.Text ?? string.Empty;

            IReadOnlyList<MediaGalleryItem> filtered = MediaGalleryBrowser.FilterAndSort(_allItems, filter, sort, search);
            MediaGalleryBrowser.Page page = MediaGalleryBrowser.Paginate(filtered, _pageIndex);
            _pageIndex = page.PageIndex;
            _pageStatus.Text = page.TotalMatches + T(" results · page ", " risultati · pagina ")
                + (page.PageIndex + 1) + "/" + page.PageCount;
            _pageStatus.Visibility = page.TotalMatches == 0 ? Visibility.Collapsed : Visibility.Visible;

            ++_videoHandoffCards;
            _cardsPanel.Children.Clear();
            _emptyState.Visibility = page.TotalMatches == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (MediaGalleryItem item in page.Visible)
            {
                _cardsPanel.Children.Add(BuildCard(item));
            }

            // No eager decoders for 10k results: only the current 24-card
            // page, one Windows video thumbnail request at a time.
            if (IsLoaded && _visibleVideoThumbnails.Count > 0
                && !GamingManager.Current.IsActive
                && !LocalAiController.Current.IsGameActive())
            {
                var request = new CancellationTokenSource();
                _thumbnailCts = request;
                _ = PopulateVideoThumbnailsAsync(_visibleVideoThumbnails.ToArray(), request);
            }

            UpdateGalleryPagerButtons(page.PageIndex > 0, page.PageIndex + 1 < page.PageCount, requestedBy, revision);
        }

        private void OnThumbnailGamingStateChanged(object? sender, EventArgs e)
        {
            if (!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive())
                return;
            _thumbnailCts?.Cancel();
            // Remove even previously cached video bitmaps when the user enters
            // Gaming: no late decode or retained video-frame image in the
            // Gallery UI while another process owns display/GPU resources.
            foreach (var target in _visibleVideoThumbnails)
            {
                if (target.Host.Child is Image image)
                {
                    image.Source = null;
                    target.Host.Child = target.Placeholder;
                }
            }
        }

        private async Task PopulateVideoThumbnailsAsync(
            (MediaGalleryItem Item, Border Host, UIElement Placeholder)[] targets,
            CancellationTokenSource request)
        {
            CancellationToken ct = request.Token;
            try
            {
                foreach ((MediaGalleryItem item, Border host, UIElement placeholder) in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_thumbnailCts, request)
                        || !IsLoaded || GamingManager.Current.IsActive
                        || LocalAiController.Current.IsGameActive()) return;

                    string? imagePath = await MediaGalleryVideoThumbnailService.Current.GetOrCreateAsync(
                        item,
                        () => GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive(),
                        ct);
                    if (string.IsNullOrWhiteSpace(imagePath)) continue;
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_thumbnailCts, request)
                        || !IsLoaded || GamingManager.Current.IsActive
                        || LocalAiController.Current.IsGameActive()) return;

                    UIElement fallback = placeholder;
                    var thumbnail = new Image
                    {
                        Source = new BitmapImage(new Uri(imagePath))
                        {
                            DecodePixelWidth = 320,
                            DecodePixelHeight = 220
                        },
                        Stretch = Stretch.UniformToFill
                    };
                    thumbnail.ImageFailed += (_, _) =>
                    {
                        if (!ReferenceEquals(host.Child, thumbnail)) return;
                        // A cache file may have a valid magic header but
                        // still contain a truncated/undecodable image. Keep
                        // the fallback and invalidate only our disposable
                        // cache copy, asynchronously, for the next visit.
                        thumbnail.Source = null;
                        host.Child = fallback;
                        _ = MediaGalleryVideoThumbnailService.Current.InvalidateDecodeFailureAsync(
                            imagePath,
                            () => GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive());
                    };
                    AutomationProperties.SetName(thumbnail, T("Cached local video frame: ", "Fotogramma video locale memorizzato nella cache: ") + item.Title);
                    host.Child = thumbnail;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Write("Gallery video thumbnails: " + ex.GetType().Name);
            }
            finally
            {
                if (ReferenceEquals(_thumbnailCts, request))
                    _thumbnailCts = null;
                request.Dispose();
            }
        }

        private UIElement BuildCard(MediaGalleryItem item)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Colors.DimGray),
                Padding = new Thickness(12),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255))
            };
            AutomationProperties.SetAutomationId(card, $"MediaGallery_Card_{item.Id}");

            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Thumbnail container
            var thumbBox = new Border
            {
                Width = 160,
                Height = 110,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255)),
                Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 160, 110) }
            };

            if (item.IsImage
                && MediaGalleryPreviewPolicy.KindFor(item) == MediaGalleryPreviewKind.Image)
            {
                try
                {
                    var image = new Image
                    {
                        // Decode near thumbnail resolution rather than
                        // materializing a full 4K/8K image for a 160x110 card.
                        Source = new BitmapImage(new Uri(item.FilePath))
                        {
                            DecodePixelWidth = 320,
                            DecodePixelHeight = 220
                        },
                        Stretch = Stretch.UniformToFill
                    };
                    thumbBox.Child = image;
                }
                catch
                {
                    thumbBox.Child = new TextBlock
                    {
                        Text = T("🖼 IMAGE", "🖼 IMMAGINE"),
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Opacity = 0.7
                    };
                }
            }
            else if (item.IsVideo)
            {
                var videoStack = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 4
                };
                videoStack.Children.Add(new TextBlock
                {
                    Text = T("🎬 VIDEO", "🎬 VIDEO"),
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                if (!string.IsNullOrWhiteSpace(item.FormattedDimensions))
                {
                    videoStack.Children.Add(new TextBlock
                    {
                        Text = item.FormattedDimensions,
                        FontSize = 11,
                        Opacity = 0.75,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                }
                thumbBox.Child = videoStack;
                _visibleVideoThumbnails.Add((item, thumbBox, videoStack));
            }
            else
            {
                thumbBox.Child = new TextBlock
                {
                    Text = item.ArtifactType.ToUpperInvariant(),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = 0.7
                };
            }
            Grid.SetColumn(thumbBox, 0);
            grid.Children.Add(thumbBox);

            // Metadata & Actions
            var contentPanel = new StackPanel { Spacing = 4 };

            var promptText = new TextBlock
            {
                Text = item.Prompt,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(promptText, item.Prompt);
            AutomationProperties.SetAutomationId(promptText, $"MediaGallery_Prompt_{item.Id}");
            contentPanel.Children.Add(promptText);

            var detailsText = new TextBlock
            {
                Text = item.FormattedDetails,
                FontSize = 12,
                Opacity = 0.75,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            AutomationProperties.SetAutomationId(detailsText, $"MediaGallery_Details_{item.Id}");
            contentPanel.Children.Add(detailsText);

            // Evaluate only the 24 visible cards, not all indexed artifacts.
            // Keep the true on-disk availability distinct from the artifact's
            // recorded "final"/"draft" status; neither implies a valid codec.
            MediaGalleryOutputState availability = MediaGalleryOutputRecovery.Inspect(item);
            if (availability != MediaGalleryOutputState.Ready)
            {
                bool italian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
                string guidance = MediaGalleryOutputRecovery.Guidance(availability, italian);
                var recoveryText = new TextBlock
                {
                    Text = guidance,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Opacity = 0.82
                };
                AutomationProperties.SetAutomationId(recoveryText, $"MediaGallery_OutputRecovery_{item.Id}");
                ToolTipService.SetToolTip(recoveryText, guidance);
                contentPanel.Children.Add(recoveryText);
            }

            // Action Buttons
            var actions = new GalleryActionPanel { Margin = new Thickness(0, 6, 0, 0) };

            var openBtn = GalleryActionButton(T("Open", "Apri"));
            openBtn.IsEnabled = MediaGalleryBrowser.CanOpen(item);
            AutomationProperties.SetAutomationId(openBtn, $"MediaGallery_Open_{item.Id}");
            openBtn.Click += (_, _) =>
            {
                if (!MediaGalleryBrowser.CanOpen(item))
                {
                    _status.Text = T("This local output is no longer available or its file type has changed. Refresh the gallery.", "Questo output locale non è più disponibile o il tipo di file è cambiato. Aggiorna la galleria.");
                    return;
                }
                try
                {
                    Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
                    _status.Text = T($"Opened {item.Title}.", $"Aperto {item.Title}.");
                }
                catch (Exception ex)
                {
                    _status.Text = T("Failed to open output: ", "Apertura dell'output non riuscita: ") + ex.Message;
                }
            };
            actions.Children.Add(openBtn);

            var detailsBtn = GalleryActionButton(T("Preview", "Anteprima"));
            AutomationProperties.SetAutomationId(detailsBtn, $"MediaGallery_ViewDetails_{item.Id}");
            AutomationProperties.SetName(detailsBtn, T("Preview media and show full output details", "Visualizza l'anteprima multimediale e mostra i dettagli completi dell'output"));
            detailsBtn.Click += async (_, _) => await ShowDetailsAsync(item);
            actions.Children.Add(detailsBtn);

            var revealBtn = GalleryActionButton(T("Reveal in folder", "Mostra nella cartella"));
            revealBtn.IsEnabled = MediaGalleryBrowser.CanReveal(item);
            AutomationProperties.SetAutomationId(revealBtn, $"MediaGallery_Reveal_{item.Id}");
            revealBtn.Click += (_, _) =>
            {
                if (!MediaGalleryBrowser.CanReveal(item))
                {
                    _status.Text = T("Cannot reveal this path: it is missing, remote or no longer a local output.", "Impossibile mostrare questo percorso: non è presente, è remoto o non è più un output locale.");
                    return;
                }
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
                    _status.Text = T($"Revealed {item.Title} in Explorer.", $"Mostrato {item.Title} in Esplora file.");
                }
                catch (Exception ex)
                {
                    _status.Text = T("Failed to reveal in folder: ", "Impossibile mostrare nella cartella: ") + ex.Message;
                }
            };
            actions.Children.Add(revealBtn);

            var reuseBtn = GalleryActionButton(T("Reuse as edit source", "Usa come origine per modifica"));
            reuseBtn.IsEnabled = MediaGalleryBrowser.CanReuseAsEditSource(item);
            AutomationProperties.SetAutomationId(reuseBtn, $"MediaGallery_ReuseEdit_{item.Id}");
            reuseBtn.Click += (_, _) =>
            {
                if (!MediaGalleryBrowser.CanReuseAsEditSource(item))
                {
                    _status.Text = T("The image source is no longer available or has changed. Refresh before editing.", "L'immagine di origine non è più disponibile o è cambiata. Aggiorna prima di modificare.");
                    return;
                }
                SetEditSourceResult result = MediaEditSourceBridge.Current.SetEditSource(item.FilePath, item.Prompt);
                _status.Text = result.Message;
                if (result.Success)
                    ItemReusedAsEditSource?.Invoke(this, item);
            };
            actions.Children.Add(reuseBtn);

            if (ItemReusedAsVideoStart is not null && MediaGalleryVideoStart.CanOffer(item))
            {
                long cardVisit = _videoHandoffCards;
                var videoStart = GalleryActionButton(T("Use as video start image", "Usa come immagine iniziale del video"));
                AutomationProperties.SetAutomationId(videoStart, $"MediaGallery_ReuseVideoStart_{item.Id}");
                videoStart.Click += (_, _) =>
                {
                    bool OwnsCard() => IsLoaded && cardVisit == _videoHandoffCards
                        && _allItems.Any(candidate => ReferenceEquals(candidate, item));
                    if (OwnsCard()) ItemReusedAsVideoStart?.Invoke(item, OwnsCard);
                };
                actions.Children.Add(videoStart);
            }

            var deleteBtn = GalleryActionButton(T("Delete", "Elimina"));
            deleteBtn.IsEnabled = CanPermanentlyDelete(item);
            AutomationProperties.SetAutomationId(deleteBtn, $"MediaGallery_Delete_{item.Id}");
            deleteBtn.Click += async (_, _) => await HandleDeleteWithConfirmationAsync(item);
            actions.Children.Add(deleteBtn);

            contentPanel.Children.Add(actions);

            Grid.SetColumn(contentPanel, 1);
            grid.Children.Add(contentPanel);

            // Window sizes and DPI scaling vary by PC. At narrow widths, the
            // thumbnail and metadata stack. The action panel independently
            // measures caption widths inside the current content column.
            bool? compactLayout = null;
            grid.SizeChanged += (_, args) =>
            {
                bool compact = args.NewSize.Width < 620;
                if (compactLayout == compact) return;
                compactLayout = compact;
                grid.ColumnSpacing = compact ? 0 : 14;
                grid.RowSpacing = compact ? 10 : 0;
                grid.ColumnDefinitions[0].Width = compact
                    ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                grid.ColumnDefinitions[1].Width = compact
                    ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
                Grid.SetRow(contentPanel, compact ? 1 : 0);
                Grid.SetColumn(contentPanel, compact ? 0 : 1);
            };

            card.Child = grid;
            return card;
        }

        private static Button GalleryActionButton(string caption)
        {
            var button = new Button { Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(button, caption);
            return button;
        }

        // Keep the original children and tab order when the media card resizes.
        private sealed class GalleryActionPanel : Panel
        {
            private bool _oneRow;

            protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
            {
                Span<double> widths = Children.Count <= 8 ? stackalloc double[Children.Count] : new double[Children.Count];
                for (int i = 0; i < Children.Count; i++)
                {
                    Children[i].Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    widths[i] = Children[i].DesiredSize.Width;
                }

                _oneRow = MediaGalleryActionLayout.FitsSingleRow(availableSize.Width, widths);
                double width = 0, height = 0;
                foreach (UIElement child in Children)
                {
                    if (!_oneRow)
                        child.Measure(new Windows.Foundation.Size(availableSize.Width, double.PositiveInfinity));
                    width = _oneRow ? width + child.DesiredSize.Width : Math.Max(width, child.DesiredSize.Width);
                    height = _oneRow ? Math.Max(height, child.DesiredSize.Height) : height + child.DesiredSize.Height;
                }
                double gaps = Math.Max(0, Children.Count - 1) * MediaGalleryActionLayout.Gap;
                return new Windows.Foundation.Size(Math.Min(availableSize.Width, width + (_oneRow ? gaps : 0)),
                    height + (_oneRow ? 0 : gaps));
            }

            protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
            {
                double offset = 0;
                foreach (UIElement child in Children)
                {
                    double remaining = Math.Max(0, finalSize.Width - (_oneRow ? offset : 0));
                    double width = _oneRow ? Math.Min(remaining, child.DesiredSize.Width) : remaining;
                    child.Arrange(new Windows.Foundation.Rect(_oneRow ? offset : 0, _oneRow ? 0 : offset,
                        width, child.DesiredSize.Height));
                    offset += (_oneRow ? child.DesiredSize.Width : child.DesiredSize.Height) + MediaGalleryActionLayout.Gap;
                }
                return finalSize;
            }
        }

        private async Task ShowDetailsAsync(MediaGalleryItem item)
        {
            // Cached Projects can collapse without unloading this gallery child.
            const int maximumPreviewAncestors = 64;
            var ancestry = new List<DependencyObject>();
            var originRoot = XamlRoot;
            if (originRoot == null || !IsLoaded) return;
            for (DependencyObject? node = this; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (ancestry.Count == maximumPreviewAncestors
                    || node is UIElement { Visibility: not Visibility.Visible }) return;
                ancestry.Add(node);
            }

            // The heavy preview is created only for a deliberate user action.
            // Check the local file on demand; do not restart an incomplete job.
            var details = new StackPanel { Spacing = 8 };
            var previewHost = new StackPanel { Spacing = 6 };
            details.Children.Add(previewHost);
            var previewStatus = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.80
            };
            AutomationProperties.SetAutomationId(previewStatus, "MediaGallery_PreviewStatus_Text");
            details.Children.Add(previewStatus);

            bool italian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
            var recheck = new Button
            {
                Content = italian ? "Ricontrolla il file" : "Recheck local file",
                HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(recheck, "MediaGallery_PreviewRecheck_Button");
            AutomationProperties.SetName(recheck, italian
                ? "Controlla di nuovo il file locale senza avviare una generazione"
                : "Recheck the local file without starting a generation");
            details.Children.Add(recheck);

            Image? previewImage = null;
            ExceptionRoutedEventHandler? imageFailed = null;
            MediaPlayerElement? previewPlayer = null;
            Windows.Media.Playback.MediaPlayer? videoPlayer = null;
            Windows.Foundation.TypedEventHandler<Windows.Media.Playback.MediaPlayer,
                Windows.Media.Playback.MediaPlayerFailedEventArgs>? videoFailed = null;
            bool closed = false;
            ContentDialog? dialog = null;

            bool OwnsPreviewVisit()
            {
                if (closed || !IsLoaded || !ReferenceEquals(XamlRoot, originRoot)) return false;
                DependencyObject? node = this;
                foreach (DependencyObject expected in ancestry)
                {
                    if (!ReferenceEquals(node, expected)
                        || expected is UIElement { Visibility: not Visibility.Visible }) return false;
                    node = VisualTreeHelper.GetParent(expected);
                }
                return node == null;
            }

            void ReleaseImagePreview()
            {
                Image? previous = previewImage;
                previewImage = null;
                if (previous == null) return;
                if (imageFailed != null) previous.ImageFailed -= imageFailed;
                imageFailed = null;
                try { previous.Source = null; }
                catch (Exception ex) { Log.Write("Media Gallery image preview release: " + ex.GetType().Name); }
            }
            void ReleaseVideoPreview()
            {
                var previous = Interlocked.Exchange(ref videoPlayer, null);
                MediaPlayerElement? element = previewPlayer;
                previewPlayer = null;
                if (previous == null) return;
                if (videoFailed != null) previous.MediaFailed -= videoFailed;
                videoFailed = null;
                try { previous.Pause(); }
                catch (Exception ex) { Log.Write("Media Gallery preview pause: " + ex.GetType().Name); }
                try { previous.Source = null; }
                catch (Exception ex) { Log.Write("Media Gallery preview release: " + ex.GetType().Name); }
                try { if (element != null) element.Source = null; }
                catch (Exception ex) { Log.Write("Media Gallery preview detach: " + ex.GetType().Name); }
                try { previous.Dispose(); }
                catch (Exception ex) { Log.Write("Media Gallery preview dispose: " + ex.GetType().Name); }
            }

            void RetirePreview()
            {
                if (closed) return;
                closed = true;
                ReleaseImagePreview();
                ReleaseVideoPreview();
                previewHost.Children.Clear();
                previewStatus.Text = string.Empty;
                if (dialog == null) return;
                try { dialog.Content = null; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }

            void StopVideoForGaming()
            {
                ReleaseVideoPreview();
                previewHost.Children.Clear();
                previewStatus.Text = italian
                    ? "Gaming attivo: anteprima video sospesa. Ricontrolla il file dopo aver chiuso il gioco."
                    : "Gaming stopped video preview. Recheck the file after closing the game.";
            }

            void RenderPreview()
            {
                if (!OwnsPreviewVisit()) { RetirePreview(); return; }
                ReleaseImagePreview();
                ReleaseVideoPreview();
                previewHost.Children.Clear();
                MediaGalleryOutputState state = MediaGalleryOutputRecovery.Inspect(item);
                previewStatus.Text = MediaGalleryOutputRecovery.Guidance(state, italian);
                if (state != MediaGalleryOutputState.Ready)
                    return;

                MediaGalleryPreviewKind preview = MediaGalleryPreviewPolicy.KindFor(item);
                if (preview == MediaGalleryPreviewKind.Unavailable)
                {
                    previewStatus.Text = italian
                        ? "Anteprima non disponibile: il file potrebbe essere cambiato. Ricontrolla il percorso."
                        : "Preview unavailable: the file may have changed. Recheck its location.";
                    return;
                }

                if (preview == MediaGalleryPreviewKind.Video
                    && (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()))
                {
                    previewStatus.Text = italian
                        ? "Gaming attivo: chiudi il gioco prima di riprodurre il video."
                        : "Gaming is active: close the game before playing this video.";
                    return;
                }

                try
                {
                    if (preview == MediaGalleryPreviewKind.Image)
                    {
                        var imagePreview = new Image
                        {
                            Stretch = Stretch.Uniform,
                            MaxHeight = 320,
                            MaxWidth = 600,
                            HorizontalAlignment = HorizontalAlignment.Left
                        };
                        AutomationProperties.SetAutomationId(imagePreview, "MediaGallery_DetailImagePreview");
                        AutomationProperties.SetName(imagePreview, T("Local image preview: ", "Anteprima immagine locale: ") + item.Title);
                        previewImage = imagePreview;
                        imageFailed = (_, _) =>
                        {
                            if (!OwnsPreviewVisit()) { RetirePreview(); return; }
                            if (!ReferenceEquals(previewImage, imagePreview)) return;
                            ReleaseImagePreview();
                            previewHost.Children.Clear();
                            previewStatus.Text = italian
                                ? "L'immagine non è decodificabile. Il file non verrà modificato."
                                : "The image could not be decoded. The original file will not be modified.";
                        };
                        imagePreview.ImageFailed += imageFailed;
                        previewHost.Children.Add(imagePreview);
                        var bitmap = new BitmapImage
                        {
                            DecodePixelWidth = MediaGalleryPreviewPolicy.PreviewDecodeWidth
                        };
                        imagePreview.Source = bitmap;
                        bitmap.UriSource = new Uri(item.FilePath);
                    }
                    else
                    {
                        var player = new Windows.Media.Playback.MediaPlayer { AutoPlay = false };
                        Volatile.Write(ref videoPlayer, player);
                        videoFailed = (_, _) => DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!OwnsPreviewVisit()) { RetirePreview(); return; }
                            if (!ReferenceEquals(videoPlayer, player)) return;
                            ReleaseVideoPreview();
                            previewHost.Children.Clear();
                            previewStatus.Text = italian
                                ? "Il video non è decodificabile in locale. Restano accessibili metadati e percorso."
                                : "This video could not be decoded locally. Metadata and file location are still available.";
                        });
                        player.MediaFailed += videoFailed;
                        previewPlayer = new MediaPlayerElement
                        {
                            AreTransportControlsEnabled = true,
                            AutoPlay = false,
                            MaxWidth = 520,
                            Height = 294,
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        };
                        AutomationProperties.SetAutomationId(previewPlayer, "MediaGallery_DetailVideoPreview");
                        AutomationProperties.SetName(previewPlayer, T("Local video preview: ", "Anteprima video locale: ") + item.Title);
                        previewPlayer.SetMediaPlayer(player);
                        previewHost.Children.Add(previewPlayer);
                        if (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive())
                        {
                            StopVideoForGaming();
                            return;
                        }
                        player.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(item.FilePath));
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("Media Gallery preview unavailable: " + ex.GetType().Name);
                    ReleaseImagePreview();
                    ReleaseVideoPreview();
                    previewHost.Children.Clear();
                    previewStatus.Text = italian
                        ? "Anteprima non disponibile. Restano accessibili metadati e percorso del file."
                        : "Preview unavailable. You can still inspect metadata and the file location.";
                }
            }

            recheck.Click += (_, _) => RenderPreview();

            // Full metadata remains inspectable while preview is missing,
            // generating, empty, interrupted or has an unsupported codec.
            details.Children.Add(new TextBlock { Text = T("Prompt", "Prompt"), FontWeight = FontWeights.SemiBold });
            var prompt = new TextBox
            {
                Text = item.Prompt ?? string.Empty,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 108
            };
            AutomationProperties.SetAutomationId(prompt, $"MediaGallery_FullPrompt_{item.Id}");
            details.Children.Add(prompt);
            details.Children.Add(new TextBlock { Text = T("Metadata", "Metadati"), FontWeight = FontWeights.SemiBold });
            details.Children.Add(new TextBlock { Text = item.FormattedDetails, TextWrapping = TextWrapping.Wrap });
            details.Children.Add(new TextBlock { Text = T("File location", "Percorso file"), FontWeight = FontWeights.SemiBold });
            var path = new TextBox { Text = item.FilePath, IsReadOnly = true };
            AutomationProperties.SetAutomationId(path, $"MediaGallery_Path_{item.Id}");
            details.Children.Add(path);

            dialog = new ContentDialog
            {
                Title = string.IsNullOrWhiteSpace(item.Title) ? T("Media details", "Dettagli multimediali") : item.Title,
                Content = new ScrollViewer { Content = details, MaxHeight = 420 },
                CloseButtonText = italian ? "Chiudi" : "Close",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = originRoot
            };

            // Gaming can begin in another workspace while the modal is open.
            // Release existing decoder resources but never auto-resume playback.
            EventHandler onGamingChange = (_, _) =>
            {
                if (!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()) return;
                var player = Volatile.Read(ref videoPlayer);
                if (player == null) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!OwnsPreviewVisit()) { RetirePreview(); return; }
                    if (!ReferenceEquals(videoPlayer, player)) return;
                    StopVideoForGaming();
                });
            };
            var visibilityWatches = new List<(UIElement Element, long Token)>();
            var unloadWatches = new List<FrameworkElement>();
            void OnOriginUnloaded(object sender, RoutedEventArgs args) => RetirePreview();
            GamingManager.Current.StateChanged += onGamingChange;
            try
            {
                foreach (DependencyObject ancestor in ancestry)
                {
                    if (ancestor is UIElement element)
                    {
                        long token = element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) =>
                        {
                            if (sender is UIElement { Visibility: not Visibility.Visible }) RetirePreview();
                        });
                        visibilityWatches.Add((element, token));
                    }
                    if (ancestor is FrameworkElement framework)
                    {
                        framework.Unloaded += OnOriginUnloaded;
                        unloadWatches.Add(framework);
                    }
                }
                if (!OwnsPreviewVisit()) { RetirePreview(); return; }
                RenderPreview();
                if (OwnsPreviewVisit()) await dialog.ShowAsync();
            }
            finally
            {
                // A normal close needs the same resource cleanup, but does not hide again.
                closed = true;
                GamingManager.Current.StateChanged -= onGamingChange;
                foreach (var (element, token) in visibilityWatches)
                    element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
                foreach (FrameworkElement framework in unloadWatches)
                    framework.Unloaded -= OnOriginUnloaded;
                ReleaseImagePreview();
                ReleaseVideoPreview();
                previewHost.Children.Clear();
            }
        }

        private static bool CanPermanentlyDelete(MediaGalleryItem item)
        {
            // Only the app's generated folders or the owner's explicit output
            // folders qualify. Imported or external Artifact ContentRefs are
            // not owned merely because they are visible in this gallery.
            if (item.IsVideo)
                return MediaGalleryBrowser.CanDelete(item,
                    AppPaths.GeneratedVideosDir, SettingsStore.Current.Data.GeneratedVideosFolder);
            if (item.IsImage)
                return MediaGalleryBrowser.CanDelete(item,
                    AppPaths.GeneratedImagesDir, SettingsStore.Current.Data.GeneratedImagesFolder);
            return false;
        }

        private async Task HandleDeleteWithConfirmationAsync(MediaGalleryItem item)
        {
            if (!CanPermanentlyDelete(item))
            {
                _status.Text = T("This file is outside the verified generated-media folders or has changed. PaRuX will not delete an external or linked file. Use your file manager if you own it.", "Questo file si trova al di fuori delle cartelle verificate dei file multimediali generati o è cambiato. PaRuX non eliminerà un file esterno o collegato. Usa la gestione file se ne sei il proprietario.");
                return;
            }
            _deleteCoordinator.RequestDelete(item.Id, item.Title, item.FilePath);

            var confirmDialog = new ContentDialog
            {
                Title = T("Delete Media Output", "Elimina output multimediale"),
                Content = T($"Are you sure you want to permanently delete '{item.Title}'?\n\nPath: {item.FilePath}\n\nThis action cannot be undone.", $"Sei sicuro di voler eliminare definitivamente '{item.Title}'?\n\nPercorso: {item.FilePath}\n\nQuesta azione non può essere annullata."),
                PrimaryButtonText = T("Delete", "Elimina"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            ContentDialogResult result = await confirmDialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                _deleteCoordinator.CancelDelete(item.Id);
                _status.Text = T("Deletion cancelled.", "Eliminazione annullata.");
                return;
            }

            DeleteConfirmationResult delResult = _deleteCoordinator.ConfirmDelete(item.Id, path =>
            {
                // Re-check at the last possible moment: the configured output
                // folder, file identity or a directory junction can change
                // while the confirmation dialog is open.
                if (!CanPermanentlyDelete(item))
                    throw new InvalidOperationException(
                        "The output is no longer within a verified generated-media folder.");
                if (File.Exists(path))
                {
                    File.Delete(path);
                    return true;
                }
                return false;
            });

            if (delResult.Success)
            {
                if (!string.IsNullOrWhiteSpace(item.ArtifactId))
                {
                    try
                    {
                        await ArtifactWorkspaceClient.Current.SetStatusAsync(item.ArtifactId, "deleted", CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Artifact status set to deleted notice: " + ex.Message);
                    }
                }

                _allItems.RemoveAll(i => i.Id == item.Id);
                ApplyFilterAndSort();
                _status.Text = T($"Permanently deleted media output '{item.Title}'.", $"Output multimediale '{item.Title}' eliminato definitivamente.");
                ItemDeleted?.Invoke(this, item);
            }
            else
            {
                _status.Text = T("Delete failed: ", "Eliminazione non riuscita: ") + (delResult.Error ?? T("unknown error", "errore sconosciuto"));
            }
        }
    }
}
