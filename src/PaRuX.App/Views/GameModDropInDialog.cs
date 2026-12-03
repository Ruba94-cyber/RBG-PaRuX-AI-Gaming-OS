using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

/// <summary>
/// Explicit management of PaRuX-created drop-in ZIP mods for games with a
/// verified ZIP-compatible loader. The user selects an existing mod directory,
/// separately attests compatibility and the game being closed; no files are
/// silently touched. Removal is SHA-checked and never overwrites user changes.
/// </summary>
internal static class GameModDropInDialog
{
    private static string T(string en, string it) => GameUi.T(en, it);
    private static GamingLibraryClient Client => GamingLibraryClient.Current;

    public static async Task OfferInstallAsync(XamlRoot root, GameAssetModExportDto bundle)
    {
        var proceed = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Optional: install a compatible ZIP mod", "Opzionale: installa ZIP mod compatibile"),
            Content = new TextBlock
            {
                Text = T("The exported file is not automatically recognized by all games. Install it only if you verified that THIS game's mod loader directly accepts ZIP files in an existing mods/resourcepacks/addons folder. PaRuX will add a new file and keep a SHA-checked removal receipt; it will never replace an existing file.",
                    "Il file esportato non è riconosciuto da tutti i giochi. Installalo solo se hai verificato che il mod loader di QUESTO gioco supporta ZIP autonomi in una cartella mods/resourcepacks/addons già esistente. PaRuX aggiungerà un file nuovo e conserverà una ricevuta per rimuoverlo con controllo SHA; non sostituirà file esistenti."),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = T("Select compatible mod folder", "Scegli cartella mod compatibile"),
            CloseButtonText = T("Keep ZIP only", "Conserva solo ZIP"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await proceed.ShowAsync() != ContentDialogResult.Primary) return;

        string? folder = null;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            folder = (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception)
        {
            await MessageAsync(root, T("Folder unavailable", "Cartella non disponibile"),
                T("The folder picker could not open. The exported ZIP remains unchanged.",
                    "Impossibile aprire la selezione cartella. Lo ZIP esportato resta invariato."));
            return;
        }
        if (string.IsNullOrWhiteSpace(folder)) return;
        var gameExe = new TextBox
        {
            Header = T("Actual game executable (not the launcher)", "Eseguibile effettivo del gioco (non il launcher)"),
            IsReadOnly = true,
            PlaceholderText = T("Choose the installed game's .exe", "Seleziona il file .exe del gioco installato")
        };
        AutomationProperties.SetAutomationId(gameExe, "GameAssetStudio_DropIn_GameExe");
        var chooseGameExe = new Button
        {
            Content = T("Choose game executable", "Scegli eseguibile gioco"),
            MinHeight = 44
        };
        AutomationProperties.SetAutomationId(chooseGameExe, "GameAssetStudio_DropIn_ChooseExe");
        chooseGameExe.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".exe");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var file = await picker.PickSingleFileAsync();
                if (file is not null) gameExe.Text = file.Path;
            }
            catch (Exception) { gameExe.Text = string.Empty; }
        };
        var compatible = new CheckBox
        {
            Content = T("I verified this game's loader accepts this EXACT ZIP format in this folder",
                "Ho verificato che il mod loader di questo gioco accetta QUESTO formato ZIP in questa cartella"),
            IsChecked = false
        };
        var closed = new CheckBox
        {
            Content = T("The game is offline and completely closed (not merely paused)",
                "Il gioco è offline e completamente chiuso (non soltanto in pausa)"),
            IsChecked = false
        };
        AutomationProperties.SetAutomationId(compatible, "GameAssetStudio_DropIn_Compatible");
        AutomationProperties.SetAutomationId(closed, "GameAssetStudio_DropIn_Closed");
        var content = new StackPanel { Spacing = 12, MaxWidth = 540 };
        content.Children.Add(new TextBlock
        {
            Text = T("Target folder: ", "Cartella destinazione: ") + folder,
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = T("PaRuX checks the selected game's running process before modifying this folder. Choose the actual game EXE; other child processes cannot be verified automatically.",
                "PaRuX controlla che il processo del gioco selezionato sia chiuso prima di modificare la cartella. Seleziona l'EXE effettivo del gioco: i processi ausiliari non sono verificabili automaticamente."),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(gameExe);
        content.Children.Add(chooseGameExe);
        content.Children.Add(compatible);
        content.Children.Add(closed);
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Review opt-in ZIP mod installation", "Controlla installazione ZIP mod opzionale"),
            Content = new ScrollViewer { Content = content, MaxHeight = 350 },
            PrimaryButtonText = T("Check for conflicts", "Verifica conflitti"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (compatible.IsChecked != true || closed.IsChecked != true ||
            string.IsNullOrWhiteSpace(gameExe.Text))
        {
            await MessageAsync(root, T("Install not approved", "Installazione non approvata"),
                T("Choose the real game executable and approve both confirmations. Nothing was copied.",
                    "Seleziona l'eseguibile effettivo del gioco e approva entrambe le conferme. Nessun file copiato."));
            return;
        }
        string selectedGame = gameExe.Text.Trim();
        var result = await Client.PreviewGameModPackageAsync(new GameModDropInPreviewRequest(
            bundle.BundlePath, bundle.BundleSha256, folder));
        if (!result.Succeeded || result.Value is not { } preview ||
            !GameModDropInReviewPolicy.Matches(bundle.BundleSha256, folder, bundle.RelativeAssetPath,
                preview.BundleSha256, preview.TargetModFolder, preview.RelativeAssetPath))
        {
            await MessageAsync(root, T("Conflict check unavailable", "Verifica conflitti non disponibile"),
                result.Error ?? T("The reply did not confirm the reviewed ZIP, target folder and asset. No file was copied.",
                    "La risposta non conferma lo ZIP, la cartella e la risorsa selezionati. Nessun file copiato."));
            return;
        }

        string? refusal = preview.State switch
        {
            "clear" => null,
            "duplicate" => T("A verified PaRuX ZIP already applies this image to the selected asset.",
                "Uno ZIP PaRuX verificato applica già questa immagine alla risorsa selezionata."),
            "conflict" => T("A verified PaRuX ZIP applies a different image to the same asset. Review installed mods before trying again.",
                "Uno ZIP PaRuX verificato applica un’immagine diversa alla stessa risorsa. Controlla le mod installate prima di riprovare."),
            _ => T("PaRuX could not verify all its recorded ZIP mods in this folder. Review installed mods before trying again.",
                "PaRuX non ha potuto verificare tutti gli ZIP registrati in questa cartella. Controlla le mod installate prima di riprovare.")
        };
        if (refusal is not null)
        {
            await MessageAsync(root, T("ZIP not installed", "ZIP non installato"), refusal);
            return;
        }

        var approve = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Install this ZIP?", "Installare questo ZIP?"),
            Content = new TextBlock
            {
                Text = T("No conflict was found among the ZIP mods recorded by PaRuX in this folder. Other mods and loader compatibility were not checked.",
                    "Nessun conflitto rilevato tra le mod ZIP registrate da PaRuX in questa cartella. Le altre mod e la compatibilità con il loader non sono state verificate.")
                    + Environment.NewLine + Environment.NewLine + T("Asset: ", "Risorsa: ") + preview.RelativeAssetPath,
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = T("Place new ZIP", "Aggiungi nuovo ZIP"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await approve.ShowAsync() != ContentDialogResult.Primary) return;

        var installed = await Client.InstallGameModPackageAsync(new GameModDropInInstallRequest(
            bundle.BundlePath, bundle.BundleSha256, folder, true, true, selectedGame));
        await MessageAsync(root, installed.Succeeded
            ? T("ZIP placed in mod folder", "ZIP aggiunto alla cartella mod")
            : T("Install refused", "Installazione rifiutata"),
            installed.Succeeded && installed.Value is not null
                ? T("Installed file: ", "File installato: ") + installed.Value.InstalledFile +
                  Environment.NewLine + T("A game restart may be needed. This does not guarantee the game will load the ZIP.",
                    "Potrebbe essere necessario riavviare il gioco. Non è garantito che il gioco carichi lo ZIP.")
                : installed.Error ?? T("The folder or ZIP is unsafe or no longer matches the preview; check installed mods for recovery.",
                    "La cartella o lo ZIP non è sicuro o non corrisponde più all'anteprima; controlla le mod installate per il recupero."));
    }

    public static async Task ShowInstalledAsync(XamlRoot root)
    {
        var result = await Client.GetInstalledGameModPackagesAsync();
        if (!result.Succeeded || result.Value is null)
        {
            await MessageAsync(root, T("Mod receipts unavailable", "Ricevute mod non disponibili"),
                result.Error ?? T("Could not read local mod installation receipts.",
                    "Impossibile leggere le ricevute delle installazioni mod."));
            return;
        }
        if (result.Value.Count == 0)
        {
            await MessageAsync(root, T("No PaRuX ZIP mods installed", "Nessuna mod ZIP PaRuX installata"),
                T("ZIP files exported for manual use are not treated as installed.",
                    "Gli ZIP esportati per uso manuale non risultano installati."));
            return;
        }
        var select = new ComboBox
        {
            Header = T("PaRuX-installed ZIP mods", "Mod ZIP installate da PaRuX"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(select, "GameAssetStudio_DropIn_Installed");
        foreach (GameModDropInReceiptDto item in result.Value)
            select.Items.Add(new ComboBoxItem
            {
                Tag = item,
                Content = item.GameName + " — " + StateLabel(item.State) + " — " +
                    System.IO.Path.GetFileName(item.InstalledFile)
            });
        select.SelectedIndex = 0;
        var closed = new CheckBox
        {
            Content = T("I confirm the game is offline and fully closed",
                "Confermo che il gioco è offline e completamente chiuso"),
            IsChecked = false
        };
        AutomationProperties.SetAutomationId(closed, "GameAssetStudio_DropIn_RemoveClosed");
        using var reviewAttempt = new GameModDetachReviewAttempt();
        var reviewButton = new Button
        {
            Content = T("Review ZIP", "Verifica ZIP"),
            MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(reviewButton, "GameAssetStudio_DropIn_ReviewZip");
        AutomationProperties.SetName(reviewButton, T("Review the selected ZIP and its dependents",
            "Verifica lo ZIP selezionato e le mod che ne dipendono"));
        var reviewStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(reviewStatus, "GameAssetStudio_DropIn_ReviewZipStatus");
        AutomationProperties.SetLiveSetting(reviewStatus, AutomationLiveSetting.Polite);
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12, MaxWidth = 560 };
        panel.Children.Add(select);
        panel.Children.Add(details);
        panel.Children.Add(closed);
        panel.Children.Add(reviewButton);
        panel.Children.Add(reviewStatus);
        var ask = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Installed AI ZIP mods", "Mod IA ZIP installate"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 410 },
            PrimaryButtonText = T("Remove selected ZIP safely", "Rimuovi ZIP selezionato in sicurezza"),
            SecondaryButtonText = T("Make verified backup", "Crea backup verificato"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close
        };

        GameModDropInReceiptDto? CurrentSelection() =>
            (select.SelectedItem as ComboBoxItem)?.Tag as GameModDropInReceiptDto;

        void RefreshReviewButton()
        {
            bool supported = GameModDropInReviewPolicy.DetachReviewRequest(CurrentSelection(), closed.IsChecked == true) != null;
            reviewButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
            reviewButton.IsEnabled = supported && !reviewAttempt.IsBusy;
        }

        void RefreshActions()
        {
            reviewAttempt.Invalidate();
            reviewStatus.Text = string.Empty;
            RefreshReviewButton();
            ask.IsPrimaryButtonEnabled = false;
            ask.IsSecondaryButtonEnabled = false;
            if (select.SelectedItem is not ComboBoxItem { Tag: GameModDropInReceiptDto item })
            {
                details.Text = string.Empty;
                return;
            }

            details.Text = T("Installed path: ", "Percorso installato: ") + item.InstalledFile +
                Environment.NewLine + T("Game executable: ", "Eseguibile gioco: ") + item.GameExecutablePath +
                Environment.NewLine + T("State: ", "Stato: ") + StateLabel(item.State) +
                Environment.NewLine + T("Backup: ", "Backup: ") + ArchiveStateLabel(item.ArchiveState) +
                Environment.NewLine + T("A backup does not disable the mod. PaRuX will preserve receipts with recovery data.",
                    "Il backup non disattiva la mod. PaRuX conserva le ricevute con dati di recupero.");
            ask.PrimaryButtonText = item.State == "missing"
                ? T("Forget missing ZIP receipt", "Rimuovi ricevuta dello ZIP assente")
                : T("Remove selected ZIP safely", "Rimuovi ZIP selezionato in sicurezza");
            ask.IsPrimaryButtonEnabled = closed.IsChecked == true &&
                GameModDropInReviewPolicy.CanRemove(item.State, item.ArchiveState);
            bool restore = item.State == "backup-only";
            ask.SecondaryButtonText = restore
                ? T("Restore verified ZIP", "Ripristina ZIP verificato") : T("Make verified backup", "Crea backup verificato");
            ask.IsSecondaryButtonEnabled = closed.IsChecked == true &&
                (restore
                    ? GameModDropInReviewPolicy.CanRestoreBackup(item.State, item.ArchiveState, item.InstalledSha256)
                    : GameModDropInReviewPolicy.CanStageBackup(item.State, item.ArchiveState, item.InstalledSha256));
        }

        select.SelectionChanged += (_, _) => RefreshActions();
        closed.Checked += (_, _) => RefreshActions();
        closed.Unchecked += (_, _) => RefreshActions();
        ask.Closing += (_, _) => reviewAttempt.Dispose();
        reviewButton.Click += async (_, _) =>
        {
            var selectedForReview = CurrentSelection();
            var request = GameModDropInReviewPolicy.DetachReviewRequest(selectedForReview, closed.IsChecked == true);
            if (request == null || reviewAttempt.TryBegin() is not CancellationTokenSource attempt) return;
            RefreshReviewButton();
            reviewStatus.Text = T("Checking this ZIP and its backup…", "Verifica dello ZIP e del suo backup…");
            try
            {
                var response = await Client.ReviewInstalledGameModZipAsync(request, attempt.Token);
                if (!reviewAttempt.Owns(attempt) || !ReferenceEquals(CurrentSelection(), selectedForReview) ||
                    closed.IsChecked != true) return;

                var reviewed = GameModDropInReviewPolicy.BindDetachReview(request, response);
                string pair = reviewed.PairVerified
                    ? T("The installed ZIP and its separate backup match.", "Lo ZIP installato e il backup separato corrispondono.")
                    : T("PaRuX could not verify the installed ZIP and its separate backup.",
                        "PaRuX non ha potuto verificare lo ZIP installato e il suo backup separato.");
                string dependencies = reviewed.Dependencies switch
                {
                    GameModReverseReview.Clear => T("No installed PaRuX ZIP was found that directly requires this ZIP.",
                        "Non risultano ZIP PaRuX installati che richiedano direttamente questo ZIP."),
                    GameModReverseReview.Blocked => T("An installed PaRuX ZIP directly requires this ZIP.",
                        "Uno ZIP PaRuX installato richiede direttamente questo ZIP."),
                    _ => T("Direct dependents could not be verified.", "Non è stato possibile verificare le dipendenze dirette.")
                };
                reviewStatus.Text = pair + Environment.NewLine + dependencies + Environment.NewLine +
                    T("This review changes nothing and does not authorize removal or confirm loader compatibility.",
                        "Questa verifica non modifica nulla, non autorizza la rimozione e non conferma la compatibilità con il loader.");
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            finally
            {
                bool repaint = reviewAttempt.Owns(attempt);
                reviewAttempt.Finish(attempt);
                if (repaint) RefreshReviewButton();
            }
        };
        RefreshActions();
        ContentDialogResult action = await ask.ShowAsync();
        if (action == ContentDialogResult.None || closed.IsChecked != true ||
            select.SelectedItem is not ComboBoxItem { Tag: GameModDropInReceiptDto selected }) return;

        if (action == ContentDialogResult.Secondary)
        {
            if (GameModDropInReviewPolicy.CanRestoreBackup(selected.State, selected.ArchiveState, selected.InstalledSha256))
            {
                await RestoreVerifiedBackupAsync(root, selected);
                return;
            }
            if (!GameModDropInReviewPolicy.CanStageBackup(selected.State, selected.ArchiveState, selected.InstalledSha256))
                return;
            var backup = await Client.StageGameModPackageBackupAsync(new GameModDropInArchiveRequest(
                selected.Id, selected.InstalledSha256, Consent: true, OfflineGameClosedConfirmed: true));
            bool confirmed = backup.Succeeded && backup.Value is { ArchiveState: "staged", State: "installed" } receipt &&
                receipt.Id == selected.Id &&
                string.Equals(receipt.InstalledSha256, selected.InstalledSha256, StringComparison.OrdinalIgnoreCase);
            await MessageAsync(root, confirmed ? T("Verified backup saved", "Backup verificato salvato")
                : T("Backup not confirmed", "Backup non confermato"),
                confirmed ? T("PaRuX saved a verified backup. The installed ZIP was not changed and can still be loaded by the game.",
                    "PaRuX ha salvato una copia verificata. Lo ZIP installato non è stato modificato e il gioco può ancora caricarlo.")
                    : backup.Error ?? T("Reopen the installed-mod list to check whether a backup is pending.",
                        "Riapri l’elenco delle mod installate per verificare se resta un backup in sospeso."));
            return;
        }

        if (action != ContentDialogResult.Primary ||
            !GameModDropInReviewPolicy.CanRemove(selected.State, selected.ArchiveState)) return;
        var remove = await Client.RemoveGameModPackageAsync(
            new GameModDropInRemoveRequest(selected.Id, Consent: true, OfflineGameClosedConfirmed: true));
        await MessageAsync(root, remove.Succeeded
            ? T("Mod receipt cleared", "Ricevuta mod rimossa")
            : T("Mod removal refused", "Rimozione mod rifiutata"),
            remove.Succeeded
                ? T("PaRuX cleared the receipt. If the recorded ZIP was still present, only the unchanged PaRuX copy was removed.",
                    "PaRuX ha rimosso la ricevuta. Se lo ZIP registrato era ancora presente, è stata rimossa solo la copia PaRuX rimasta invariata.")
                : remove.Error ?? T("The ZIP or folder may have changed. No unknown file was deleted.",
                    "Lo ZIP o la cartella potrebbero essere cambiati. Nessun file sconosciuto è stato eliminato."));
    }

    private static async Task RestoreVerifiedBackupAsync(XamlRoot root, GameModDropInReceiptDto reviewed)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Restore this verified ZIP?", "Ripristinare questo ZIP verificato?"),
            Content = new TextBlock
            {
                Text = reviewed.GameName + Environment.NewLine + reviewed.InstalledFile + Environment.NewLine + Environment.NewLine +
                    T("PaRuX will recreate only the missing ZIP from its verified backup. It will not replace any file or start the game. The backup remains available.",
                        "PaRuX ricreerà solo lo ZIP assente dalla copia verificata. Non sostituirà alcun file e non avvierà il gioco. Il backup resterà disponibile."),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = T("Restore ZIP", "Ripristina ZIP"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        var result = await Client.RestoreGameModPackageBackupAsync(new GameModDropInRestoreRequest(
            reviewed.Id, reviewed.InstalledSha256, Consent: true, OfflineGameClosedConfirmed: true));
        bool restored = result.Succeeded && GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, result.Value);
        await MessageAsync(root, restored ? T("Verified ZIP restored", "ZIP verificato ripristinato")
            : T("Restore not confirmed", "Ripristino non confermato"),
            restored ? T("The original ZIP path was restored and the backup kept. The game was not launched.",
                "Lo ZIP è stato ripristinato nel percorso originale e il backup è stato conservato. Il gioco non è stato avviato.")
            : T("Reopen the installed-mod list to check the ZIP and backup. The directory or game state may have changed.",
                "Riapri l’elenco delle mod per controllare lo ZIP e il backup. La cartella o lo stato del gioco potrebbero essere cambiati."));
    }

    /// <summary>Receipt states arrive as stable English API tokens; the screen shows them in the UI language.</summary>
    internal static string StateLabel(string state) => state switch
    {
        "installed" => T("installed", "installata"),
        "changed" => T("changed by the user (kept)", "modificata dall'utente (conservata)"),
        "missing" => T("ZIP missing (receipt only)", "ZIP assente (solo ricevuta)"),
        "backup-only" => T("ZIP absent; verified backup kept", "ZIP assente; backup verificato conservato"),
        "unsafe" => T("unsafe folder (needs review)", "cartella non sicura (da controllare)"),
        "unbound" => T("old receipt without game (cannot delete)", "vecchia ricevuta senza gioco (non eliminabile)"),
        "unverified" => T("not verified yet", "non ancora verificata"),
        _ => state
    };

    private static string ArchiveStateLabel(string? state) => state switch
    {
        "none" => T("not staged", "non presente"),
        "pending" => T("copy pending; retry staging", "copia in sospeso; riprova il backup"),
        "staged" => T("verified copy", "copia verificata"),
        _ => T("unverified; needs review", "non verificato; da controllare")
    };

    private static async Task MessageAsync(XamlRoot root, string title, string message)
    {
        await new ContentDialog
        {
            XamlRoot = root, Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = T("Close", "Chiudi")
        }.ShowAsync();
    }
}
