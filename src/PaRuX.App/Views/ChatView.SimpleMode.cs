using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class ChatView
    {
        private bool _simpleModeFolderEventsAttached;
        private bool _isSimpleMode;
        private List<ManagedModelInfo> _chatModelCatalog = new List<ManagedModelInfo>();
        private bool _allModelsBrowserOpen;
        private bool _pickerInventoryRefreshInFlight;
        private string? _pickerInventoryNotice;

        private static bool ChatItalian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

        // ---- Model picker (Simple mode) ------------------------------------------------------------------------------
        // The model badge opens this menu. It is a thin skin over the existing selector: choosing an entry selects the matching
        // ComboBox item, so persistence in Core, the manual lock and the way back to Auto are exactly what Advanced mode uses.

        private async void SimpleModeModelMenu_Opening(object? sender, object e)
        {
            bool loadedBefore = ModelSelector.Items.Count > 0;
            BuildSimpleModeModelMenu();
            _ = RefreshPickerContextAsync();
            if (loadedBefore) return;
            await LoadModelSelectorAsync();
            BuildSimpleModeModelMenu();
        }

        private void BuildSimpleModeModelMenu()
        {
            bool it = ChatItalian;
            IList<MenuFlyoutItemBase> items = SimpleModeModelMenu.Items;
            items.Clear();

            string current = NormalizeSavedModelSelection(SettingsStore.Current.Data.ChatModelSelection);
            bool auto = string.IsNullOrEmpty(current) || current.StartsWith("parux-auto:", StringComparison.OrdinalIgnoreCase);

            var autoItem = new RadioMenuFlyoutItem
            {
                Text = it ? "Auto · sceglie PaRuX (consigliato)" : "Auto · PaRuX picks (recommended)",
                GroupName = "ChatModel",
                IsChecked = auto
            };
            ToolTipService.SetToolTip(autoItem, it
                ? "PaRuX usa il modello più adatto a ogni domanda tra quelli installati."
                : "PaRuX uses the most suitable installed model for each question.");
            AutomationProperties.SetAutomationId(autoItem, "Chat_SimpleMode_ModelPicker_Auto");
            string autoSelector = auto && !string.IsNullOrEmpty(current) ? current : "parux-auto:balanced";
            autoItem.Click += async (_, _) => await ApplyChatModelChoiceAsync(autoSelector);
            items.Add(autoItem);

            items.Add(new MenuFlyoutSeparator());
            string pinnedFile = current.StartsWith("parux-manual:", StringComparison.OrdinalIgnoreCase)
                ? current.Substring("parux-manual:".Length) : string.Empty;
            if (!string.IsNullOrEmpty(pinnedFile) && !ChatPickerInventoryRefresh.HasExactPin(_chatModelCatalog, pinnedFile))
                items.Add(new MenuFlyoutItem
                {
                    Text = (it ? "Modello fissato non elencato: " : "Pinned model not listed: ") + pinnedFile,
                    IsEnabled = false
                });
            if (_chatModelCatalog.Count == 0)
            {
                items.Add(new MenuFlyoutItem { Text = it ? "Nessun modello installato" : "No models installed yet", IsEnabled = false });
            }
            else
            {
                // Keep the exact manually chosen model visible even when it would sort outside the quick list.
                ChatModelPickerPolicy.QuickLayoutResult layout = ChatModelPickerPolicy.QuickLayout(
                    _chatModelCatalog, pinnedFile, SettingsStore.Current.Data.ChatModelFavourites,
                    SettingsStore.Current.Data.ChatModelRecents);
                void AddGroup(string headerEn, string headerIt, IReadOnlyList<ManagedModelInfo> group)
                {
                    if (group.Count == 0) return;
                    items.Add(new MenuFlyoutItem { Text = it ? headerIt : headerEn, IsEnabled = false });
                    foreach (ManagedModelInfo model in group) items.Add(BuildQuickModelItem(model, current, it));
                }
                AddGroup("Favourites", "Preferiti", layout.Favourites);
                AddGroup("Recent", "Recenti", layout.Recent);
                AddGroup("Your models (always uses the one you pick)", "I tuoi modelli (usa sempre quello scelto)", layout.Others);

                if (!string.IsNullOrEmpty(pinnedFile) && _chatModelCatalog.Any(m =>
                        string.Equals(m.FileName, pinnedFile, StringComparison.OrdinalIgnoreCase)))
                {
                    bool starred = SettingsStore.Current.Data.ChatModelFavourites.Contains(pinnedFile, StringComparer.OrdinalIgnoreCase);
                    var star = new MenuFlyoutItem
                    {
                        Text = starred
                            ? (it ? "Rimuovi il modello attuale dai preferiti" : "Remove current model from favourites")
                            : (it ? "Aggiungi il modello attuale ai preferiti" : "Add current model to favourites"),
                        Icon = new FontIcon { Glyph = starred ? "" : "" }
                    };
                    AutomationProperties.SetAutomationId(star, "Chat_SimpleMode_ModelPicker_Favourite");
                    star.Click += (_, _) => ToggleCurrentModelFavourite(pinnedFile);
                    items.Add(star);
                }
            }

            var refreshModels = new MenuFlyoutItem
            {
                Text = it ? "Aggiorna modelli installati" : "Refresh installed models",
                IsEnabled = !_pickerInventoryRefreshInFlight
            };
            AutomationProperties.SetAutomationId(refreshModels, "Chat_SimpleMode_ModelPicker_RefreshInstalled");
            refreshModels.Click += async (_, _) => await RefreshPickerInventoryAsync();
            items.Add(refreshModels);
            if (_pickerInventoryNotice is { } notice)
                items.Add(new MenuFlyoutItem { Text = notice, IsEnabled = false });

            AppendPickerHonestState(items, it);
            items.Add(new MenuFlyoutSeparator());
            if (_chatModelCatalog.Count > ChatModelPickerPolicy.QuickChoices)
            {
                var browse = new MenuFlyoutItem
                {
                    Text = it ? "Cerca tra tutti i modelli installati…" : "Find any installed model…"
                };
                AutomationProperties.SetAutomationId(browse, "Chat_SimpleMode_ModelPicker_BrowseAll");
                browse.Click += async (_, _) => await BrowseAllLocalModelsAsync();
                items.Add(browse);
            }
            var more = new MenuFlyoutItem { Text = it ? "Scopri e scarica modelli…" : "Discover and download models…", Icon = new FontIcon { Glyph = "" } };
            AutomationProperties.SetAutomationId(more, "Chat_SimpleMode_ModelPicker_GetMore");
            more.Click += (_, _) => App.MainWin?.ShowModelHubDiscover();
            items.Add(more);
        }

        private async Task RefreshPickerInventoryAsync()
        {
            XamlRoot? root = XamlRoot;
            if (_pickerInventoryRefreshInFlight || _suppressModelSelectorEvents || root is null
                || !IsLoaded || Visibility != Visibility.Visible || !_isSimpleMode) return;

            string selected = NormalizeSavedModelSelection(SettingsStore.Current.Data.ChatModelSelection);
            object? priorItem = ModelSelector.SelectedItem;
            bool OwnsPicker() => IsLoaded && _isSimpleMode && Visibility == Visibility.Visible
                && ReferenceEquals(root, XamlRoot) && !_suppressModelSelectorEvents
                && ReferenceEquals(ModelSelector.SelectedItem, priorItem)
                && NormalizeSavedModelSelection(SettingsStore.Current.Data.ChatModelSelection) == selected;

            bool it = ChatItalian;
            void ReportUnavailable()
            {
                string message = it
                    ? "Impossibile aggiornare i modelli installati. L'elenco precedente e la scelta restano invariati."
                    : "Could not refresh installed models. The previous list and selection were kept.";
                _pickerInventoryNotice = message;
                ShowTransientStatus(message);
            }

            _pickerInventoryRefreshInFlight = true;
            try
            {
                if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
                {
                    if (OwnsPicker()) ReportUnavailable();
                    return;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var models = await ModelDownloadClient.Current.ReadReviewedManagedModelsAsync(peer, timeout.Token);
                if (!OwnsPicker()) return;
                if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer || !ChatPickerInventoryRefresh.IsUsable(models))
                {
                    ReportUnavailable();
                    return;
                }

                _suppressModelSelectorEvents = true;
                try
                {
                    _chatModelCatalog = models;
                    ProjectChatModelChoices(selected, models);
                    AddUnreadableModelPreferenceNotice();
                }
                finally { _suppressModelSelectorEvents = false; }
                _pickerInventoryNotice = null;
                ShowTransientStatus(it ? "Modelli installati aggiornati. La scelta non è cambiata."
                                       : "Installed models refreshed. Your selection did not change.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (OwnsPicker()) ReportUnavailable();
            }
            finally
            {
                _pickerInventoryRefreshInFlight = false;
                if (IsLoaded && _isSimpleMode && Visibility == Visibility.Visible && ReferenceEquals(root, XamlRoot))
                    BuildSimpleModeModelMenu();
            }
        }

        // ---- Picker context: real hardware fit and transfer state ---------------------------------------------------------
        private RuntimeManagerHardwareStatus? _pickerHardware;
        private List<ModelDownloadStatus> _pickerDownloads = new List<ModelDownloadStatus>();
        private DateTime _pickerContextAtUtc = DateTime.MinValue;
        private bool _pickerContextBusy;
        private bool _pickerDownloadStateKnown;
        private bool _pickerTransferCommandBusy;
        private int _pickerTransferGeneration;

        /// <summary>Refreshes hardware fit and server transfer state on open, without blocking the picker.</summary>
        private async Task RefreshPickerContextAsync()
        {
            if (_pickerTransferCommandBusy || _pickerContextBusy || (DateTime.UtcNow - _pickerContextAtUtc).TotalSeconds < 5) return;
            _pickerContextBusy = true;
            int transferGeneration = _pickerTransferGeneration;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                Task<RuntimeManagerHardwareStatus?> hw = ReadPickerHardwareAsync(cts.Token);
                Task<List<ModelDownloadStatus>?> dl = ReadPickerDownloadsAsync(cts.Token);
                await Task.WhenAll(hw, dl);
                if (hw.Result != null) _pickerHardware = hw.Result;
                if (transferGeneration == _pickerTransferGeneration)
                {
                    _pickerContextAtUtc = DateTime.UtcNow;
                    SetPickerDownloads(dl.Result);
                    BuildSimpleModeModelMenu();
                }
            }
            finally { _pickerContextBusy = false; }
        }

        private static async Task<RuntimeManagerHardwareStatus?> ReadPickerHardwareAsync(CancellationToken token)
        {
            try { return await RuntimeManagerClient.Current.GetStatusAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }

        private static async Task<List<ModelDownloadStatus>?> ReadPickerDownloadsAsync(CancellationToken token)
        {
            try { return await ModelDownloadClient.Current.ListDownloadsAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }

        private void SetPickerDownloads(List<ModelDownloadStatus>? downloads)
        {
            _pickerDownloadStateKnown = downloads != null;
            _pickerDownloads = downloads ?? new List<ModelDownloadStatus>();
        }

        private MenuFlyoutItemBase BuildQuickModelItem(ManagedModelInfo model, string current, bool it)
        {
            string selector = "parux-manual:" + model.FileName;
            string label = ModelHubRowPresentation.CompactManualLabel(model.Alias, model.FileName);
            string size = model.SizeBytes > 0 ? " · " + ModelHubStartPresenter.FormatSize(model.SizeBytes) : string.Empty;
            DiscoverFit fit = PickerFit(model);
            string fitText = fit == DiscoverFit.Unknown ? string.Empty
                : " · " + ModelDiscoverPolicy.FitGlyph(fit) + " " + ModelDiscoverPolicy.FitLabel(fit, it);
            var item = new RadioMenuFlyoutItem
            {
                Text = label + size + fitText,
                GroupName = "ChatModel",
                IsChecked = string.Equals(current, selector, StringComparison.OrdinalIgnoreCase)
            };
            ToolTipService.SetToolTip(item, model.FileName + " · " + model.Quantization);
            AutomationProperties.SetName(item, (it ? "Modello " : "Model ") + label + ". File " + model.FileName + " · " + model.Quantization
                + (fit == DiscoverFit.Unknown ? string.Empty : ". " + ModelDiscoverPolicy.FitLabel(fit, it)));
            item.Click += async (_, _) => await ApplyChatModelChoiceAsync(selector);
            return item;
        }

        private DiscoverFit PickerFit(ManagedModelInfo model)
        {
            if (_pickerHardware == null || model.SizeBytes <= 0) return DiscoverFit.Unknown;
            try
            {
                ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(model.SizeBytes, _pickerHardware);
                return ModelDiscoverPolicy.FitFromEstimate(estimate);
            }
            catch { return DiscoverFit.Unknown; }
        }

        private void ToggleCurrentModelFavourite(string file)
        {
            (List<string> list, bool changed) = ChatModelPickerPolicy.ToggleFavourite(
                SettingsStore.Current.Data.ChatModelFavourites, file);
            if (!changed)
            {
                ShowTransientStatus(ChatItalian
                    ? "Hai già " + ChatModelPickerPolicy.MaxFavourites + " preferiti. Rimuovine uno prima."
                    : "You already have " + ChatModelPickerPolicy.MaxFavourites + " favourites. Remove one first.");
                return;
            }
            SettingsStore.Current.Data.ChatModelFavourites = list;
            SettingsStore.Current.Save();
            ShowTransientStatus(list.Contains(file, StringComparer.OrdinalIgnoreCase)
                ? (ChatItalian ? "Aggiunto ai preferiti." : "Added to favourites.")
                : (ChatItalian ? "Rimosso dai preferiti." : "Removed from favourites."));
        }

        private enum PickerTransferAction { Pause, Resume, Cancel }

        /// <summary>Keep the menu small: latest active and latest resumable/failed transfer, with Model Hub for all jobs.</summary>
        private void AppendPickerHonestState(IList<MenuFlyoutItemBase> items, bool it)
        {
            if (!_pickerDownloadStateKnown)
            {
                items.Add(new MenuFlyoutSeparator());
                items.Add(new MenuFlyoutItem
                {
                    Text = _pickerContextAtUtc == DateTime.MinValue
                        ? (it ? "Ricerca dei download…" : "Checking downloads…")
                        : (it ? "Stato dei download non disponibile" : "Download status unavailable"),
                    IsEnabled = false
                });
                return;
            }

            ModelDownloadStatus? active = _pickerDownloads.Where(j => ModelDownloadStatusPolicy.IsActive(j.Status))
                .OrderByDescending(j => j.UpdatedUtc).FirstOrDefault();
            ModelDownloadStatus? attention = _pickerDownloads.Where(j => j.Status is "paused" or "failed")
                .OrderBy(j => j.Status != "paused").ThenByDescending(j => j.UpdatedUtc).FirstOrDefault();
            if (active == null && attention == null) return;
            items.Add(new MenuFlyoutSeparator());

            void AddTransfer(ModelDownloadStatus job, string automationId)
            {
                string percent = job.TotalBytes > 0
                    ? " · " + (int)Math.Round(Math.Clamp(100.0 * job.BytesDownloaded / job.TotalBytes, 0, 100)) + "%" : string.Empty;
                string status = ModelDownloadPresentationPolicy.DescribeStatus(job);
                var transfer = new MenuFlyoutSubItem
                {
                    Text = job.FileName + " · " + status + percent,
                    Icon = new FontIcon { Glyph = "" }
                };
                AutomationProperties.SetAutomationId(transfer, automationId);
                AutomationProperties.SetName(transfer, transfer.Text);

                void AddAction(PickerTransferAction action, string label)
                {
                    if (!PickerTransferAllowed(job, action)) return;
                    var item = new MenuFlyoutItem { Text = label, IsEnabled = !_pickerTransferCommandBusy };
                    AutomationProperties.SetAutomationId(item, automationId + "_" + action);
                    AutomationProperties.SetName(item, label + ": " + job.FileName);
                    item.Click += async (_, _) => await RunPickerTransferActionAsync(job, action);
                    transfer.Items.Add(item);
                }

                AddAction(PickerTransferAction.Pause, it ? "Metti in pausa" : "Pause download");
                AddAction(PickerTransferAction.Resume, it ? "Riprendi download" : "Resume download");
                AddAction(PickerTransferAction.Cancel, it ? "Annulla download…" : "Cancel download…");

                var manage = new MenuFlyoutItem { Text = it ? "Apri nel Model Hub" : "Open in Model Hub" };
                manage.Click += (_, _) => App.MainWin?.ShowModelHubDiscover();
                transfer.Items.Add(manage);
                items.Add(transfer);
            }

            if (active != null) AddTransfer(active, "Chat_SimpleMode_ModelPicker_DownloadState");
            if (attention != null) AddTransfer(attention, "Chat_SimpleMode_ModelPicker_DownloadAttention");
        }

        private static bool PickerTransferAllowed(ModelDownloadStatus job, PickerTransferAction action) =>
            !string.IsNullOrWhiteSpace(job.Id) && (action switch
            {
                PickerTransferAction.Pause => !ModelDownloadResumeCatalog.IsSyntheticId(job.Id)
                    && ModelDownloadStatusPolicy.CanPause(job.Status),
                PickerTransferAction.Resume => ModelDownloadStatusPolicy.CanResume(job),
                PickerTransferAction.Cancel => !ModelDownloadResumeCatalog.IsSyntheticId(job.Id)
                    && (ModelDownloadStatusPolicy.IsActive(job.Status) || job.Status == "paused"),
                _ => false
            });

        private async Task RunPickerTransferActionAsync(ModelDownloadStatus selected, PickerTransferAction action)
        {
            if (_pickerTransferCommandBusy || !PickerTransferAllowed(selected, action)) return;
            _pickerTransferCommandBusy = true;
            _pickerTransferGeneration++;
            string T(string en, string it) => ChatItalian ? it : en;
            bool refresh = false;
            try
            {
                if (action == PickerTransferAction.Cancel)
                {
                    var root = XamlRoot;
                    if (root == null) return;
                    var confirm = new ContentDialog
                    {
                        XamlRoot = root,
                        Title = T("Cancel this download?", "Annullare questo download?"),
                        Content = selected.FileName + "\n\n" + T("Already downloaded data stays available to resume.",
                            "I dati già scaricati restano disponibili per riprendere il download."),
                        PrimaryButtonText = T("Cancel download", "Annulla download"),
                        CloseButtonText = T("Keep download", "Mantieni download"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary || XamlRoot != root) return;
                }

                refresh = true;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var client = ModelDownloadClient.Current;
                // Always re-read after confirmation, then verify the same unique job before sending any mutation.
                ModelDownloadStatus? current = (await client.ListDownloadsAsync(cts.Token)).FirstOrDefault(j =>
                    string.Equals(j.Id, selected.Id, StringComparison.Ordinal)
                    && j.CreatedUtc == selected.CreatedUtc
                    && string.Equals(j.FileName, selected.FileName, StringComparison.Ordinal)
                    && string.Equals(j.Revision, selected.Revision, StringComparison.Ordinal));
                if (current == null || !PickerTransferAllowed(current, action))
                {
                    ShowTransientStatus(T("That download changed. Reopen the picker to see its current state.",
                        "Il download è cambiato. Riapri il selettore per verificarne lo stato."));
                    return;
                }

                switch (action)
                {
                    case PickerTransferAction.Pause:
                        await client.PauseDownloadAsync(current.Id, cts.Token);
                        break;
                    case PickerTransferAction.Resume:
                        await client.StartDownloadAsync(new ModelDownloadRequest { ResumeFromDownloadId = current.Id }, cts.Token);
                        break;
                    case PickerTransferAction.Cancel:
                        await client.CancelDownloadAsync(current.Id, cts.Token);
                        break;
                }
                ShowTransientStatus(T("Download update requested.", "Aggiornamento del download richiesto."));
            }
            catch (Exception)
            {
                ShowTransientStatus(T("Could not confirm the download update. Check its status in Model Hub.",
                    "Impossibile confermare l’aggiornamento del download. Controlla lo stato nel Model Hub."));
            }
            finally
            {
                if (refresh)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    SetPickerDownloads(await ReadPickerDownloadsAsync(cts.Token));
                    _pickerContextAtUtc = DateTime.UtcNow;
                }
                _pickerTransferCommandBusy = false;
                if (refresh) BuildSimpleModeModelMenu();
            }
        }

        /// <summary>
        /// Bounded, searchable local model browser. Selecting a row changes
        /// the same authoritative ModelSelector as the normal flyout;
        /// Cancel, filtering and changing page have no side effects.
        /// </summary>
        private async Task BrowseAllLocalModelsAsync()
        {
            if (_allModelsBrowserOpen) return;
            _allModelsBrowserOpen = true;
            string L(string en, string it) => ChatItalian ? it : en;
            try
            {
                var query = new TextBox
                {
                    PlaceholderText = L("Search name, filename or quantization",
                        "Cerca per nome, file o quantizzazione"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 44
                };
                AutomationProperties.SetAutomationId(query, "Chat_ModelBrowser_Filter_TextBox");
                var sortPicker = new ComboBox
                {
                    Header = L("Order models by", "Ordina modelli per"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 40
                };
                sortPicker.Items.Add(new ComboBoxItem
                {
                    Content = L("Name", "Nome"), Tag = ChatModelBrowseSort.Name
                });
                sortPicker.Items.Add(new ComboBoxItem
                {
                    Content = L("Smallest download first (size only)", "File più piccolo prima (solo dimensione)"),
                    Tag = ChatModelBrowseSort.SmallestFileFirst
                });
                sortPicker.Items.Add(new ComboBoxItem
                {
                    Content = L("Previously measured speed first", "Velocità misurata in precedenza"),
                    Tag = ChatModelBrowseSort.MeasuredSpeedFirst
                });
                sortPicker.SelectedIndex = 0;
                AutomationProperties.SetAutomationId(sortPicker, "Chat_ModelBrowser_Sort_Combo");
                var choices = new ListView
                {
                    SelectionMode = ListViewSelectionMode.Single,
                    Height = 290, HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetAutomationId(choices, "Chat_ModelBrowser_Choices_List");
                var previous = new Button { Content = L("Previous", "Precedente"), MinHeight = 40 };
                var next = new Button { Content = L("Next", "Successiva"), MinHeight = 40 };
                var position = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
                AutomationProperties.SetAutomationId(previous, "Chat_ModelBrowser_Previous_Button");
                AutomationProperties.SetAutomationId(next, "Chat_ModelBrowser_Next_Button");
                AutomationProperties.SetAutomationId(position, "Chat_ModelBrowser_Page_Text");
                int pageIndex = 0;
                ContentDialog? dialog = null;
                choices.SelectionChanged += (_, _) =>
                {
                    if (dialog != null)
                        dialog.IsPrimaryButtonEnabled = choices.SelectedItem is ListViewItem;
                };
                void Render()
                {
                    ChatModelBrowseSort sort = (sortPicker.SelectedItem as ComboBoxItem)?.Tag
                        is ChatModelBrowseSort chosen ? chosen : ChatModelBrowseSort.Name;
                    ChatModelPickerPolicy.Page page =
                        ChatModelPickerPolicy.Browse(_chatModelCatalog, query.Text, pageIndex, sort);
                    pageIndex = page.PageIndex;
                    choices.Items.Clear();
                    if (dialog != null) dialog.IsPrimaryButtonEnabled = false;
                    foreach (ManagedModelInfo model in page.Visible)
                    {
                        string display = ModelHubRowPresentation.CompactManualLabel(model.Alias, model.FileName);
                        string size = model.SizeBytes > 0
                            ? ModelHubStartPresenter.FormatSize(model.SizeBytes) : "?";
                        var item = new ListViewItem
                        {
                            Content = new TextBlock
                            {
                                Text = display + " · " + model.Quantization + " · " + size
                                    + (ChatModelPickerPolicy.HasMeasuredSpeed(model)
                                        ? " · " + model.LastBenchmarkTokensPerSecond.Value.ToString("0.0")
                                            + L(" tok/s previously measured", " tok/s misurati in precedenza")
                                        : string.Empty),
                                TextWrapping = TextWrapping.Wrap
                            },
                            Tag = model.FileName, MinHeight = 44
                        };
                        ToolTipService.SetToolTip(item, model.FileName);
                        AutomationProperties.SetName(item,
                            L("Local model ", "Modello locale ") + display + " · " + model.Quantization);
                        choices.Items.Add(item);
                    }
                    previous.IsEnabled = page.PageIndex > 0;
                    next.IsEnabled = page.PageIndex + 1 < page.TotalPages;
                    position.Text = page.TotalMatches + L(" models · page ", " modelli · pagina ")
                        + (page.PageIndex + 1) + "/" + page.TotalPages;
                }
                query.TextChanged += (_, _) => { pageIndex = 0; Render(); };
                sortPicker.SelectionChanged += (_, _) => { pageIndex = 0; Render(); };
                previous.Click += (_, _) => { pageIndex--; Render(); };
                next.Click += (_, _) => { pageIndex++; Render(); };

                var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                pager.Children.Add(previous);
                pager.Children.Add(position);
                pager.Children.Add(next);

                var content = new StackPanel { Spacing = 12, MaxWidth = 570 };
                content.Children.Add(new TextBlock
                {
                    Text = L("Choose an installed local model. This does not download or start it until your next Chat turn.",
                        "Scegli un modello locale installato. Non viene scaricato né avviato fino al prossimo messaggio."),
                    TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(query);
                content.Children.Add(sortPicker);
                content.Children.Add(choices);
                content.Children.Add(pager);
                Render();
                dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = L("Your installed models", "I tuoi modelli installati"),
                    IsPrimaryButtonEnabled = false,
                    Content = content,
                    PrimaryButtonText = L("Use this model", "Usa questo modello"),
                    CloseButtonText = L("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(dialog, "Chat_ModelBrowser_Dialog");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                string? file = (choices.SelectedItem as ListViewItem)?.Tag as string;
                if (string.IsNullOrWhiteSpace(file))
                {
                    ShowTransientStatus(L("Select a model before confirming.",
                        "Seleziona un modello prima di confermare."));
                    return;
                }
                await ApplyChatModelChoiceAsync("parux-manual:" + file);
            }
            finally { _allModelsBrowserOpen = false; }
        }

        private async Task ApplyChatModelChoiceAsync(string selector)
        {
            ComboBoxItem? target = ModelSelector.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag as string, selector, StringComparison.OrdinalIgnoreCase));
            if (target is null || !target.IsEnabled)
            {
                ShowTransientStatus(ChatItalian ? "Modello non disponibile. Riapri il selettore." : "That model is not available. Reopen the picker.");
                return;
            }
            if (!ReferenceEquals(ModelSelector.SelectedItem, target)) ModelSelector.SelectedItem = target;
            await Task.CompletedTask;
        }

        /// <summary>"Model: Auto" until a manual choice is made; then the chosen model, marked as fixed.</summary>
        private string ApplyManualChoiceToBadge(string badgeText)
        {
            string selector = NormalizeSavedModelSelection(SettingsStore.Current.Data.ChatModelSelection);
            if (!selector.StartsWith("parux-manual:", StringComparison.OrdinalIgnoreCase)) return badgeText;
            string file = selector.Substring("parux-manual:".Length);
            ManagedModelInfo? model = _chatModelCatalog.FirstOrDefault(m => string.Equals(m.FileName, file, StringComparison.OrdinalIgnoreCase));
            string name = ModelHubRowPresentation.CompactManualLabel(model?.Alias, file);
            return (ChatItalian ? "Modello: " : "Model: ") + name + (ChatItalian ? " (fisso)" : " (fixed)");
        }

        public void ApplyInterfaceMode(bool advanced)
        {
            bool corporate = PaRuX.Contracts.CorporateMode.IsActive;
            if (corporate) advanced = false; // Chat stays usable even with a legacy Advanced setting.
            _isSimpleMode = !advanced;
            CodeFolderButton.Visibility = corporate || advanced ? Visibility.Collapsed : Visibility.Visible;
            // The code starter is an Advanced shortcut; Normal Chat leads with everyday starters.
            HomeCodeSuggestion.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            if (corporate)
            {
                HomeCodeSuggestion.Visibility = Visibility.Collapsed;
                HomeImageSuggestion.Visibility = Visibility.Collapsed;
                HomeHeadline.Text = ChatItalian ? "Come posso aiutarti?" : "How can I help?";
                HomeDescription.Text = ChatItalian
                    ? "Fai una domanda oppure usa i tuoi documenti. Tutto viene elaborato in locale sul PC."
                    : "Ask a question or work with your documents. Everything runs locally on this PC.";
                // Corporate ZIP ships text llama.cpp, not media/voice/coding engines.
                AttachButton.Visibility = Visibility.Collapsed;
                AttachAudioButton.Visibility = Visibility.Collapsed;
                MicButton.Visibility = Visibility.Collapsed;
                VoiceModeButton.Visibility = Visibility.Collapsed;
                TuningStatusHost.Visibility = Visibility.Collapsed;
                CodeFolderClearButton.Visibility = Visibility.Collapsed;
                ProfileSelectorScrollViewer.Visibility = Visibility.Collapsed;
            }
            AppearanceButton.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            ProfileSelectorPanel.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            ModelSelector.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            ModelRouteExplanationButton.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            QuickModelCompareButton.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            SimpleModeAnsweringModelPanel.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
            // The Corporate CPU engine is shipped beside the executable and need not
            // appear as a Runtime Manager installation. Do not show a false
            // "runtime missing" badge derived from the standard runtime inventory.
            SimpleModeRuntimeHealthPanel.Visibility = corporate || advanced
                ? Visibility.Collapsed : Visibility.Visible;
            SkillSelector.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            if (!_simpleModeFolderEventsAttached)
            {
                _simpleModeFolderEventsAttached = true;
                ProjectWorkspaceSession.Current.Changed += (_, _) =>
                    _dispatcher.TryEnqueue(RefreshCodeFolderLabel);
            }
            RefreshCodeFolderLabel();
            RefreshSimpleModeAnsweringModel();
            RefreshSimpleModeRuntimeHealth();
        }

        public void RefreshSimpleModeAnsweringModel()
        {
            ChatModelRouteInfo? route = GetCurrentChatModelRoute();

            AnsweringModelDisplayInfo info = AnsweringModelLabelFormatter.Format(route, ChatItalian);
            if (SimpleModeAnsweringModelLabel != null)
            {
                string badge = route is { IsComicReplyProjection: true } or { IsUnverifiedReplyRoute: true }
                    ? info.BadgeText : ApplyManualChoiceToBadge(info.BadgeText);
                // The composer footer badge is built in English by the formatter; keep the screen in one language.
                badge = T(badge, badge.Replace("Model: ", "Modello: ", StringComparison.Ordinal).Replace("(Manual)", "(Manuale)", StringComparison.Ordinal));
                SimpleModeAnsweringModelLabel.Text = badge;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SimpleModeAnsweringModelLabel,
                    string.Equals(badge, info.BadgeText, StringComparison.Ordinal) ? info.AccessibleName : T("Answering model: ", "Modello che risponde: ") + badge);
            }
            if (SimpleModeAnsweringModelBadge != null)
            {
                ToolTipService.SetToolTip(SimpleModeAnsweringModelBadge, info.TooltipText);
            }
            if (SimpleModeRouteReasonButton != null)
            {
                ToolTipService.SetToolTip(SimpleModeRouteReasonButton, string.IsNullOrWhiteSpace(info.OneLineReason) ? T("Why this model?", "Perché questo modello?") : info.OneLineReason);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SimpleModeRouteReasonButton, T("Why this model? ", "Perché questo modello? ") + info.OneLineReason);
            }
        }

        private void RefreshCodeFolderLabel()
        {
            string? root = SelectedSavedSymbolsRepository();
            SavedRepoSymbolsButton.Visibility = !CorporateMode.IsActive && !ChatSession.Current.Conversation.IsIncognito
                && SavedRepoSymbolSearchPolicy.RepositoryKey(root) != null
                ? Visibility.Visible : Visibility.Collapsed;
            bool hasFolder = !string.IsNullOrWhiteSpace(root);
            string name = hasFolder ? Path.GetFileName(root!.TrimEnd(Path.DirectorySeparatorChar)) : string.Empty;
            CodeFolderLabel.Text = name.Length == 0 ? T("Choose code folder", "Scegli la cartella di codice") : name;
            ToolTipService.SetToolTip(CodeFolderButton,
                name.Length == 0 ? T("Choose the repository PaRuX will work on", "Scegli il repository su cui lavorerà PaRuX") : root);
            // Icon-only button: without a name screen readers announced nothing at all.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CodeFolderButton,
                name.Length == 0 ? T("Choose code folder", "Scegli la cartella di codice") : T("Code folder: ", "Cartella di codice: ") + name + T(". Choose another", ". Sceglierne un'altra"));
            CodeFolderClearButton.Visibility = (CodeFolderButton.Visibility == Visibility.Visible && hasFolder)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void CodeFolderClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId))
            {
                ProjectWorkspaceSession.Current.SetRepositoryRoot(null);
            }
            SettingsStore.Current.Data.AgentCodingWorkspaceRoot = string.Empty;
            SettingsStore.Current.Save();
            RefreshCodeFolderLabel();
            ShowTransientStatus(T("Code folder deselected.", "Cartella di codice deselezionata."));
        }

        private async void CodeFolderButton_Click(object sender, RoutedEventArgs e)
        {
            CodeFolderButton.IsEnabled = false;
            try
            {
                string? root = await CodeHandoffService.ChooseRepositoryAsync(ProjectWorkspaceSession.Current.ProjectId);
                if (root != null)
                {
                    CodingTaskSandboxWorkspacePolicy.TryBindConversationSandboxTasks(
                        ChatSession.Current.Conversation, root);
                    RefreshCodeFolderLabel();
                    ShowTransientStatus(T("Code folder selected. Tell PaRuX what to change in this chat.", "Cartella di codice selezionata. Dì a PaRuX cosa modificare in questa chat."));
                }
            }
            catch (Exception ex)
            {
                Log.Write("Code folder selection failed: " + ex);
                UserFailureGuidance guidance = UserFailureRecoveryMapper.MapFolderSelection(ex);
                ShowTransientStatus(guidance.FormatStatusLine());
            }
            finally { CodeFolderButton.IsEnabled = true; }
        }

        public async void RefreshSimpleModeRuntimeHealth()
        {
            if (PaRuX.Contracts.CorporateMode.IsActive
                || SimpleModeRuntimeHealthPanel == null) return;
            try
            {
                var components = await RuntimeManagerClient.Current.GetComponentsAsync(System.Threading.CancellationToken.None);
                _dispatcher.TryEnqueue(() => ApplySimpleModeRuntimeHealth(components));
            }
            catch (Exception ex)
            {
                Log.Write("ChatView RefreshSimpleModeRuntimeHealth failed: " + ex.Message);
                _dispatcher.TryEnqueue(() =>
                {
                    var fallback = ComponentLifecyclePresenter.FormatSimpleModeRuntimeHealth(null);
                    ApplySimpleModeRuntimeHealthInfo(fallback);
                });
            }
        }

        public void ApplySimpleModeRuntimeHealth(System.Collections.Generic.IReadOnlyList<PaRuX.Contracts.ComponentStatus>? components)
        {
            var info = ComponentLifecyclePresenter.FormatSimpleModeRuntimeHealth(components);
            ApplySimpleModeRuntimeHealthInfo(info);
        }

        private void ApplySimpleModeRuntimeHealthInfo(SimpleModeRuntimeHealthInfo info)
        {
            if (SimpleModeRuntimeHealthLabel != null)
            {
                SimpleModeRuntimeHealthLabel.Text = T(info.BadgeText, ComponentLifecyclePresenter.BadgeToItalian(info.BadgeText));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SimpleModeRuntimeHealthLabel, info.AccessibleName);
            }
            if (SimpleModeRuntimeHealthButton != null)
            {
                ToolTipService.SetToolTip(SimpleModeRuntimeHealthButton, info.TooltipText);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SimpleModeRuntimeHealthButton, info.AccessibleName);
            }
            _homeRuntimeMissing = !info.IsInstalled && !info.IsSkipped && info.NextAction.StartsWith("Install or locate", StringComparison.Ordinal);
            ApplyHomeSetupButton();
            if (SimpleModeRuntimeHealthIcon != null)
            {
                SimpleModeRuntimeHealthIcon.Glyph = info.IsHealthy ? "\uE73E" : (info.IsInstalled ? "\uE783" : "\uE711");
            }
        }

        private bool _homeRuntimeMissing;
        private bool _homeNoModel;
        private string? _homeNoModelButtonText;

        /// <summary>One call to action on the empty chat: install the engine first, otherwise get the recommended model.</summary>
        private void ApplyHomeSetupButton()
        {
            if (HomeSetupButton == null) return;
            bool showNoModel = _homeNoModel && !_homeRuntimeMissing && !PaRuX.Contracts.CorporateMode.IsActive;
            HomeSetupButton.Visibility = _homeRuntimeMissing || showNoModel ? Visibility.Visible : Visibility.Collapsed;
            HomeSetupButton.Content = showNoModel && !string.IsNullOrEmpty(_homeNoModelButtonText)
                ? _homeNoModelButtonText
                : T("Set up local chat", "Configura la chat locale");
        }

        /// <summary>
        /// Empty chat with no installed model: show "Get a model - recommended: X" (from the Core's hardware-fit advice for this PC)
        /// instead of letting the first message fail. Silent when the advice cannot be read: the plain button still works.
        /// </summary>
        private async Task RefreshHomeNoModelCallToActionAsync(bool noModel)
        {
            if (PaRuX.Contracts.CorporateMode.IsActive) return;
            FirstModelAdvice? advice = null;
            if (noModel)
            {
                try { advice = await ModelDownloadClient.Current.GetAdviceForThisPcAsync(System.Threading.CancellationToken.None); }
                catch (Exception ex) { Log.Write("Home recommended model advice unavailable: " + ex.Message); }
            }
            _dispatcher.TryEnqueue(() =>
            {
                _homeNoModel = noModel;
                _homeNoModelButtonText = FirstModelRecommendationPresenter.GetModelButtonText(advice, ChatItalian);
                ApplyHomeSetupButton();
                if (HomeDescription != null && noModel && !_homeRuntimeMissing)
                    HomeDescription.Text = FirstModelRecommendationPresenter.NoModelDescription(advice, ChatItalian);
            });
        }

        private void HomeSetup_Click(object sender, RoutedEventArgs e) => App.MainWin?.ShowModelHub();

        private void SimpleModeRuntimeHealthButton_Click(object sender, RoutedEventArgs e)
        {
            App.MainWin?.ShowSettings();
        }
    }
}
