using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;
using System.Collections.Generic;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private bool _savedRepoSymbolsDialogOpen;

    private static string? SelectedSavedSymbolsRepository() =>
        string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId)
            ? SettingsStore.Current.Data.AgentCodingWorkspaceRoot
            : ProjectWorkspaceSession.Current.RepositoryRoot;

    private async void SavedRepoSymbolsButton_Click(object sender, RoutedEventArgs args)
    {
        var session = ChatSession.Current;
        var owner = session.Conversation;
        var project = ProjectWorkspaceSession.Current;
        string? projectId = project.ProjectId;
        string? repository = SelectedSavedSymbolsRepository();
        string? key = SavedRepoSymbolSearchPolicy.RepositoryKey(repository);
        var gaming = GamingManager.Current;
        if (_savedRepoSymbolsDialogOpen || XamlRoot is not { } root || owner.IsIncognito || CorporateMode.IsActive ||
            gaming.IsActive || key is null || repository is null)
            return;

        var lineCore = PaRuXServerController.TryReadReviewedCoreIdentity();
        _savedRepoSymbolsDialogOpen = true;
        using var lifetime = new CancellationTokenSource();
        CancellationTokenSource? currentRead = null;
        ContentDialog? shown = null;
        bool IsCurrent() => !lifetime.IsCancellationRequested && !owner.IsIncognito && IsLoaded && ReferenceEquals(XamlRoot, root)
            && ReferenceEquals(session.Conversation, owner) && project.ProjectId == projectId
            && SelectedSavedSymbolsRepository() == repository && !gaming.IsActive && !CorporateMode.IsActive;
        void Revoke()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { return; }
            _dispatcher.TryEnqueue(() =>
            {
                try { shown?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void OnChanged(object? _, EventArgs __) => Revoke();
        void OnUnloaded(object _, RoutedEventArgs __) => Revoke();
        void OnGamingChanged(object? _, EventArgs __) { if (gaming.IsActive) Revoke(); }
        session.ConversationChanged += Revoke;
        project.Changed += OnChanged;
        SettingsStore.Current.Changed += OnChanged;
        gaming.StateChanged += OnGamingChanged;
        Unloaded += OnUnloaded;
        try
        {
            string label = Path.GetFileName(Path.TrimEndingDirectorySeparator(repository));
            string scope = SavedRepoSymbolSearchPolicy.IsSafeName(label)
                ? T("Selected repository: ", "Repository selezionato: ") + label
                : T("Only the selected repository", "Solo il repository selezionato");
            var panel = new StackPanel { Spacing = 8, MaxWidth = 500 };
            panel.Children.Add(new TextBlock { Text = scope, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock
            {
                Text = T("Searches the saved index only. Results may be out of date. No files are opened and no model or indexing job starts.",
                    "La ricerca usa solo l’indice salvato. I risultati potrebbero non essere aggiornati. Non si aprono file e non si avviano modelli o indicizzazioni."),
                TextWrapping = TextWrapping.Wrap
            });
            var input = new TextBox
            {
                Header = T("Part of a symbol name", "Parte del nome del simbolo"),
                MaxLength = SavedRepoSymbolSearchPolicy.MaximumQueryLength
            };
            var search = new Button { Content = T("Search saved symbols", "Cerca nei simboli salvati"), IsEnabled = false };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var copyFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var results = new StackPanel { Spacing = 5 };
            var exactFiles = new ComboBox { Header = T("File from these matches", "File tra queste corrispondenze") };
            var outline = new Button { Content = T("Show saved file declarations", "Mostra le dichiarazioni salvate del file") };
            var outlineAction = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed, Children = { exactFiles, outline } };
            var fileInput = new TextBox
            {
                Header = T("Part of a declaration name in this file", "Parte del nome di una dichiarazione in questo file"),
                MaxLength = SavedRepoSymbolSearchPolicy.MaximumQueryLength
            };
            var fileSearch = new Button { Content = T("Find in this saved file", "Cerca in questo file salvato"), IsEnabled = false };
            var lineInput = new TextBox
            {
                Header = T("Start at saved line (100-line window)", "Parti dalla riga salvata (finestra di 100 righe)"),
                MaxLength = 8
            };
            var lineSearch = new Button { Content = T("Show declarations in this range", "Mostra dichiarazioni nell’intervallo"), IsEnabled = false };
            var fileScope = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var fileActions = new StackPanel
            {
                Spacing = 6, Visibility = Visibility.Collapsed, Children = { fileScope, fileInput, fileSearch, lineInput, lineSearch }
            };
            var lineNavigation = new StackPanel { Spacing = 6 };
            fileActions.Children.Add(lineNavigation);
            string? activeFile = null;
            SavedRepoSymbolSearchResult? previousOutline = null;
            var backToOutline = new Button
            {
                Content = T("Back to saved file outline", "Torna alle dichiarazioni salvate del file"),
                Visibility = Visibility.Collapsed
            };
            var backToMatches = new Button
            {
                Content = T("Back to saved matches", "Torna alle corrispondenze salvate"),
                Visibility = Visibility.Collapsed
            };
            (SavedRepoSymbolSearchResult Result, string Query, string SelectedFile, bool Attested)? previousMatches = null;
            string[] matchedPaths = [];
            SavedRepoSymbolSearchResult? visibleResult = null;
            bool visibleMatchesAttested = false;
            bool OwnsExactFileCore(bool sourceWasAttested) => SavedRepoSymbolPeerScope.CanUseExactFile(
                sourceWasAttested, lineCore, PaRuXServerController.TryReadReviewedCoreIdentity());
            string ReviewCoreUnavailable() => T("The reviewed Core is unavailable or changed. Reopen saved symbols to continue.",
                "Il Core esaminato non è disponibile o è cambiato. Riapri i simboli salvati per proseguire.");
            AutomationProperties.SetAutomationId(exactFiles, "Chat_SavedRepoSymbol_ExactFile");
            AutomationProperties.SetAutomationId(outline, "Chat_SavedRepoSymbol_Outline");
            AutomationProperties.SetAutomationId(backToMatches, "Chat_SavedRepoSymbol_BackToMatches");
            AutomationProperties.SetHelpText(backToMatches, T("Shows the previous saved matches without a new search.",
                "Mostra le corrispondenze salvate precedenti senza una nuova ricerca."));
            AutomationProperties.SetAutomationId(input, "Chat_SavedRepoSymbol_Query");
            AutomationProperties.SetAutomationId(search, "Chat_SavedRepoSymbol_Search");
            AutomationProperties.SetAutomationId(status, "Chat_SavedRepoSymbol_Status");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            panel.Children.Add(input);
            panel.Children.Add(search);
            panel.Children.Add(status);
            AutomationProperties.SetLiveSetting(copyFeedback, AutomationLiveSetting.Polite);
            panel.Children.Add(copyFeedback);
            panel.Children.Add(outlineAction);
            AutomationProperties.SetAutomationId(fileInput, "Chat_SavedRepoSymbol_ExactFileQuery");
            AutomationProperties.SetAutomationId(fileSearch, "Chat_SavedRepoSymbol_ExactFileSearch");
            AutomationProperties.SetAutomationId(lineInput, "Chat_SavedRepoSymbol_LineWindowStart");
            AutomationProperties.SetAutomationId(lineSearch, "Chat_SavedRepoSymbol_LineWindowSearch");
            AutomationProperties.SetHelpText(lineSearch, T("Reads at most 25 saved declarations in the next 100 indexed lines. Does not open the file.",
                "Legge al massimo 25 dichiarazioni salvate nelle successive 100 righe indicizzate. Non apre il file."));
            panel.Children.Add(backToMatches);
            panel.Children.Add(fileActions);
            AutomationProperties.SetAutomationId(backToOutline, "Chat_SavedRepoSymbol_BackToOutline");
            AutomationProperties.SetHelpText(backToOutline, T("Shows the previous outline for this exact file without a new search.",
                "Mostra le dichiarazioni precedenti di questo stesso file senza una nuova ricerca."));
            panel.Children.Add(backToOutline);
            bool outlineByLine = false;
            var orderOutline = new Button { Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(orderOutline, "Chat_SavedRepoSymbol_OutlineOrder");
            panel.Children.Add(orderOutline);
            panel.Children.Add(results);

            void RetireMatches()
            {
                visibleResult = null;
                visibleMatchesAttested = false;
                orderOutline.Visibility = Visibility.Collapsed;
                lineNavigation.Children.Clear();
                copyFeedback.Text = "";
                matchedPaths = [];
                exactFiles.ItemsSource = null;
                outlineAction.Visibility = Visibility.Collapsed;
            }

            void RetireFileSearch()
            {
                activeFile = null;
                previousOutline = null;
                backToOutline.Visibility = Visibility.Collapsed;
                fileActions.Visibility = Visibility.Collapsed;
                fileSearch.IsEnabled = false;
                fileInput.Text = "";
                lineSearch.IsEnabled = false;
                lineInput.Text = "";
            }

            bool TryClaimSavedSearchEnter(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e, TextBox field, Button action)
            {
                if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown
                    || !IsCurrent() || currentRead is not null || !action.IsEnabled
                    || !field.IsLoaded || !field.IsEnabled || !ReferenceEquals(field.XamlRoot, root)
                    || !ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root), field))
                    return false;

                static bool Down(Windows.System.VirtualKey key) =>
                    (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                        & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
                if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Shift)
                    || Down(Windows.System.VirtualKey.Menu) || Down(Windows.System.VirtualKey.LeftWindows)
                    || Down(Windows.System.VirtualKey.RightWindows)) return false;

                e.Handled = true;
                return true;
            }

            input.TextChanged += (_, _) =>
            {
                currentRead?.Cancel();
                currentRead = null;
                previousMatches = null;
                RetireFileSearch();
                backToMatches.Visibility = Visibility.Collapsed;
                RetireMatches();
                results.Children.Clear();
                status.Text = "";
                search.IsEnabled = IsCurrent() && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
            };
            search.Click += async (_, _) => await SubmitSavedMatchesAsync();
            input.KeyDown += async (_, e) =>
            {
                if (TryClaimSavedSearchEnter(e, input, search)) await SubmitSavedMatchesAsync();
            };

            async Task SubmitSavedMatchesAsync()
            {
                if (search.IsEnabled && IsCurrent() && currentRead is null
                    && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) is { } query)
                    await ReadSavedAsync(query, null);
            }

            outline.Click += async (_, _) =>
            {
                if (exactFiles.SelectedItem is string path && matchedPaths.Contains(path, StringComparer.Ordinal))
                    await ReadSavedAsync("", path);
            };

            fileInput.TextChanged += (_, _) =>
            {
                if (activeFile is null) return;
                currentRead?.Cancel();
                currentRead = null;
                RetireMatches();
                results.Children.Clear();
                status.Text = "";
                search.IsEnabled = IsCurrent() && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
                fileSearch.IsEnabled = IsCurrent() && SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) != null;
                lineSearch.IsEnabled = IsCurrent() && activeFile is not null
                    && SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(lineInput.Text, out _);
                RefreshBackToOutline();
                backToMatches.Visibility = previousMatches is null ? Visibility.Collapsed : Visibility.Visible;
            };
            fileSearch.Click += async (_, _) => await SubmitSavedFileSearchAsync();
            fileInput.KeyDown += async (_, e) =>
            {
                if (TryClaimSavedSearchEnter(e, fileInput, fileSearch)) await SubmitSavedFileSearchAsync();
            };

            async Task SubmitSavedFileSearchAsync()
            {
                if (fileSearch.IsEnabled && IsCurrent() && currentRead is null
                    && fileActions.Visibility == Visibility.Visible && activeFile is string path
                    && SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) is { } query)
                    await ReadSavedAsync(query, path, filterFile: true);
            }

            lineInput.TextChanged += (_, _) =>
            {
                if (activeFile is null) return;
                currentRead?.Cancel();
                currentRead = null;
                RetireMatches();
                results.Children.Clear();
                status.Text = "";
                RestoreSearchButtons();
                RefreshBackToOutline();
                backToMatches.Visibility = previousMatches is null ? Visibility.Collapsed : Visibility.Visible;
            };
            lineSearch.Click += async (_, _) => await SubmitSavedLineWindowAsync();
            lineInput.KeyDown += async (_, e) =>
            {
                if (TryClaimSavedSearchEnter(e, lineInput, lineSearch)) await SubmitSavedLineWindowAsync();
            };

            void PresentSavedLineMove(SavedRepoSymbolSearchResult response, string? exactPath, bool forward)
            {
                if (exactPath is null) return;
                if (SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(
                    visibleResult, response, key, exactPath, forward) is { } cursor)
                {
                    var more = new Button
                    {
                        Content = forward
                            ? T("Next declarations in these lines", "Dichiarazioni successive in queste righe")
                            : T("Previous declarations in these lines", "Dichiarazioni precedenti in queste righe")
                    };
                    AutomationProperties.SetAutomationId(more, forward
                        ? "Chat_SavedRepoSymbol_NextDeclarationPage" : "Chat_SavedRepoSymbol_PreviousDeclarationPage");
                    more.Click += async (_, _) =>
                    {
                        if (!IsCurrent() || currentRead is not null || !lineNavigation.Children.Contains(more)
                            || activeFile != exactPath || lineCore is null
                            || lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()
                            || SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(
                                visibleResult, response, key, exactPath, forward) != cursor) return;

                        await SubmitSavedLineWindowAsync(cursor: cursor, cursorPage: response);
                    };
                    lineNavigation.Children.Add(more);
                    return;
                }
                if (SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(
                    visibleResult, response, key, exactPath, forward) is not { } target) return;
                int firstLine = target.StartLine;
                int lastLine = target.EndLineExclusive - 1;
                var button = new Button
                {
                    Content = forward
                        ? T($"Next saved lines: {firstLine}–{lastLine}", $"Righe salvate successive: {firstLine}–{lastLine}")
                        : T($"Previous saved lines: {firstLine}–{lastLine}", $"Righe salvate precedenti: {firstLine}–{lastLine}")
                };
                AutomationProperties.SetAutomationId(button, forward
                    ? "Chat_SavedRepoSymbol_NextLineWindow" : "Chat_SavedRepoSymbol_PreviousLineWindow");
                button.Click += async (_, _) =>
                {
                    if (!IsCurrent() || currentRead is not null || !lineNavigation.Children.Contains(button)
                        || activeFile != exactPath || lineCore is null
                        || lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()
                        || SavedRepoSymbolSearchPolicy.AdjacentIndexedLineWindow(
                            visibleResult, response, key, exactPath, forward) != target) return;

                    // Editing the start retires the displayed rows before the existing reviewed read.
                    lineInput.Text = firstLine.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await SubmitSavedLineWindowAsync();
                };
                lineNavigation.Children.Add(button);
            }

            void RestoreSearchButtons()
            {
                search.IsEnabled = IsCurrent() && currentRead is null
                    && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
                fileSearch.IsEnabled = IsCurrent() && currentRead is null && activeFile is not null
                    && SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) != null;
                lineSearch.IsEnabled = IsCurrent() && currentRead is null && activeFile is not null
                    && SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(lineInput.Text, out _);
            }

            async Task SubmitSavedLineWindowAsync(SavedRepoSymbol? anchor = null, SavedRepoSymbolLineCursor? cursor = null,
                SavedRepoSymbolSearchResult? cursorPage = null)
            {
                if (!lineSearch.IsEnabled || !IsCurrent() || currentRead is not null
                    || fileActions.Visibility != Visibility.Visible || activeFile is not string path
                    || previousMatches is not { } prior || prior.SelectedFile != path
                    || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != prior.Query
                    || SavedRepoSymbolSearchPolicy.RestoreMatchList(prior.Result, key, prior.Query, path) is null
                    || !prior.Attested || !SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(lineInput.Text, out int start)
                    || (cursor is not null && (cursorPage is null || cursorPage.LineWindow?.StartLine != start
                        || SavedRepoSymbolSearchPolicy.AdjacentIndexedLinePage(
                            visibleResult, cursorPage, key, path, forward: !cursor.Before) != cursor)))
                    return;
                if (lineCore is null || lineCore != PaRuXServerController.TryReadReviewedCoreIdentity())
                {
                    status.Text = ReviewCoreUnavailable();
                    return;
                }

                using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                currentRead = read;
                read.CancelAfter(TimeSpan.FromSeconds(5));
                bool OwnsWindow() => IsCurrent() && ReferenceEquals(currentRead, read)
                    && activeFile == path && previousMatches == prior
                    && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) == prior.Query
                    && SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(lineInput.Text, out int currentStart)
                    && currentStart == start;
                RestoreSearchButtons();
                RetireMatches();
                results.Children.Clear();
                backToMatches.Visibility = Visibility.Collapsed;
                backToOutline.Visibility = Visibility.Collapsed;
                status.Text = T("Reading saved lines…", "Lettura delle righe salvate…");
                try
                {
                    var (response, unsupported) = await RepoIndexClient.Current.BrowseSavedLineWindowAsync(
                        repository, path, start, lineCore, read.Token, cursor);
                    if (!OwnsWindow()) return;
                    if (read.IsCancellationRequested || lineCore != PaRuXServerController.TryReadReviewedCoreIdentity())
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    if (unsupported)
                    {
                        status.Text = T("This Core cannot browse saved line windows. No other search was attempted.",
                            "Questo Core non supporta le finestre di righe salvate. Non è stata tentata un’altra ricerca.");
                        return;
                    }
                    if (!SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(response, key, path, start, cursor)
                        || response is null || response.Status == "unavailable"
                        || (cursor is not null && response.Status == "indexed" && response.Symbols.Count == 0))
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    if (response.Status == "not_indexed") RetireFileSearch();
                    if (anchor is not null && response.Status != "not_indexed"
                        && !SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(response, key, anchor))
                    {
                        status.Text = T("The selected declaration was not confirmed in this saved window. Return to the saved matches or search again.",
                            "La dichiarazione scelta non è stata confermata in queste righe salvate. Torna alle corrispondenze o ripeti la ricerca.");
                        return;
                    }
                    PublishResult(response, path);
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException
                    or JsonException or LocalAiException or InvalidOperationException)
                {
                    if (OwnsWindow()) status.Text = Unavailable();
                }
                finally
                {
                    if (ReferenceEquals(currentRead, read))
                    {
                        currentRead = null;
                        if (IsCurrent())
                        {
                            RestoreSearchButtons();
                            backToMatches.Visibility = previousMatches is null ? Visibility.Collapsed : Visibility.Visible;
                            RefreshBackToOutline();
                        }
                    }
                }
            }

            backToMatches.Click += (_, _) =>
            {
                if (!IsCurrent() || currentRead != null || previousMatches is not { } prior
                    || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != prior.Query
                    || SavedRepoSymbolSearchPolicy.RestoreMatchList(prior.Result, key, prior.Query, prior.SelectedFile) is not { } restored)
                    return;
                if (!OwnsExactFileCore(prior.Attested)) { status.Text = ReviewCoreUnavailable(); return; }
                previousMatches = null;
                RetireFileSearch();
                backToMatches.Visibility = Visibility.Collapsed;
                RetireMatches();
                PublishResult(restored, null, prior.SelectedFile, matchesAttested: prior.Attested);
                status.Text = T("Showing previous saved matches. No new search.", "Corrispondenze salvate precedenti. Nessuna nuova ricerca.")
                    + "\n" + status.Text;
                exactFiles.Focus(FocusState.Programmatic);
            };

            void RefreshBackToOutline()
            {
                backToOutline.Visibility = IsCurrent() && currentRead is null && activeFile is not null
                    && previousOutline is not null && (visibleResult is null || visibleResult.FileQuery is not null || visibleResult.LineWindow is not null)
                    ? Visibility.Visible : Visibility.Collapsed;
            }

            backToOutline.Click += (_, _) =>
            {
                if (!IsCurrent() || currentRead is not null || backToOutline.Visibility != Visibility.Visible
                    || activeFile is not string path || previousMatches is not { } prior || prior.SelectedFile != path
                    || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != prior.Query
                    || SavedRepoSymbolSearchPolicy.RestoreFileOutline(previousOutline, key, path) is not { } restored)
                    return;
                if (!OwnsExactFileCore(prior.Attested)) { status.Text = ReviewCoreUnavailable(); return; }
                fileInput.Text = "";
                lineInput.Text = "";
                RetireMatches();
                PublishResult(restored, path);
                status.Text = T("Showing the previous saved file outline. No new search.",
                    "Dichiarazioni salvate precedenti del file. Nessuna nuova ricerca.") + "\n" + status.Text;
                RefreshBackToOutline();
                fileInput.Focus(FocusState.Programmatic);
            };

            async Task ReadSavedAsync(string query, string? exactPath, bool filterFile = false)
            {
                if (!IsCurrent() || currentRead != null) return;
                if (exactPath is not null
                    && !OwnsExactFileCore(filterFile ? previousMatches?.Attested == true : visibleMatchesAttested))
                {
                    status.Text = ReviewCoreUnavailable();
                    return;
                }
                if (filterFile)
                {
                    if (activeFile != exactPath || !SavedRepoSymbolSearchPolicy.IsExactFileSearch(query, exactPath)
                        || SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) != query
                        || previousMatches is not { } prior || prior.SelectedFile != exactPath
                        || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != prior.Query
                        || SavedRepoSymbolSearchPolicy.RestoreMatchList(prior.Result, key, prior.Query, exactPath) is null)
                        return;
                }
                else if (exactPath is not null)
                {
                    if (!matchedPaths.Contains(exactPath, StringComparer.Ordinal)
                        || !SavedRepoSymbolSearchPolicy.IsExactFileOutline(query, exactPath)
                        || visibleResult is not { } source || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) is not { } previousQuery
                        || SavedRepoSymbolSearchPolicy.RestoreMatchList(source, key, previousQuery, exactPath) is null)
                        return;
                    previousMatches = (source, previousQuery, exactPath, visibleMatchesAttested);
                    RetireFileSearch();
                }
                else
                {
                    previousMatches = null;
                    RetireFileSearch();
                }
                backToMatches.Visibility = Visibility.Collapsed;
                backToOutline.Visibility = Visibility.Collapsed;
                using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                currentRead = read;
                read.CancelAfter(TimeSpan.FromSeconds(5));
                bool OwnsRead() => IsCurrent() && ReferenceEquals(currentRead, read)
                    && (!filterFile || (activeFile == exactPath &&
                        SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) == query));
                search.IsEnabled = false;
                fileSearch.IsEnabled = false;
                lineSearch.IsEnabled = false;
                RetireMatches();
                status.Text = T("Reading saved symbols…", "Lettura dei simboli salvati…");
                results.Children.Clear();
                try
                {
                    bool attestMatches = exactPath is null && lineCore is not null;
                    var (response, unsupported) = exactPath is not null
                        ? await RepoIndexClient.Current.BrowseAttestedSavedFileAsync(repository, query, exactPath, filterFile, lineCore!, read.Token)
                        : attestMatches
                            ? await RepoIndexClient.Current.BrowseAttestedSavedMatchesAsync(repository, query, lineCore!, read.Token)
                            : await RepoIndexClient.Current.BrowseSavedSymbolsAsync(repository, query, read.Token);
                    if (!OwnsRead()) return;
                    if (read.IsCancellationRequested || ((exactPath is not null || attestMatches) && !OwnsExactFileCore(true)))
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    if (unsupported)
                    {
                        status.Text = filterFile
                            ? T("This version of Core cannot search inside a saved file. No broader search was attempted.",
                                "Questa versione di Core non può cercare in un file salvato. Non è stata tentata una ricerca più ampia.")
                            : exactPath is null
                            ? T("This version of Core does not support browsing saved symbols.",
                                "Questa versione di Core non supporta la consultazione dei simboli salvati.")
                            : T("This version of Core did not accept an exact file outline. No broader search was attempted.",
                                "Questa versione di Core non ha accettato l’elenco per il file esatto. Non è stata tentata una ricerca più ampia.");
                        return;
                    }
                    if (response is null || !SavedRepoSymbolSearchPolicy.ConfirmsResult(response, key, query, exactPath, filterFile) || response.Status == "unavailable")
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    if (exactPath is not null && response.Status == "indexed")
                    {
                        activeFile = exactPath;
                        if (!filterFile) previousOutline = response;
                        fileScope.Text = T("Search only in: ", "Cerca solo in: ") + exactPath;
                        fileActions.Visibility = Visibility.Visible;
                    }
                    else if (filterFile) RetireFileSearch();
                    PublishResult(response, exactPath, filterFile: filterFile, matchesAttested: attestMatches);
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException
                    or JsonException or LocalAiException or InvalidOperationException)
                {
                    if (OwnsRead()) status.Text = Unavailable();
                }
                finally
                {
                    if (ReferenceEquals(currentRead, read))
                    {
                        currentRead = null;
                        if (IsCurrent())
                        {
                            search.IsEnabled = SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
                            fileSearch.IsEnabled = activeFile is not null
                                && SavedRepoSymbolSearchPolicy.NormalizeQuery(fileInput.Text) != null;
                            lineSearch.IsEnabled = activeFile is not null
                                && SavedRepoSymbolSearchPolicy.TryParseIndexedStartLine(lineInput.Text, out _);
                            backToMatches.Visibility = previousMatches is null ? Visibility.Collapsed : Visibility.Visible;
                            RefreshBackToOutline();
                        }
                    }
                }
            }

            orderOutline.Click += (_, _) =>
            {
                if (!IsCurrent() || currentRead is not null || orderOutline.Visibility != Visibility.Visible
                    || !OwnsExactFileCore(previousMatches?.Attested == true)
                    || visibleResult is not { } current
                    || SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(visibleResult, current, key, activeFile)
                        is not { } ordered)
                    return;
                PublishResult(current with { }, activeFile, orderedOutline: outlineByLine ? null : ordered);
            };

            void PublishResult(SavedRepoSymbolSearchResult response, string? exactPath, string? selectedFile = null, bool filterFile = false,
                IReadOnlyList<SavedRepoSymbol>? orderedOutline = null, bool matchesAttested = false)
            {
                results.Children.Clear();
                visibleResult = response;
                visibleMatchesAttested = exactPath is null && OwnsExactFileCore(matchesAttested);
                if (exactPath is not null && response.LineWindow is { } window && response.Status == "indexed")
                {
                    int last = window.EndLineExclusive - 1;
                    status.Text = exactPath + "\n"
                        + T($"Saved lines {window.StartLine}–{last}. These positions may be out of date.",
                            $"Righe salvate {window.StartLine}–{last}. Le posizioni potrebbero non essere aggiornate.")
                        + (response.Symbols.Count == 0
                            ? "\n" + T("No indexed declarations in this window.", "Nessuna dichiarazione indicizzata in questa finestra.")
                            : response.SupportsLinePaging && response.Truncated
                                ? "\n" + T("Up to 25 declarations per page. Use the declaration buttons to continue in these lines.",
                                    "Fino a 25 dichiarazioni per pagina. Usa i pulsanti delle dichiarazioni per continuare in queste righe.")
                            : response.Truncated
                                ? "\n" + T("Only the first 25 declarations are shown. Next may repeat the last shown line; use Find in this saved file for crowded lines.",
                                    "Sono mostrate solo le prime 25 dichiarazioni. Avanti può ripetere l’ultima riga mostrata; usa Cerca in questo file salvato per le righe con molte dichiarazioni.")
                                : "");
                }
                else if (exactPath is not null)
                {
                    status.Text = T("Exact indexed file: ", "File esatto nell’indice: ") + exactPath + "\n" +
                        (response.Status == "not_indexed"
                            ? T("This file is no longer in the saved index.", "Il file non è più nell’indice salvato.")
                            : filterFile
                                ? response.Symbols.Count == 0
                                    ? T("No saved declaration matches in this file.", "Nessuna dichiarazione salvata corrisponde in questo file.")
                                    : response.Truncated
                                        ? T("First 25 matches in this saved file. Narrow the name to see other results.",
                                            "Prime 25 corrispondenze in questo file salvato. Cerca un nome più preciso per vedere gli altri risultati.")
                                        : T("Matches in this saved file. The file was not opened.",
                                            "Corrispondenze in questo file salvato. Il file non è stato aperto.")
                                : response.Symbols.Count == 0
                                    ? T("No declarations are saved for this file.", "Non ci sono dichiarazioni salvate per questo file.")
                                    : response.Truncated
                                        ? T("First 25 saved declarations. Find by name or use a saved line window to see more.",
                                            "Prime 25 dichiarazioni salvate. Cerca per nome o usa una finestra di righe per vederne altre.")
                                        : T("Saved declarations. The file was not opened.",
                                            "Dichiarazioni salvate. Il file non è stato aperto."));
                }
                else
                {
                    status.Text = response.Status == "not_indexed"
                        ? T("No saved index was found for this repository.", "Nessun indice salvato per questo repository.")
                        : response.Symbols.Count == 0
                            ? T("No saved symbol matches.", "Nessun simbolo salvato corrisponde.")
                            : response.Truncated
                                ? T("First 25 matches. Narrow the name to see other results.", "Prime 25 corrispondenze. Cerca un nome più preciso per vedere gli altri risultati.")
                                : T("Matches in the saved index.", "Corrispondenze nell’indice salvato.");
                    matchedPaths = response.Symbols.Select(symbol => symbol.RelativePath).Distinct(StringComparer.Ordinal).ToArray();
                    if (matchedPaths.Length != 0 && visibleMatchesAttested)
                    {
                        exactFiles.ItemsSource = matchedPaths;
                        exactFiles.SelectedIndex = selectedFile is null ? 0 : Array.IndexOf(matchedPaths, selectedFile);
                        outlineAction.Visibility = Visibility.Visible;
                    }
                    else if (matchedPaths.Length != 0)
                        status.Text += "\n" + T("Exact-file browsing requires a reviewed local Core.",
                            "Per consultare un file esatto è necessario un Core locale verificato.");
                }
                lineNavigation.Children.Clear();
                PresentSavedLineMove(response, exactPath, forward: false);
                PresentSavedLineMove(response, exactPath, forward: true);
                outlineByLine = orderedOutline is not null;
                orderOutline.Visibility = exactPath is not null && !filterFile && response.LineWindow is null && response.Status == "indexed"
                    && response.Symbols.Count > 1 && response.Symbols.Any(symbol => symbol.IndexedLine is not null)
                    ? Visibility.Visible : Visibility.Collapsed;
                orderOutline.Content = outlineByLine ? T("Use saved name order", "Usa l’ordine per nome salvato")
                    : T("Order by indexed line", "Ordina per riga indicizzata");
                if (outlineByLine)
                    status.Text = T("Returned declarations ordered by indexed line; unknown lines are last. The file was not opened.",
                        "Dichiarazioni restituite ordinate per riga indicizzata; le righe sconosciute sono in fondo. Il file non è stato aperto.")
                        + (response.Truncated
                            ? "\n" + T("This is only the returned subset. Use Find in this saved file for other declarations.",
                                "È solo il sottoinsieme restituito. Usa Cerca in questo file salvato per le altre dichiarazioni.")
                            : "");
                foreach (var symbol in orderedOutline ?? response.Symbols)
                {
                    string location = symbol.RelativePath + (symbol.IndexedLine is int line
                        ? T($" · indexed line {line}", $" · riga indicizzata {line}") : "");
                    var row = new StackPanel { Spacing = 3 };
                    row.Children.Add(new TextBlock
                    {
                        Text = symbol.Name + "\n" + location, TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                    if (SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visibleResult, response, symbol) is not null)
                    {
                        string copyLabel = T("Copy indexed location", "Copia posizione indicizzata");
                        var copy = new Button { Content = copyLabel };
                        AutomationProperties.SetAutomationId(copy, "Chat_SavedRepoSymbol_CopyIndexedLocation");
                        AutomationProperties.SetName(copy, copyLabel + ": " + location);
                        AutomationProperties.SetHelpText(copy, T(
                            "Copies only the relative path and saved line. The line may be out of date.",
                            "Copia solo il percorso relativo e la riga salvata. La riga potrebbe non essere aggiornata."));
                        copy.Click += (_, _) =>
                        {
                            if (!IsCurrent()
                                || (response.FileScope is not null && !OwnsExactFileCore(previousMatches?.Attested == true))
                                || SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visibleResult, response, symbol) is not { } exact)
                                return;
                            bool copied;
                            try
                            {
                                var package = new DataPackage();
                                package.SetText(exact);
                                copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                                {
                                    IsAllowedInHistory = false,
                                    IsRoamable = false
                                });
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                            {
                                copied = false;
                            }
                            copyFeedback.Text = copied
                                ? T("Copied the indexed location. The line may be out of date.",
                                    "Posizione indicizzata copiata. La riga potrebbe non essere aggiornata.")
                                : T("Could not copy the indexed location.", "Impossibile copiare la posizione indicizzata.");
                        };
                        row.Children.Add(copy);
                    }
                    if (exactPath is null && visibleMatchesAttested
                        && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) is { } matchedQuery
                        && SavedRepoSymbolSearchPolicy.OutlinePathForMatch(visibleResult, response, symbol, key, matchedQuery) is { } matchedPath)
                    {
                        string outlineLabel = T("Outline this saved file", "Mostra le dichiarazioni di questo file");
                        var rowOutline = new Button { Content = outlineLabel };
                        AutomationProperties.SetAutomationId(rowOutline, "Chat_SavedRepoSymbol_MatchOutline");
                        AutomationProperties.SetName(rowOutline, outlineLabel + ": " + matchedPath);
                        AutomationProperties.SetHelpText(rowOutline, T(
                            "Reads the exact file’s saved declarations without opening the source file.",
                            "Legge le dichiarazioni salvate del file esatto senza aprire il sorgente."));
                        rowOutline.Click += async (_, _) =>
                        {
                            if (!IsCurrent() || currentRead is not null || !results.Children.Contains(row)
                                || !row.Children.Contains(rowOutline)
                                || !OwnsExactFileCore(visibleMatchesAttested)
                                || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != matchedQuery
                                || SavedRepoSymbolSearchPolicy.OutlinePathForMatch(visibleResult, response, symbol, key, matchedQuery)
                                    is not { } selectedPath)
                                return;
                            await ReadSavedAsync("", selectedPath);
                        };
                        row.Children.Add(rowOutline);
                        if (visibleMatchesAttested
                            && SavedRepoSymbolSearchPolicy.LineWindowForMatch(visibleResult, response, symbol, key, matchedQuery) is { } startWindow)
                        {
                            string lineLabel = T("Show saved lines from here", "Mostra righe salvate da qui");
                            var rowLines = new Button { Content = lineLabel };
                            AutomationProperties.SetAutomationId(rowLines, "Chat_SavedRepoSymbol_MatchLineWindow");
                            AutomationProperties.SetName(rowLines, lineLabel + ": " + location);
                            rowLines.Click += async (_, _) =>
                            {
                                if (!IsCurrent() || currentRead is not null || !visibleMatchesAttested
                                    || !results.Children.Contains(row) || !row.Children.Contains(rowLines)
                                    || lineCore is null || lineCore != PaRuXServerController.TryReadReviewedCoreIdentity()
                                    || SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != matchedQuery
                                    || SavedRepoSymbolSearchPolicy.LineWindowForMatch(
                                        visibleResult, response, symbol, key, matchedQuery) != startWindow)
                                    return;
                                previousMatches = (response, matchedQuery, matchedPath, true);
                                RetireFileSearch();
                                activeFile = matchedPath;
                                fileScope.Text = T("Search only in: ", "Cerca solo in: ") + matchedPath;
                                fileActions.Visibility = Visibility.Visible;
                                lineInput.Text = startWindow.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                RestoreSearchButtons();
                                await SubmitSavedLineWindowAsync(symbol);
                            };
                            row.Children.Add(rowLines);
                        }

                    }
                    results.Children.Add(row);
                }
            }

            string Unavailable() => T("Could not read this repository’s saved symbols from the running Core. No search was run elsewhere.",
                "Non è stato possibile leggere i simboli salvati dal Core in esecuzione. Non è stata eseguita una ricerca alternativa.");
            if (!IsCurrent()) return;
            shown = new ContentDialog
            {
                Title = T("Saved repository symbols", "Simboli del repository salvati"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 465 },
                CloseButtonText = T("Done", "Fine"), XamlRoot = root
            };
            await shown.ShowAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        finally
        {
            shown = null;
            _savedRepoSymbolsDialogOpen = false;
            lifetime.Cancel();
            Unloaded -= OnUnloaded;
            gaming.StateChanged -= OnGamingChanged;
            SettingsStore.Current.Changed -= OnChanged;
            project.Changed -= OnChanged;
            session.ConversationChanged -= Revoke;
        }
    }
}
