using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

/// <summary>
/// Desktop-only, opt-in backup of an explicitly selected game save directory.
/// "Suggest save folders" is an explicit, read-only lookup of existing folders (names and file counts only); the person still
/// chooses the folder. No installation, hidden timer, or filesystem mutation outside the PaRuX-owned backup directory.
/// </summary>
internal sealed class GameSaveBackupPanel : StackPanel
{
    private static bool Italian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
    private static string T(string en, string it) => Italian ? it : en;

    private readonly TextBox _source = new() { MaxLength = 1024 };
    private readonly TextBox _label = new() { MaxLength = 100 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _archives = new() { Spacing = 8 };
    private readonly Button _create = new(), _refresh = new(), _cancel = new(), _suggest = new();
    private readonly StackPanel _hints = new() { Spacing = 6 };
    private readonly string? _steamAppId;
    private CancellationTokenSource? _operation;
    private bool _busy;
    private bool _syncConfigured;
    private readonly string? _gameName;
    private readonly string _suffix;

    private string Id(string baseId) => baseId + _suffix;

    /// <param name="gameName">When set, the panel serves one game: the backup label is fixed to its name and only its backups are listed.</param>
    /// <param name="idSuffix">Appended to every AutomationId so a per-game panel and the shared panel never clash.</param>
    public GameSaveBackupPanel(string? gameName = null, string idSuffix = "", string? steamAppId = null)
    {
        _gameName = gameName;
        _steamAppId = steamAppId;
        _suffix = idSuffix;
        Spacing = 10;
        AutomationProperties.SetAutomationId(this, Id("GameSaves_Panel"));
        Children.Add(new TextBlock
        {
            Text = gameName is null ? T("Save game backups", "Backup salvataggi") : T("Save games", "Salvataggi"),
            FontSize = gameName is null ? 20 : 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        Children.Add(new TextBlock
        {
            Text = T("Choose the save folder yourself, or press \"Suggest save folders\" to list likely folders that exist on this PC (only folder names and file counts are read; nothing is scanned in the background). A local copy is archived with SHA-256 per file. Restore shows a preview first, saves a copy of the current files, never deletes anything and re-checks every file. Disabled during Gaming.",
                     "Scegli tu la cartella dei salvataggi, oppure premi \"Suggerisci cartelle salvataggi\" per elencare le cartelle probabili che esistono su questo PC (vengono letti solo nomi di cartelle e numero di file; nulla viene analizzato in background). Una copia locale viene archiviata con SHA-256 per file. Il ripristino mostra prima un'anteprima, salva una copia dei file attuali, non elimina nulla e ricontrolla ogni file. Disattivato durante il gioco."),
            TextWrapping = TextWrapping.Wrap
        });

        _source.Header = T("Save folder", "Cartella salvataggi");
        AutomationProperties.SetAutomationId(_source, Id("GameSaves_Source"));
        Children.Add(_source);
        var browse = new Button { Content = T("Choose save folder", "Scegli cartella salvataggi") };
        AutomationProperties.SetAutomationId(browse, Id("GameSaves_Browse"));
        browse.Click += async (_, _) =>
        {
            if (_busy) return;
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var choice = await picker.PickSingleFolderAsync();
                if (choice is not null) _source.Text = choice.Path;
            }
            catch (Exception)
            {
                _status.Text = T("Could not open folder selection.", "Impossibile aprire la selezione cartelle.");
            }
        };
        Children.Add(browse);
        _suggest.Content = T("Suggest save folders", "Suggerisci cartelle salvataggi");
        AutomationProperties.SetAutomationId(_suggest, Id("GameSaves_Suggest"));
        _suggest.Click += async (_, _) => await SuggestAsync();
        Children.Add(_suggest);
        Children.Add(_hints);

        _label.Header = T("Backup label", "Etichetta del backup");
        _label.Text = gameName is null ? T("My save", "Il mio salvataggio") : GameSaveHookPresenter.BackupLabel(gameName);
        if (gameName is not null) _label.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_label, Id("GameSaves_Label"));
        Children.Add(_label);

        _create.Content = T("Create local backup", "Crea backup locale");
        AutomationProperties.SetAutomationId(_create, Id("GameSaves_Create"));
        _create.Click += async (_, _) => await CreateAsync();
        _refresh.Content = T("Show backups", "Mostra backup");
        AutomationProperties.SetAutomationId(_refresh, Id("GameSaves_Refresh"));
        _refresh.Click += async (_, _) => await RefreshAsync();
        _cancel.Content = T("Cancel current operation", "Annulla operazione in corso");
        AutomationProperties.SetAutomationId(_cancel, Id("GameSaves_Cancel"));
        _cancel.IsEnabled = false;
        _cancel.Click += (_, _) => _operation?.Cancel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_create);
        actions.Children.Add(_refresh);
        actions.Children.Add(_cancel);
        Children.Add(actions);
        AutomationProperties.SetAutomationId(_status, Id("GameSaves_Status"));
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(_status);
        Children.Add(_archives);
        if (gameName is null) BuildSyncSection();
        Unloaded += (_, _) => _operation?.Cancel();
    }

