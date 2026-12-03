using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class ManualGameLibraryView
{
    private async Task ManageEmulatorSaveFolderAsync(ManualGameDto game)
    {
        if (_busy || XamlRoot is not { } root || App.MainWin is null) return;
        SetBusy(true);
        var client = GamingOrchestratorClient.Current;
        try
        {
            var stored = await client.GetEmulatorSaveFolderAsync(game.Id);
            if (!stored.Succeeded || stored.Value is null)
            {
                _status.Text = T("Could not read the save folder for this game.", "Impossibile leggere la cartella salvataggi di questo gioco.");
                return;
            }
            string? current = stored.Value.Folder;
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = game.Name + "\n\n" + (current ?? T("No folder saved.", "Nessuna cartella salvata.")) + "\n\n" +
                    T("Remembering a folder does not read or change files. You can create a backup only after reviewing the saved folder.",
                        "Memorizzare il percorso non legge né modifica file. Puoi creare un backup solo dopo aver controllato la cartella salvata."),
                TextWrapping = TextWrapping.Wrap
            });
            var choose = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Game save folder", "Cartella salvataggi del gioco"),
                Content = content,
                PrimaryButtonText = T("Choose folder", "Scegli cartella"),
                SecondaryButtonText = current is null ? "" : T("Forget folder", "Rimuovi percorso"),
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close
            };
            bool backupRequested = false;
            bool listRequested = false;
            var list = new Button { Content = T("Verified backups for this game", "Backup verificati di questo gioco") };
            AutomationProperties.SetAutomationId(list, "GameLibrary_EmulatorSave_VerifiedBackups");
            list.Click += (_, _) =>
            {
                listRequested = true;
                choose.Hide();
            };
            content.Children.Add(list);
            if (current is not null)
            {
                var backup = new Button { Content = T("Create local backup", "Crea backup locale") };
                AutomationProperties.SetAutomationId(backup, "GameLibrary_EmulatorSave_Backup");
                backup.Click += (_, _) =>
                {
                    backupRequested = true;
                    choose.Hide();
                };
                content.Children.Add(backup);
            }
            var decision = await choose.ShowAsync();
            if (listRequested)
            {
                await ShowVerifiedEmulatorBackupsAsync(root, game, current);
                return;
            }
            if (backupRequested && current is not null)
            {
                await BackupRememberedEmulatorFolderAsync(root, game, current);
                return;
            }
            if (decision == ContentDialogResult.Secondary && current is not null)
            {
                var cleared = await client.ClearEmulatorSaveFolderAsync(game.Id);
                var check = cleared.Succeeded ? await client.GetEmulatorSaveFolderAsync(game.Id) : null;
                _status.Text = check is { Succeeded: true, Value: { Folder: null } }
                    ? T("Folder forgotten. No files were deleted.", "Percorso rimosso. Nessun file è stato eliminato.")
                    : T("Folder removal was not confirmed. Exit Gaming and try again.",
                        "Rimozione del percorso non confermata. Esci dalla modalità Gaming e riprova.");
                return;
            }
            if (decision != ContentDialogResult.Primary) return;

            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            var selection = await picker.PickSingleFolderAsync();
            if (selection is null || string.IsNullOrWhiteSpace(selection.Path)) return;
            var confirm = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Remember this folder?", "Salvare questo percorso?"),
                Content = new TextBlock { Text = game.Name + "\n\n" + selection.Path, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = T("Save folder", "Salva percorso"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            var saved = await client.SaveEmulatorSaveFolderAsync(game.Id, selection.Path);
            var readback = saved.Succeeded ? await client.GetEmulatorSaveFolderAsync(game.Id) : null;
            bool matches = readback is { Succeeded: true, Value.Folder: string confirmedFolder } &&
                string.Equals(Path.TrimEndingDirectorySeparator(selection.Path), Path.TrimEndingDirectorySeparator(confirmedFolder),
                    StringComparison.OrdinalIgnoreCase);
            _status.Text = matches
                ? T("Save folder remembered for this game.", "Cartella salvataggi memorizzata per questo gioco.")
                : T("The folder was not confirmed. Choose an existing local folder and keep Gaming off.",
                    "Cartella non confermata. Scegli una cartella locale esistente e tieni disattivata la modalità Gaming.");
        }
        catch (Exception)
        {
            _status.Text = T("Could not change the save folder.", "Impossibile cambiare la cartella salvataggi.");
        }
        finally { SetBusy(false); }
    }

    private async Task ShowVerifiedEmulatorBackupsAsync(XamlRoot root, ManualGameDto game, string? savedFolder)
    {
        string? after = null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var result = await GamingOrchestratorClient.Current.ListEmulatorSaveFolderBackupsAsync(game.Id, after);
            if (!result.Succeeded || result.Value is not { } page)
            {
                _status.Text = T("Could not verify backups for this game. Exit Gaming and try again.",
                    "Impossibile verificare i backup di questo gioco. Esci dalla modalità Gaming e riprova.");
                return;
            }
            var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
            ContentDialog? active = null;
            GameSaveBackupDto? forPreview = null;
            panel.Children.Add(new TextBlock
            {
                Text = T("This list includes only verified backups bound to this imported game. Older or generic copies remain in Save backups.",
                    "L'elenco include solo i backup verificati associati a questo gioco importato. Le copie precedenti o generiche restano in Backup dei salvataggi."),
                TextWrapping = TextWrapping.Wrap
            });
            if (page.Backups.Count == 0)
                panel.Children.Add(new TextBlock { Text = T("No verified backup on this page.", "Nessun backup verificato in questa pagina.") });
            foreach (var item in page.Backups)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = item.Label + "\n" + item.CreatedUtc.ToLocalTime().ToString("g") + " · " +
                        T("Files: ", "File: ") + item.Files + "\nSHA-256: " + item.ArchiveSha256,
                    TextWrapping = TextWrapping.Wrap
                });
                if (savedFolder is not null && item.ArchiveSha256 is { Length: 64 } && item.ArchiveSha256.All(Uri.IsHexDigit))
                {
                    var preview = new Button { Content = T("Preview restore", "Anteprima ripristino") };
                    AutomationProperties.SetAutomationId(preview, "GameLibrary_EmulatorSave_Preview_" + item.Id);
                    preview.Click += (_, _) =>
                    {
                        forPreview = item;
                        active?.Hide();
                    };
                    panel.Children.Add(preview);
                }
            }
            if (page.ExcludedCount > 0)
                panel.Children.Add(new TextBlock
                {
                    Text = T($"Could not verify {page.ExcludedCount} matching receipt(s).", $"Impossibile verificare {page.ExcludedCount} ricevute corrispondenti."),
                    TextWrapping = TextWrapping.Wrap
                });
            string? next = page.NextAfter;
            bool hasNext = !string.IsNullOrWhiteSpace(next) && visited.Count < 100 && !visited.Contains(next);
            active = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Verified save backups", "Backup salvataggi verificati"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 400 },
                PrimaryButtonText = hasNext ? T("Next page", "Pagina successiva") : "",
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close
            };
            var decision = await active.ShowAsync();
            if (forPreview is { } selected && savedFolder is { } folder)
            {
                await ShowEmulatorRestorePreviewAsync(root, game, folder, selected);
                return;
            }
            if (decision != ContentDialogResult.Primary || !hasNext || next is null) return;
            visited.Add(next);
            after = next;
        }
    }

    private async Task ShowEmulatorRestorePreviewAsync(XamlRoot root, ManualGameDto game,
        string folder, GameSaveBackupDto backup)
    {
        var result = await GamingOrchestratorClient.Current.PreviewEmulatorSaveFolderRestoreAsync(
            game.Id, backup.Id, folder, backup.ArchiveSha256);
        if (!result.Succeeded || result.Value is not { Ok: true } plan ||
            !string.Equals(plan.Id, backup.Id, StringComparison.Ordinal))
        {
            _status.Text = T("Restore preview not confirmed. Reopen the game folder and check Gaming state.",
                "Anteprima non confermata. Riapri la cartella del gioco e controlla lo stato Gaming.");
            return;
        }
        var panel = new StackPanel { Spacing = 8, MaxWidth = 560 };
        panel.Children.Add(new TextBlock
        {
            Text = game.Name + "\n" + folder + "\n\n" +
                T("Read-only preview. No files were restored or changed.",
                    "Anteprima in sola lettura. Nessun file è stato ripristinato o modificato."),
            TextWrapping = TextWrapping.Wrap
        });
        int create = plan.Items.Count(i => i.Action == "create");
        int overwrite = plan.Items.Count(i => i.Action == "overwrite");
        int unchanged = plan.Items.Count(i => i.Action == "unchanged");
        panel.Children.Add(new TextBlock
        {
            Text = T($"Add: {create} · Replace: {overwrite} · Keep: {unchanged}",
                $"Aggiungi: {create} · Sostituisci: {overwrite} · Mantieni: {unchanged}"),
            TextWrapping = TextWrapping.Wrap
        });
        foreach (var item in plan.Items.Take(50))
        {
            string action = item.Action switch
            {
                "create" => T("Add", "Aggiungi"),
                "overwrite" => T("Replace", "Sostituisci"),
                "unchanged" => T("Keep", "Mantieni"),
                _ => T("Unknown", "Sconosciuto")
            };
            panel.Children.Add(new TextBlock { Text = action + ": " + item.Name, TextWrapping = TextWrapping.Wrap });
        }
        if (plan.Items.Count > 50)
            panel.Children.Add(new TextBlock { Text = T("Showing the first 50 files.", "Mostrati i primi 50 file.") });
        await new ContentDialog
        {
            XamlRoot = root,
            Title = T("Restore preview", "Anteprima ripristino"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 400 },
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close
        }.ShowAsync();
    }

    private async Task BackupRememberedEmulatorFolderAsync(XamlRoot root, ManualGameDto game, string reviewedFolder)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Back up this save folder?", "Creare il backup di questa cartella?"),
            Content = new TextBlock
            {
                Text = game.Name + "\n\n" + reviewedFolder + "\n\n" +
                    T("PaRuX will create a new verified local copy without changing the source. You can find it in Save backups.",
                        "PaRuX creerà una nuova copia locale verificata senza modificare i file originali. La trovi in Backup dei salvataggi."),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = T("Create backup", "Crea backup"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        var backup = await GamingOrchestratorClient.Current.CreateEmulatorSaveFolderBackupAsync(game.Id, reviewedFolder);
        bool confirmed = backup is { Succeeded: true, Value: { Id.Length: > 0, ArchiveSha256.Length: 64 } receipt } &&
            receipt.ArchiveSha256.All(Uri.IsHexDigit);
        _status.Text = confirmed
            ? T("Local backup created and verified. Your source files were not changed.",
                "Backup locale creato e verificato. I file originali non sono stati modificati.")
            : T("Backup not confirmed. Check the saved folder and leave Gaming mode before retrying.",
                "Backup non confermato. Controlla il percorso salvato ed esci dalla modalità Gaming prima di riprovare.");
    }
}
