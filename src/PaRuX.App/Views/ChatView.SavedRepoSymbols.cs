using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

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
            var results = new StackPanel { Spacing = 5 };
            AutomationProperties.SetAutomationId(input, "Chat_SavedRepoSymbol_Query");
            AutomationProperties.SetAutomationId(search, "Chat_SavedRepoSymbol_Search");
            AutomationProperties.SetAutomationId(status, "Chat_SavedRepoSymbol_Status");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            panel.Children.Add(input);
            panel.Children.Add(search);
            panel.Children.Add(status);
            panel.Children.Add(results);

            input.TextChanged += (_, _) =>
            {
                currentRead?.Cancel();
                currentRead = null;
                results.Children.Clear();
                status.Text = "";
                search.IsEnabled = IsCurrent() && SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
            };
            search.Click += async (_, _) =>
            {
                string? query = SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text);
                if (!IsCurrent() || query is null || currentRead != null) return;
                using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                currentRead = read;
                read.CancelAfter(TimeSpan.FromSeconds(5));
                bool OwnsRead() => IsCurrent() && ReferenceEquals(currentRead, read);
                search.IsEnabled = false;
                status.Text = T("Reading saved symbols…", "Lettura dei simboli salvati…");
                results.Children.Clear();
                try
                {
                    var (response, unsupported) = await RepoIndexClient.Current.BrowseSavedSymbolsAsync(repository, query, read.Token);
                    if (!OwnsRead()) return;
                    if (read.IsCancellationRequested)
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    if (unsupported)
                    {
                        status.Text = T("This version of Core does not support browsing saved symbols.",
                            "Questa versione di Core non supporta la consultazione dei simboli salvati.");
                        return;
                    }
                    if (response is null || !SavedRepoSymbolSearchPolicy.ConfirmsResult(response, key, query) || response.Status == "unavailable")
                    {
                        status.Text = Unavailable();
                        return;
                    }
                    status.Text = response.Status == "not_indexed"
                        ? T("No saved index was found for this repository.", "Nessun indice salvato per questo repository.")
                        : response.Symbols.Count == 0
                            ? T("No saved symbol matches.", "Nessun simbolo salvato corrisponde.")
                            : response.Truncated
                                ? T("First 25 matches. Narrow the name to see other results.", "Prime 25 corrispondenze. Cerca un nome più preciso per vedere gli altri risultati.")
                                : T("Matches in the saved index.", "Corrispondenze nell’indice salvato.");
                    foreach (var symbol in response.Symbols)
                    {
                        string location = symbol.RelativePath + (symbol.IndexedLine is int line
                            ? T($" · indexed line {line}", $" · riga indicizzata {line}") : "");
                        results.Children.Add(new TextBlock
                        {
                            Text = symbol.Name + "\n" + location, TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true
                        });
                    }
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
                        if (IsCurrent()) search.IsEnabled = SavedRepoSymbolSearchPolicy.NormalizeQuery(input.Text) != null;
                    }
                }
            };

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