    private readonly TextBlock _syncStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _syncNow = new();
    private readonly StackPanel _conflicts = new() { Spacing = 10 };

    /// <summary>Copies the backups to a folder the owner picks (a cloud-synced folder, a NAS share or a USB drive) and brings back the ones this PC lacks.</summary>
    private void BuildSyncSection()
    {
        Children.Add(new TextBlock
        {
            Text = T("Keep a copy elsewhere", "Tieni una copia altrove"),
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        Children.Add(new TextBlock
        {
            Text = T("Pick a folder that your cloud app, NAS or USB drive already keeps safe. PaRuX copies new backups there and brings back the ones this PC does not have. It never talks to a cloud service itself, checks every file before keeping it, and never overwrites or deletes anything on either side.",
                     "Scegli una cartella che la tua app cloud, il NAS o la chiavetta USB già custodiscono. PaRuX vi copia i nuovi backup e riporta qui quelli che questo PC non ha. Non contatta mai un servizio cloud da solo, controlla ogni file prima di tenerlo e non sovrascrive né elimina nulla da nessuna delle due parti."),
            TextWrapping = TextWrapping.Wrap
        });
        var pick = new Button { Content = T("Choose sync folder", "Scegli cartella di sincronizzazione") };
        AutomationProperties.SetAutomationId(pick, Id("GameSaves_Sync_Choose"));
        pick.Click += async (_, _) => await ChooseSyncFolderAsync();
        var off = new Button { Content = T("Turn off", "Disattiva") };
        AutomationProperties.SetAutomationId(off, Id("GameSaves_Sync_Off"));
        off.Click += async (_, _) => await SetSyncFolderAsync(null);
        _syncNow.Content = T("Sync now", "Sincronizza ora");
        AutomationProperties.SetAutomationId(_syncNow, Id("GameSaves_Sync_Now"));
        _syncNow.IsEnabled = false;
        _syncNow.Click += async (_, _) => await SyncNowAsync();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(pick); row.Children.Add(_syncNow); row.Children.Add(off);
        Children.Add(row);
        AutomationProperties.SetAutomationId(_syncStatus, Id("GameSaves_Sync_Status"));
        AutomationProperties.SetLiveSetting(_syncStatus, AutomationLiveSetting.Polite);
        Children.Add(_syncStatus);
        Children.Add(_conflicts);
        Loaded += async (_, _) => await LoadSyncStatusAsync();
    }

    private async Task LoadSyncStatusAsync()
    {
        var result = await GamingOrchestratorClient.Current.GetGameSaveSyncAsync();
        ShowSyncStatus(result.Value);
        if (_syncConfigured) await LoadConflictsAsync();
    }

    /// <summary>Shows each game whose history forked, both sides' details side by side, and three choices. Nothing is deleted by any of them.</summary>
    private async Task LoadConflictsAsync()
    {
        _conflicts.Children.Clear();
        var result = await GamingOrchestratorClient.Current.GetGameSaveConflictsAsync();
        if (!result.Succeeded || result.Value is null) return;
        if (result.Value.IdentityConflictLabels.Count > 0)
        {
            var notice = new TextBlock
            {
                Text = IdentityConflictNotice(result.Value.IdentityConflictLabels),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(notice, Id("GameSaves_IdentityConflicts"));
            _conflicts.Children.Add(notice);
        }
        foreach (GameSaveSyncConflictDto conflict in result.Value.Conflicts)
        {
            var card = new StackPanel { Spacing = 6, Padding = new Thickness(12), BorderThickness = new Thickness(1) };
            card.Children.Add(new TextBlock
            {
                Text = T($"{conflict.Label}: saves differ between this PC and the sync folder", $"{conflict.Label}: i salvataggi sono diversi tra questo PC e la cartella di sincronizzazione"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            card.Children.Add(new TextBlock
            {
                Text = T("Both have newer backups the other lacks. Compare them, then choose. Every backup on both sides is kept whatever you choose.",
                         "Entrambi hanno backup più recenti che l'altro non ha. Confrontali, poi scegli. Tutti i backup di entrambe le parti vengono conservati qualunque cosa tu scelga."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85
            });
            var grid = new Grid { ColumnSpacing = 16 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(SideColumn(0, T("This PC", "Questo PC"), conflict.Local, conflict.LocalOnlyCount));
            grid.Children.Add(SideColumn(1, T("Sync folder", "Cartella di sincronizzazione"), conflict.Mirror, conflict.MirrorOnlyCount));
            card.Children.Add(grid);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(ChoiceButton(conflict.Label, conflict.ReviewRevision, GameSaveConflictChoices.KeepLocal, T("Keep this PC's version", "Tieni la versione di questo PC")));
            buttons.Children.Add(ChoiceButton(conflict.Label, conflict.ReviewRevision, GameSaveConflictChoices.KeepMirror, T("Keep the sync folder's version", "Tieni la versione della cartella")));
            buttons.Children.Add(ChoiceButton(conflict.Label, conflict.ReviewRevision, GameSaveConflictChoices.KeepBoth, T("Keep both", "Tieni entrambe")));
            card.Children.Add(buttons);
            if (string.IsNullOrEmpty(conflict.ReviewRevision))
                card.Children.Add(new TextBlock
                {
                    Text = T("Update Core to review and resolve this conflict.",
                        "Aggiorna il Core per verificare e risolvere questo conflitto."),
                    TextWrapping = TextWrapping.Wrap
                });
            AutomationProperties.SetAutomationId(card, Id("GameSaves_Conflict_" + conflict.Label));
            _conflicts.Children.Add(card);
        }
    }

    private static string IdentityConflictNotice(IReadOnlyList<string> labels) =>
        T("Sync paused for these games: a backup ID has conflicting records. Neither copy was changed. Review the backups separately: ",
          "Sincronizzazione sospesa per questi giochi: uno stesso ID di backup ha dati diversi. Nessuna copia è stata modificata. Verifica i backup separatamente: ")
        + string.Join(", ", labels) + ".";

    private static StackPanel SideColumn(int column, string title, GameSaveSideDto side, int extra)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = T("Newest backup: ", "Backup più recente: ") + side.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) });
        panel.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, T("{0} file(s), {1:N0} KB", "{0} file, {1:N0} KB"), side.Files, side.Bytes / 1024.0) });
        panel.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, T("{0} backup(s) only here", "{0} backup solo qui"), extra) });
        Grid.SetColumn(panel, column);
        return panel;
    }

    private Button ChoiceButton(string label, string? reviewRevision, string choice, string text)
    {
        var button = new Button { Content = text, MinHeight = 44, IsEnabled = !string.IsNullOrEmpty(reviewRevision) };
        AutomationProperties.SetAutomationId(button, Id("GameSaves_Conflict_" + choice + "_" + label));
        button.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(reviewRevision)) return;
            button.IsEnabled = false;
            var result = await GamingOrchestratorClient.Current.ResolveGameSaveConflictAsync(label, choice, reviewRevision);
            _syncStatus.Text = result.Succeeded
                ? T("Saved your choice. Press Sync now to bring both sides together.", "Scelta salvata. Premi Sincronizza ora per riunire le due parti.")
                : T("The choice was not saved (sync is paused while a game is running, or the conflict changed).",
                    "La scelta non è stata salvata (la sincronizzazione è sospesa mentre un gioco è in esecuzione, oppure il conflitto è cambiato).");
            await LoadConflictsAsync();
        };
        return button;
    }

    private void ShowSyncStatus(GameSaveSyncStatusDto? status)
    {
        _syncConfigured = status is { Configured: true, ConfigurationUnavailable: false };
        _syncNow.IsEnabled = _syncConfigured && !_busy;
        if (!_syncConfigured) _conflicts.Children.Clear();
        _syncStatus.Text = status switch
        {
            null => T("Could not check the sync settings. Try reopening this panel.",
                "Impossibile controllare le impostazioni di sincronizzazione. Prova a riaprire questo pannello."),
            { ConfigurationUnavailable: true } => T(
                "The saved sync settings could not be read. Choose the folder again or turn sync off.",
                "Impossibile leggere le impostazioni salvate. Scegli di nuovo la cartella o disattiva la sincronizzazione."),
            { Configured: true } => T("Mirroring to: ", "Copia in: ") + status.Folder,
            _ => T("No sync folder chosen. Backups stay on this PC only.", "Nessuna cartella scelta. I backup restano solo su questo PC.")
        };
    }

    private async Task ChooseSyncFolderAsync()
    {
        if (_busy) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            var choice = await picker.PickSingleFolderAsync();
            if (choice is not null) await SetSyncFolderAsync(choice.Path);
        }
        catch (Exception)
        {
            _syncStatus.Text = T("Could not open folder selection.", "Impossibile aprire la selezione cartelle.");
        }
    }

    /// <summary>Also used by tests: the folder is saved by the Core, which checks it exists and is separate from PaRuX's own backups.</summary>
    internal async Task SetSyncFolderAsync(string? folder)
    {
        var result = await GamingOrchestratorClient.Current.SetGameSaveSyncFolderAsync(folder);
        if (!result.Succeeded || result.Value is null)
        {
            _syncStatus.Text = string.IsNullOrWhiteSpace(folder)
                ? T("Could not disable sync. Wait for any sync or game to finish, then try again.",
                    "Impossibile disattivare la sincronizzazione. Attendi che l'eventuale sincronizzazione o il gioco termini, poi riprova.")
                : T("Could not save the sync folder. Wait for any sync or game to finish and choose an existing folder separate from PaRuX backups.",
                    "Impossibile salvare la cartella di sincronizzazione. Attendi che l'eventuale sincronizzazione o il gioco termini e scegli una cartella esistente, separata dai backup di PaRuX.");
            return;
        }
        ShowSyncStatus(result.Value);
    }

    private async Task SyncNowAsync()
    {
        if (_busy || !_syncConfigured) return;
        _busy = true;
        _syncNow.IsEnabled = false;
        _syncStatus.Text = T("Syncing…", "Sincronizzazione…");
        try
        {
            var result = await GamingOrchestratorClient.Current.RunGameSaveSyncAsync();
            if (!result.Succeeded || result.Value is null)
            {
                _syncStatus.Text = T("Could not confirm that sync finished. Some backups may already have been copied.",
                    "Impossibile confermare che la sincronizzazione sia terminata. Alcuni backup potrebbero essere già stati copiati.");
                return;
            }
            var r = result.Value;
            string text = string.Format(CultureInfo.CurrentCulture,
                T("Done: {0} copied out, {1} brought in, {2} already in both places.", "Fatto: {0} copiati fuori, {1} riportati qui, {2} già presenti ovunque."),
                r.Pushed, r.Pulled, r.AlreadyThere);
            if (r.Problems.Count > 0) text += " " + T("Skipped: ", "Saltati: ") + string.Join(" ", r.Problems);
            if (r.Conflicts.Count > 0)
                text += " " + T("Held back until you choose: ", "In attesa della tua scelta: ") + string.Join(", ", r.Conflicts) + ".";
            if (r.IdentityConflictLabels.Count > 0)
                text += " " + IdentityConflictNotice(r.IdentityConflictLabels);
            _syncStatus.Text = text;
            _busy = false;
            await LoadConflictsAsync();
            await RefreshAsync();
        }
        finally
        {
            _busy = false;
            _syncNow.IsEnabled = _syncConfigured;
        }
    }

    /// <summary>Read-only lookup of existing folders that probably hold this game's saves; choosing one only fills the folder field.</summary>
    private async Task SuggestAsync()
    {
        if (_busy || Visibility != Visibility.Visible) return;
        string name = (_gameName ?? _label.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            _status.Text = T("Enter the game name in the label first.", "Indica prima il nome del gioco nell'etichetta.");
            return;
        }
        _busy = true;
        _suggest.IsEnabled = false;
        try
        {
            _hints.Children.Clear();
            var result = await GamingOrchestratorClient.Current.FindGameSaveHintsAsync(new GameSaveHintRequest(name, _steamAppId));
            if (!result.Succeeded || result.Value is null)
            {
                _status.Text = T("Suggestions are unavailable right now (they are paused while a game is running).",
                    "I suggerimenti non sono disponibili ora (sono sospesi mentre un gioco è in esecuzione).");
                return;
            }
            if (result.Value.Count == 0)
            {
                _status.Text = T("No known save folder was found for this game on this PC. Choose the folder yourself.",
                    "Nessuna cartella di salvataggio nota trovata per questo gioco su questo PC. Scegli tu la cartella.");
                return;
            }
            foreach (GameSaveHintDto hint in result.Value)
            {
                var row = new StackPanel { Spacing = 4, Padding = new Thickness(8) };
                string count = hint.FilesCapped ? $"{hint.Files}+" : hint.Files.ToString(CultureInfo.CurrentUICulture);
                row.Children.Add(new TextBlock
                {
                    Text = hint.Path + $" · {count} " + T("files", "file") + " · " + HintSource(hint.Source) +
                           (hint.NewestWriteUtc is { } newest ? " · " + T("latest ", "ultimo ") + newest.ToLocalTime().ToString("g", CultureInfo.CurrentUICulture) : string.Empty),
                    TextWrapping = TextWrapping.Wrap
                });
                var use = new Button { Content = T("Use this folder", "Usa questa cartella") };
                AutomationProperties.SetAutomationId(use, Id("GameSaves_UseHint_") + _hints.Children.Count);
                AutomationProperties.SetName(use, T("Use save folder ", "Usa la cartella salvataggi ") + hint.Path);
                string chosen = hint.Path;
                use.Click += (_, _) =>
                {
                    _source.Text = chosen;
                    _status.Text = T("Folder selected. Nothing was read or changed; press Create local backup when ready.",
                        "Cartella selezionata. Nulla è stato letto o modificato; premi Crea backup locale quando vuoi.");
                };
                row.Children.Add(use);
                _hints.Children.Add(row);
            }
            _status.Text = T($"{result.Value.Count} likely save folder(s) found. Check them before use.",
                $"{result.Value.Count} cartelle di salvataggio probabili trovate. Controllale prima dell'uso.");
        }
        catch (Exception) { _status.Text = T("Could not look for save folders.", "Impossibile cercare le cartelle dei salvataggi."); }
        finally { _busy = false; _suggest.IsEnabled = true; }
    }

    private static string HintSource(string source) => source switch
    {
        "documents" => T("Documents", "Documenti"),
        "saved-games" => T("Saved Games", "Giochi salvati"),
        "appdata-local" => "AppData\\Local",
        "appdata-roaming" => "AppData\\Roaming",
        "appdata-locallow" => "AppData\\LocalLow",
        "steam-cloud" => T("Steam Cloud copy", "Copia Steam Cloud"),
        "known-title" => T("known location", "posizione nota"),
        _ => source,
    };

    private async Task CreateAsync()
    {
        if (_busy || Visibility != Visibility.Visible) return;
        string source = (_source.Text ?? "").Trim();
        string label = (_gameName is null ? (_label.Text ?? "") : GameSaveHookPresenter.BackupLabel(_gameName)).Trim();
        if (source.Length == 0 || label.Length == 0)
        {
            _status.Text = T("Choose a save folder and enter a label.", "Scegli una cartella e indica un'etichetta.");
            return;
        }
        _busy = true;
        _create.IsEnabled = false;
        _refresh.IsEnabled = false;
        try
        {
            var confirmation = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("Create a local copy of these save files?", "Creare una copia locale di questi salvataggi?"),
                Content = T("The selected folder will only be read. PaRuX will never overwrite it or launch a game.",
                    "La cartella selezionata sarà solo letta. PaRuX non la sovrascriverà né avvierà il gioco."),
                PrimaryButtonText = T("Create backup", "Crea backup"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary) return;
            _operation = new CancellationTokenSource();
            _cancel.IsEnabled = true;
            _status.Text = T("Archiving the selected save files…", "Archiviazione dei salvataggi selezionati…");
            var result = await GamingOrchestratorClient.Current.CreateGameSaveBackupAsync(
                new GameSaveBackupRequest(source, label), _operation.Token);
            _status.Text = result.Succeeded && result.Value is { } done
                ? T($"Backup created: {done.Files} files. Use Verify to check the archive.",
                    $"Backup creato: {done.Files} file. Usa Verifica per controllare l'archivio.")
                : T("Backup failed or refused. Original save files were not modified.",
                    "Backup non riuscito o rifiutato. I salvataggi originali non sono stati modificati.");
        }
        catch (OperationCanceledException)
        {
            _status.Text = T("Backup interrupted; original saves were preserved.",
                "Backup interrotto; salvataggi originali preservati.");
        }
        catch (Exception)
        {
            _status.Text = T("Backup could not complete.", "Impossibile completare il backup.");
        }
        finally
        {
            _cancel.IsEnabled = false;
            _operation?.Dispose();
            _operation = null;
            _busy = false;
            _create.IsEnabled = true;
            _refresh.IsEnabled = true;
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy || Visibility != Visibility.Visible) return;
        _busy = true;
        _refresh.IsEnabled = false;
        try
        {
            var result = await GamingOrchestratorClient.Current.ListGameSaveBackupsAsync();
            if (!result.Succeeded || result.Value is null)
            {
                _status.Text = T("Could not list local backups.", "Impossibile elencare i backup locali.");
                return;
            }
            _archives.Children.Clear();
            var shown = result.Value.Where(a => _gameName is null || GameSaveHookPresenter.BelongsToGame(a, _gameName)).ToList();
            foreach (var archive in shown.Take(50))
            {
                var row = new StackPanel { Spacing = 5, Padding = new Thickness(8) };
                row.Children.Add(new TextBlock
                {
                    Text = archive.Label + $" · {archive.Files} " + T("files", "file") +
                           $" · {archive.CreatedUtc.ToLocalTime():g}",
                    TextWrapping = TextWrapping.Wrap
                });
                var verify = new Button { Content = T("Verify archive", "Verifica archivio") };
                AutomationProperties.SetAutomationId(verify, Id("GameSaves_Verify_") + archive.Id);
                verify.Click += async (_, _) => await VerifyAsync(archive.Id);
                var restore = new Button { Content = T("Restore...", "Ripristina...") };
                AutomationProperties.SetAutomationId(restore, Id("GameSaves_Restore_") + archive.Id);
                AutomationProperties.SetName(restore, T("Restore backup ", "Ripristina il backup ") + archive.Label);
                restore.Click += async (_, _) => await RestoreAsync(archive.Id);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(verify);
                buttons.Children.Add(restore);
                row.Children.Add(buttons);
                _archives.Children.Add(row);
            }
            _status.Text = shown.Count == 0
                ? T("No local backups.", "Nessun backup locale.")
                : T($"{shown.Count} local backups.", $"{shown.Count} backup locali.");
        }
        catch (Exception) { _status.Text = T("Could not read local backups.", "Impossibile leggere i backup locali."); }
        finally { _busy = false; _refresh.IsEnabled = true; }
    }

    // A restore review belongs to one exact visible panel and target. Observe
    // both ancestor visibility and Expander state: a collapsed template can
    // keep the child mounted, and reopening it must not revive old consent.
    private sealed class RestoreReviewVisit : IDisposable
    {
        private const int MaximumAncestors = 64;
        private readonly GameSaveBackupPanel _panel;
        private readonly XamlRoot _root;
        private readonly string _target;
        private readonly List<DependencyObject> _chain;
        private readonly List<(DependencyObject Element, DependencyProperty Property, long Key)> _watches = new();
        private bool _retired;

        internal static RestoreReviewVisit? Capture(GameSaveBackupPanel panel, string target)
        {
            try
            {
                if (!panel.IsLoaded || panel.XamlRoot is not { } root || ReadVisibleChain(panel) is not { } chain)
                    return null;
                return new(panel, root, target, chain);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException
                or System.Runtime.InteropServices.COMException) { return null; }
        }

        private RestoreReviewVisit(GameSaveBackupPanel panel, XamlRoot root, string target, List<DependencyObject> chain)
        {
            _panel = panel;
            _root = root;
            _target = target;
            _chain = chain;
            try
            {
                _panel.Unloaded += OnUnloaded;
                _panel._source.TextChanged += OnTargetChanged;
                foreach (DependencyObject element in chain)
                {
                    if (element is UIElement) Watch(element, UIElement.VisibilityProperty);
                    if (element is Expander) Watch(element, Expander.IsExpandedProperty);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool IsCurrent()
        {
            if (_retired || !_panel.IsLoaded || !ReferenceEquals(_panel.XamlRoot, _root)
                || !string.Equals((_panel._source.Text ?? "").Trim(), _target, StringComparison.Ordinal)
                || ReadVisibleChain(_panel) is not { } current || current.Count != _chain.Count) return false;
            for (int i = 0; i < _chain.Count; i++)
                if (!ReferenceEquals(current[i], _chain[i])) return false;
            return true;
        }

        private static List<DependencyObject>? ReadVisibleChain(GameSaveBackupPanel panel)
        {
            var chain = new List<DependencyObject>();
            for (DependencyObject? element = panel; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (chain.Count == MaximumAncestors || element is UIElement { Visibility: not Visibility.Visible }
                    || element is Expander { IsExpanded: false }) return null;
                chain.Add(element);
            }
            return chain;
        }

        private void Watch(DependencyObject element, DependencyProperty property)
        {
            long key = element.RegisterPropertyChangedCallback(property, (_, _) => _retired = true);
            _watches.Add((element, property, key));
        }

        private void OnUnloaded(object sender, RoutedEventArgs args) => _retired = true;
        private void OnTargetChanged(object sender, TextChangedEventArgs args) => _retired = true;

        public void Dispose()
        {
            _retired = true;
            _panel.Unloaded -= OnUnloaded;
            _panel._source.TextChanged -= OnTargetChanged;
            foreach (var (element, property, key) in _watches)
                element.UnregisterPropertyChangedCallback(property, key);
            _watches.Clear();
        }
    }

    /// <summary>
    /// Dry run first (nothing written), then an explicit confirmation that states exactly what will happen, then the restore.
    /// The Core makes the automatic pre-restore copy, refuses path escapes/links and re-verifies every file; any refusal is
    /// shown in meaning instead of a generic failure.
    /// </summary>
    private async Task RestoreAsync(string id)
    {
        if (_busy || Visibility != Visibility.Visible) return;
        string target = (_source.Text ?? "").Trim();
        if (target.Length == 0)
        {
            _status.Text = T("Choose the folder to restore into first (the save folder field above).",
                "Scegli prima la cartella in cui ripristinare (il campo cartella salvataggi qui sopra).");
            return;
        }
        using var visit = RestoreReviewVisit.Capture(this, target);
        if (visit is null) return;
        _busy = true;
        _create.IsEnabled = false;
        _refresh.IsEnabled = false;
        _operation = new CancellationTokenSource();
        _cancel.IsEnabled = true;
        bool requestStarted = false;
        try
        {
            _status.Text = T("Checking the backup and what a restore would change...", "Controllo del backup e delle modifiche del ripristino...");
            var plan = await GamingOrchestratorClient.Current.PlanGameSaveRestoreAsync(id, target, _operation.Token);
            _operation.Token.ThrowIfCancellationRequested();
            if (!visit.IsCurrent())
            {
                _status.Text = GameSaveHookPresenter.RestoreUnconfirmedOutcome(false, Italian);
                return;
            }
            if (!plan.Succeeded || plan.Value is null)
            {
                _status.Text = T("The restore preview could not be completed: ", "Anteprima del ripristino non riuscita: ") + (plan.Error ?? "");
                return;
            }
            if (!plan.Value.Ok)
            {
                _status.Text = T("Restore refused, nothing was changed: ", "Ripristino rifiutato, nulla è stato modificato: ") + plan.Value.Message;
                return;
            }
            if (GameSaveHookPresenter.CaptureRestoreReview(plan.Value, id) is not { } review)
            {
                _status.Text = T("PaRuX could not verify this preview. Refresh or update the Core before restoring.",
                    "PaRuX non ha potuto verificare questa anteprima. Aggiorna i dati o il Core prima di ripristinare.");
                return;
            }
            var (create, overwrite, _, _) = GameSaveHookPresenter.Summarize(review);
            if (create + overwrite == 0)
            {
                _status.Text = T("The folder already matches this backup. Nothing to restore.", "La cartella coincide già con questo backup. Niente da ripristinare.");
                return;
            }
            var confirmation = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("Restore these save files?", "Ripristinare questi salvataggi?"),
                Content = new ScrollViewer
                {
                    MaxHeight = 340,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = T("Target folder: ", "Cartella di destinazione: ") + target + "\n\n" +
                            GameSaveHookPresenter.ConfirmationText(review, Italian),
                        TextWrapping = TextWrapping.Wrap
                    }
                },
                PrimaryButtonText = T("Restore", "Ripristina"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary)
            {
                _status.Text = T("Restore cancelled. Nothing was changed.", "Ripristino annullato. Nulla è stato modificato.");
                return;
            }
            _status.Text = T("Restoring and verifying...", "Ripristino e verifica in corso...");
            _operation.Token.ThrowIfCancellationRequested();
            if (!visit.IsCurrent())
            {
                _status.Text = T("The restore view or target changed. Open a new preview; no save files were written.",
                    "La vista o la cartella di ripristino è cambiata. Apri una nuova anteprima; nessun salvataggio è stato scritto.");
                return;
            }
            requestStarted = true;
            var done = await GamingOrchestratorClient.Current.RestoreGameSaveAsync(id, target, review.ReviewedFingerprint!, _operation.Token);
            _status.Text = done.Succeeded && done.Value is { } result &&
                string.Equals(result.Id, id, StringComparison.Ordinal)
                ? GameSaveHookPresenter.RestoreOutcome(result, Italian)
                : GameSaveHookPresenter.RestoreUnconfirmedOutcome(requestStarted, Italian) +
                    (string.IsNullOrWhiteSpace(done.Error) ? "" : " " + done.Error);
        }
        catch (OperationCanceledException)
        {
            _status.Text = GameSaveHookPresenter.RestoreUnconfirmedOutcome(requestStarted, Italian);
        }
        catch (Exception)
        {
            _status.Text = GameSaveHookPresenter.RestoreUnconfirmedOutcome(requestStarted, Italian);
        }
        finally
        {
            _operation?.Dispose();
            _operation = null;
            _cancel.IsEnabled = false;
            _busy = false;
            _create.IsEnabled = true;
            _refresh.IsEnabled = true;
        }
    }

    private async Task VerifyAsync(string id)
    {
        if (_busy || Visibility != Visibility.Visible) return;
        _busy = true;
        _refresh.IsEnabled = false;
        _create.IsEnabled = false;
        _operation = new CancellationTokenSource();
        _cancel.IsEnabled = true;
        try
        {
            _status.Text = T("Verifying the archive and file hashes…", "Verifica dell'archivio e degli hash dei file…");
            var result = await GamingOrchestratorClient.Current.VerifyGameSaveBackupAsync(id, _operation.Token);
            _status.Text = result.Succeeded && result.Value is { Valid: true } verified
                ? T($"Verified {verified.VerifiedFiles} files successfully.", $"Verificati correttamente {verified.VerifiedFiles} file.")
                : T("Backup verification failed. Do not rely on this copy.",
                    "Verifica del backup non riuscita. Non considerare affidabile questa copia.");
        }
        catch (OperationCanceledException)
        {
            _status.Text = T("Verification cancelled.", "Verifica annullata.");
        }
        catch (Exception) { _status.Text = T("Verification did not complete.", "Verifica non completata."); }
        finally
        {
            _operation?.Dispose();
            _operation = null;
            _cancel.IsEnabled = false;
            _busy = false;
            _create.IsEnabled = true;
            _refresh.IsEnabled = true;
        }
    }
}
