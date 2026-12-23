using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    /// <summary>
    /// The local sources settings card, built in code because it is a list whose rows depend on
    /// what is actually installed - a fixed XAML list of every supported app would show a user
    /// entries for four things they do not have.
    ///
    /// Each row leads with what PaRuX would read, in the app's own terms, <em>before</em> the button
    /// that selects it. Consent given after reading "Markdown notes in your vault, including
    /// sub-folders" is consent; consent given to "Connect Obsidian?" is a guess.
    /// </summary>
    public sealed partial class SettingsView
    {
        private readonly LocalSourceViewRevision _localSourceView = new();
        private readonly HashSet<Button> _localSourcePreviewsInFlight = new();

        private async Task RefreshDesktopIntegrationsAsync(LocalSourceRemovalReceipt? removal = null,
            WorkflowQueueIdentity? requiredCore = null)
        {
            if (DesktopIntegrationsList == null) return;
            LocalSourceViewRevision.Refresh refresh = _localSourceView.BeginRefresh();
            bool IsCurrent() => _localSourceView.IsCurrent(refresh);
            try
            {
                WorkflowQueueIdentity core = requiredCore ?? PaRuXServerController.TryReadReviewedCoreIdentity()
                    ?? throw new InvalidOperationException("The local Core is not available for review.");
                List<DesktopIntegrationStatus> statuses =
                    await DesktopIntegrationClient.Current.GetReviewedStatusesAsync(core, CancellationToken.None);
                if (!IsCurrent() || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return;
                RenderDesktopIntegrations(statuses, refresh, core);
                if (removal is not null)
                {
                    if (!removal.ConfirmsCurrentAbsence(statuses))
                        ShowLocalRemovalUnconfirmed();
                    else if (DesktopIntegrationsStatusText != null)
                        DesktopIntegrationsStatusText.Text = T(
                            "Local selection removed. The source files were not changed.",
                            "Selezione locale rimossa. I file della fonte non sono stati modificati.")
                            + " " + DesktopIntegrationsStatusText.Text;
                }
            }
            catch (Exception)
            {
                if (!IsCurrent()) return;
                if (removal is not null) ShowLocalRemovalUnconfirmed();
                else ShowLocalSourceFailure("Could not read the local source list. Try scanning this PC again.",
                    "Impossibile leggere l’elenco delle fonti locali. Prova a eseguire di nuovo la scansione del PC.");
            }
        }

        private void RenderDesktopIntegrations(List<DesktopIntegrationStatus> statuses, LocalSourceViewRevision.Refresh rendered,
            WorkflowQueueIdentity core)
        {
            if (DesktopIntegrationsList == null) return;
            DesktopIntegrationsList.Children.Clear();

            // The wire flag means a local path was saved, not an available
            // source or linked provider account.
            int selected = statuses.Count(s => s.Connected);
            int detected = statuses.Count(s => s.Detected && !s.Connected);
            if (DesktopIntegrationsStatusText != null)
            {
                DesktopIntegrationsStatusText.Text = selected == 0 && detected == 0
                    ? T("No local sources selected.", "Nessuna fonte locale selezionata.")
                    : T($"Selected local sources: {selected}.", $"Fonti locali selezionate: {selected}.")
                        + (detected > 0
                            ? T($" Other local sources found: {detected}.", $" Altre fonti locali trovate: {detected}.")
                            : string.Empty);
            }

            // Saved selections first, then detected sources, then the rest.
            foreach (DesktopIntegrationStatus status in statuses
                .OrderByDescending(s => s.Connected)
                .ThenByDescending(s => s.Detected)
                .ThenBy(s => s.Kind, StringComparer.Ordinal)
                .ThenBy(s => s.DisplayName, StringComparer.Ordinal))
            {
                DesktopIntegrationsList.Children.Add(BuildIntegrationRow(status, rendered, core));
            }
        }

        private Border BuildIntegrationRow(DesktopIntegrationStatus status, LocalSourceViewRevision.Refresh rendered,
            WorkflowQueueIdentity core)
        {
            var panel = new StackPanel { Spacing = 4 };

            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            heading.Children.Add(new TextBlock
            {
                Text = PaRuX.Services.BuiltInText.SourceName(status.Id, status.DisplayName, PaRuX.Services.UiText.IsItalian),
                Style = (Style)Application.Current.Resources["PaRuXBodyStrongTextStyle"],
                VerticalAlignment = VerticalAlignment.Center
            });
            heading.Children.Add(new TextBlock
            {
                Text = status.Connected ? T("Local source selected", "Fonte locale selezionata") : status.Detected ? T("Found on this PC", "Trovata su questo PC") : PaRuX.Services.BuiltInText.SourceKind(status.Kind, PaRuX.Services.UiText.IsItalian),
                Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"],
                VerticalAlignment = VerticalAlignment.Center
            });
            panel.Children.Add(heading);

            // What it reads, before the button that turns it on.
            panel.Children.Add(new TextBlock
            {
                Text = PaRuX.Services.BuiltInText.SourceReads(status.Id, status.WhatItReads, PaRuX.Services.UiText.IsItalian),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
            });

            if (status.Connected && !string.IsNullOrWhiteSpace(status.ConnectedPath))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("Selected path: ", "Percorso selezionato: ") + status.ConnectedPath
                        + (status.LastReadUtc.HasValue
                            ? T("  ·  Last read: ", "  ·  Ultima lettura: ") + status.LastItemCount + T(" items at ", " elementi alle ")
                              + status.LastReadUtc.Value.ToLocalTime().ToString("g")
                            : string.Empty),
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                });
            }
            else if (status.Detected && !string.IsNullOrWhiteSpace(status.DetectedPath))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("Found at: ", "Trovata in: ") + status.DetectedPath,
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                });
            }

            if (status.Connected && status.ReadsPaused)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("Local reads paused. This keeps the selection and does not erase existing chat history or change online account permissions.",
                        "Letture locali in pausa. La selezione resta salvata; la cronologia delle chat e i permessi degli account online non cambiano."),
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                });
            }

            if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("The last read of this source failed. Verify the file or folder is available and try Preview.",
                        "L’ultima lettura di questa fonte non è riuscita. Verifica che il file o la cartella siano disponibili e prova l’anteprima."),
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                });
            }

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 4, 0, 0)
            };
            string id = status.Id;

            if (status.Connected)
            {
                if (!status.ReadsPaused && status.SelectionRevision is Guid previewRevision && previewRevision != Guid.Empty)
                {
                    var preview = new Button { Content = T("Show me what it reads", "Mostrami cosa legge") };
                    preview.Click += async (_, _) => await PreviewDesktopIntegrationAsync(id, previewRevision, status.DisplayName, rendered, preview);
                    buttons.Children.Add(preview);
                }

                if (status.SelectionRevision is Guid revision && revision != Guid.Empty)
                {
                    bool pause = !status.ReadsPaused;
                    var readPolicy = new Button
                    {
                        Content = pause ? T("Pause local reads", "Metti in pausa le letture locali")
                            : T("Resume local reads", "Riprendi le letture locali")
                    };
                    readPolicy.Click += async (_, _) =>
                    {
                        readPolicy.IsEnabled = false;
                        try { await SetLocalSourceReadPolicyAsync(id, revision, pause); }
                        finally { readPolicy.IsEnabled = true; }
                    };
                    panel.Children.Add(readPolicy);
                }

                if (status.SelectionRevision is Guid reviewed && reviewed != Guid.Empty)
                {
                    var disconnect = new Button { Content = T("Remove local selection", "Rimuovi selezione locale") };
                    disconnect.Click += async (_, _) =>
                    {
                        if (!disconnect.IsEnabled || !disconnect.IsLoaded || !_localSourceView.IsCurrent(rendered)) return;
                        disconnect.IsEnabled = false; // A refreshed row, not this consumed button, can offer another action.
                        await DisconnectDesktopIntegrationAsync(id, reviewed);
                    };
                    buttons.Children.Add(disconnect);
                }
            }
            else if (LocalSourceConnectPrecondition.TryRead(status.ReviewedConnectPrecondition, out var expected)
                && expected.RequiresAbsence && status.SelectionRevision is null)
            {
                if (status.Detected && !status.RequiresExplicitPath && status.DetectedPath is { } detectedPath
                    && LocalSourceViewRevision.IsExplicitLocalSelection(detectedPath))
                {
                    var connect = new Button
                    {
                        Content = T("Use local source", "Usa fonte locale"),
                        Style = (Style)Application.Current.Resources["AccentButtonStyle"]
                    };
                    connect.Click += async (_, _) => await ChooseDesktopIntegrationPathAsync(id, expected, rendered, core, connect,
                        () => Task.FromResult<string?>(detectedPath));
                    buttons.Children.Add(connect);
                }

                var choose = new Button { Content = status.Detected ? T("Choose another folder…", "Scegli un'altra cartella…") : T("Choose folder…", "Scegli la cartella…") };
                choose.Click += async (_, _) => await ChooseDesktopIntegrationPathAsync(id, expected, rendered, core, choose,
                    string.Equals(status.Kind, "bookmarks", StringComparison.OrdinalIgnoreCase) ? PickFileAsync : PickFolderAsync);
                buttons.Children.Add(choose);
            }

            else
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("A reviewed local selection is unavailable. Scan again after checking the local Core.",
                        "La selezione locale verificata non è disponibile. Ripeti la scansione dopo aver controllato il Core locale."),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            panel.Children.Add(buttons);

            return new Border
            {
                Style = (Style)Application.Current.Resources["PaRuXCardStyle"],
                Child = panel
            };
        }

        private async Task ConnectDesktopIntegrationAsync(string id, string path, LocalSourceConnectPrecondition expected,
            WorkflowQueueIdentity core, LocalSourceViewRevision.Refresh rendered, Button origin)
        {
            if (!OwnsLocalConnectionReview(rendered, core, origin)) return;
            long mutation = _localSourceView.BeginMutation();
            bool OwnsEpoch() => _localSourceView.IsCurrentSelection(mutation);
            bool OwnsVisit() => OwnsEpoch() && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                && IsLocalSourcePreviewVisible(origin);
            try
            {
                // Only the epoch predicate may be read by the socket worker.
                var receipt = await DesktopIntegrationClient.Current.ConnectReviewedSourceAsync(
                    core, id, path, expected, OwnsEpoch, CancellationToken.None);
                if (!OwnsVisit()) return;
                _localSourceView.ObserveMutationResult();
                if (receipt.Id != id || !receipt.Connected || receipt.ReadsPaused
                    || receipt.SelectionRevision is not Guid revision || revision == Guid.Empty
                    || !LocalSourceConnectPrecondition.TryRead(receipt.ReviewedConnectPrecondition, out var confirmed)
                    || confirmed.RequiresAbsence || confirmed.Revision != revision
                    || !string.Equals(receipt.ConnectedPath, System.IO.Path.GetFullPath(path), StringComparison.Ordinal))
                    ShowLocalSourceFailure("Could not confirm the local source selection. Scan this PC to check.",
                        "Impossibile confermare la selezione della fonte locale. Ripeti la scansione del PC per verificare.");
                else
                    await RefreshDesktopIntegrationsAsync(requiredCore: core);
            }
            catch (Exception)
            {
                if (!OwnsVisit()) return;
                _localSourceView.ObserveMutationResult();
                ShowLocalSourceFailure("Could not confirm the local source selection. Check that the selected file or folder is available, then scan this PC again.",
                    "Impossibile confermare la selezione della fonte locale. Verifica che il file o la cartella selezionati siano disponibili, poi ripeti la scansione del PC.");
            }
            finally
            {
                _localSourceView.EndMutation();
            }
        }

        private bool OwnsLocalConnectionReview(LocalSourceViewRevision.Refresh rendered, WorkflowQueueIdentity core,
            Button origin) => _localSourceView.CanPreview(rendered) && IsLocalSourcePreviewVisible(origin)
                && PaRuXServerController.TryReadReviewedCoreIdentity() == core;

        private async Task DisconnectDesktopIntegrationAsync(string id, Guid reviewed)
        {
            long mutation = _localSourceView.BeginMutation();
            try
            {
                LocalSourceRemovalReceipt receipt = await DesktopIntegrationClient.Current.RemoveReviewedSelectionAsync(
                    id, reviewed, CancellationToken.None);
                if (!_localSourceView.IsCurrentSelection(mutation)) return;
                _localSourceView.ObserveMutationResult();
                if (receipt.Matches(id, reviewed))
                    await RefreshDesktopIntegrationsAsync(receipt);
                else
                    ShowLocalRemovalUnconfirmed();
            }
            catch (Exception)
            {
                if (!_localSourceView.IsCurrentSelection(mutation)) return;
                _localSourceView.ObserveMutationResult();
                ShowLocalRemovalUnconfirmed();
            }
            finally
            {
                _localSourceView.EndMutation();
            }
        }

        private void ShowLocalRemovalUnconfirmed() =>
            ShowLocalSourceFailure("Could not confirm removal of the reviewed local selection. Scan this PC again to check.",
                "Impossibile confermare la rimozione della selezione locale verificata. Ripeti la scansione del PC per verificare.");

        private async Task SetLocalSourceReadPolicyAsync(string id, Guid revision, bool paused)
        {
            _localSourceView.BeginMutation();
            try
            {
                LocalSourceReadPolicyResult result = await DesktopIntegrationClient.Current.SetReadsPausedAsync(
                    id, revision, paused, CancellationToken.None);
                _localSourceView.ObserveMutationResult();
                if (result.SourceId != id || result.ReadsPaused != paused || result.SelectionRevision == Guid.Empty)
                    ShowLocalSourceFailure("Could not confirm the change to local reads. Scan this PC again to check.",
                        "Impossibile confermare la modifica alle letture locali. Ripeti la scansione del PC per verificare.");
                else
                    await RefreshDesktopIntegrationsAsync();
            }
            catch (Exception)
            {
                _localSourceView.ObserveMutationResult();
                ShowLocalSourceFailure("Could not confirm the change to local reads. Scan this PC again to check.",
                    "Impossibile confermare la modifica alle letture locali. Ripeti la scansione del PC per verificare.");
            }
            finally
            {
                _localSourceView.EndMutation();
            }
        }

        /// <summary>
        /// Bookmarks live in a single file and everything else in a folder, so the picker matches the
        /// source rather than making the user work out which one this is.
        /// </summary>
        private async Task ChooseDesktopIntegrationPathAsync(string id, LocalSourceConnectPrecondition expected,
            LocalSourceViewRevision.Refresh rendered, WorkflowQueueIdentity core, Button origin, Func<Task<string?>> acquirePath)
        {
            bool IsCurrent() => OwnsLocalConnectionReview(rendered, core, origin);
            if (!origin.IsEnabled || !IsCurrent()) return;
            origin.IsEnabled = false;
            try
            {
                await LocalSourceViewRevision.WithCurrentConnectionPathAsync(IsCurrent, acquirePath,
                    path => ConnectDesktopIntegrationAsync(id, path, expected, core, rendered, origin));
            }
            catch (Exception)
            {
                if (IsCurrent())
                    ShowLocalSourceFailure("Could not open the local file or folder picker. Try choosing the source again.",
                        "Impossibile aprire il selettore di file o cartelle locali. Prova a scegliere di nuovo la fonte.");
            }
            finally
            {
                if (IsCurrent()) origin.IsEnabled = true;
            }
        }

        private async Task<string?> PickFolderAsync()
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            // An unpackaged WinUI app has to hand the picker the window handle itself, exactly as
            // every other picker in this class does.
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }

        private async Task<string?> PickFileAsync()
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            StorageFile? file = await picker.PickSingleFileAsync();
            return file?.Path;
        }

        /// <summary>
        /// Shows the first items PaRuX would actually read. This is the difference between trusting
        /// a claim and checking it, and it is cheap: the same read the model would do, capped.
        /// </summary>
        private async Task PreviewDesktopIntegrationAsync(
            string id, Guid revision, string displayName, LocalSourceViewRevision.Refresh rendered, Button origin)
        {
            bool IsCurrent() => _localSourceView.CanPreview(rendered) && IsLocalSourcePreviewVisible(origin);
            if (!origin.IsEnabled || !IsCurrent() || !_localSourcePreviewsInFlight.Add(origin)) return;
            try
            {
                LocalSourcePreviewReceipt receipt =
                    await DesktopIntegrationClient.Current.PreviewAsync(id, revision, 15, CancellationToken.None);

                if (!IsCurrent()) return; // the response belongs to a prior local selection
                if (!receipt.Matches(id, revision))
                    throw new InvalidOperationException("The preview did not confirm the reviewed selection.");
                List<DesktopIntegrationItem> items = receipt.Items;

                var body = new StackPanel { Spacing = 10 };
                if (items.Count == 0)
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = T("PaRuX found nothing to read there yet.", "PaRuX non ha ancora trovato nulla da leggere lì."),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                foreach (DesktopIntegrationItem item in items)
                {
                    var entry = new StackPanel { Spacing = 2 };
                    entry.Children.Add(new TextBlock
                    {
                        Text = item.Title,
                        Style = (Style)Application.Current.Resources["PaRuXBodyStrongTextStyle"],
                        TextWrapping = TextWrapping.Wrap
                    });
                    entry.Children.Add(new TextBlock
                    {
                        Text = string.Join("  ·  ", new[]
                        {
                            item.Subtitle,
                            item.Timestamp?.ToLocalTime().ToString("g"),
                            item.Location
                        }.Where(part => !string.IsNullOrWhiteSpace(part))),
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                    });
                    entry.Children.Add(new TextBlock
                    {
                        Text = item.Excerpt,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXCaptionTextStyle"]
                    });
                    body.Children.Add(entry);
                }

                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = T("What PaRuX reads from ", "Cosa legge PaRuX da ") + displayName,
                    CloseButtonText = T("Close", "Chiudi"),
                    Content = new ScrollViewer { Content = body, MaxHeight = 460 }
                };
                if (IsCurrent()) await dialog.ShowAsync();
            }
            catch (Exception)
            {
                if (!IsCurrent()) return;
                ShowLocalSourceFailure("Could not preview the reviewed local source. Refresh the selection and check whether its file or folder is available and readable.",
                    "Impossibile mostrare l’anteprima della fonte locale selezionata. Aggiorna la selezione e verifica che il file o la cartella siano disponibili e leggibili.");
            }
            finally { _localSourcePreviewsInFlight.Remove(origin); }
        }

        private bool IsLocalSourcePreviewVisible(Button origin)
        {
            if (!origin.IsLoaded || origin.XamlRoot is null || origin.XamlRoot != XamlRoot) return false;
            // Settings categories are hidden by collapsing an ancestor, not
            // necessarily unloading the clicked button.
            for (DependencyObject? parent = origin; parent != null;
                parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            {
                if (parent is UIElement { Visibility: not Visibility.Visible }) return false;
                if (ReferenceEquals(parent, this)) return true;
            }
            return false;
        }

        // User-facing explanations are fixed per operation. Core/client and
        // picker exceptions may carry private paths, URIs or response text.
        private void ShowLocalSourceFailure(string english, string italian)
        {
            Log.Write(english);
            if (DesktopIntegrationsStatusText != null)
                DesktopIntegrationsStatusText.Text = T(english, italian);
        }

        /// <summary>
        /// The folder generated documents land in. Shown as a path rather than a friendly label
        /// because the one thing a user needs from this row is to be able to go and find the file.
        /// </summary>
        private async Task RefreshDocumentOutputAsync()
        {
            if (DocumentOutputText == null) return;
            try
            {
                DocumentOutputStatus status =
                    await DesktopIntegrationClient.Current.GetDocumentOutputAsync(CancellationToken.None);
                ShowDocumentOutput(status);
            }
            catch (Exception ex)
            {
                Log.Write("RefreshDocumentOutputAsync failed: " + ex.Message);
                DocumentOutputText.Text = T("Couldn't read the output folder: ", "Impossibile leggere la cartella di output: ") + ex.Message;
            }
        }

        private void ShowDocumentOutput(DocumentOutputStatus status)
        {
            if (DocumentOutputText == null) return;
            DocumentOutputText.Text = status.IsDefault
                ? T("Saving to PaRuX's own folder: ", "Salvataggio nella cartella di PaRuX: ") + status.Folder
                : T("Saving to ", "Salvataggio in ") + status.Folder;
            if (ResetDocumentOutputButton != null) ResetDocumentOutputButton.IsEnabled = !status.IsDefault;
        }

        private async void ChooseDocumentOutput_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ChooseDocumentOutputButton != null) ChooseDocumentOutputButton.IsEnabled = false;
                string? folder = await PickFolderAsync();
                if (string.IsNullOrWhiteSpace(folder)) return;
                ShowDocumentOutput(
                    await DesktopIntegrationClient.Current.SetDocumentOutputAsync(folder, CancellationToken.None));
            }
            catch (Exception ex)
            {
                Log.Write("ChooseDocumentOutput_Click failed: " + ex.Message);
                if (DocumentOutputText != null) DocumentOutputText.Text = ex.Message;
            }
            finally
            {
                if (ChooseDocumentOutputButton != null) ChooseDocumentOutputButton.IsEnabled = true;
            }
        }

        private async void ResetDocumentOutput_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ResetDocumentOutputButton != null) ResetDocumentOutputButton.IsEnabled = false;
                ShowDocumentOutput(
                    await DesktopIntegrationClient.Current.SetDocumentOutputAsync(null, CancellationToken.None));
            }
            catch (Exception ex)
            {
                Log.Write("ResetDocumentOutput_Click failed: " + ex.Message);
                if (DocumentOutputText != null) DocumentOutputText.Text = ex.Message;
                if (ResetDocumentOutputButton != null) ResetDocumentOutputButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// Re-runs the sidebar walkthrough. The tour lives on MainWindow because it points at
        /// MainWindow's own controls; Settings only asks for it.
        /// </summary>
        private void ShowGuidedTour_Click(object sender, RoutedEventArgs e)
        {
            App.MainWin?.StartGuidedTour();
        }

        private async void RefreshDesktopIntegrations_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (RefreshDesktopIntegrationsButton != null) RefreshDesktopIntegrationsButton.IsEnabled = false;
                await RefreshDesktopIntegrationsAsync();
            }
            finally
            {
                if (RefreshDesktopIntegrationsButton != null) RefreshDesktopIntegrationsButton.IsEnabled = true;
            }
        }
    }
}
