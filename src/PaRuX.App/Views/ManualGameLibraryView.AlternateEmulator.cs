using System;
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
    private async Task ManageAlternateEmulatorAsync(ManualGameDto game)
    {
        if (_busy || string.IsNullOrWhiteSpace(game.EmulatorId) || string.IsNullOrWhiteSpace(game.GameFilePath) ||
            XamlRoot is not { } root) return;
        EmulatorAlternateChoiceDto? reviewedLaunch = null;
        SetBusy(true);
        try
        {
            var result = await GamingOrchestratorClient.Current.GetAlternateEmulatorAsync(game.Id);
            if (!result.Succeeded || result.Value == null)
            {
                _status.Text = T("Could not read the alternate emulator for this game.",
                    "Impossibile leggere l'emulatore alternativo di questo gioco.");
                return;
            }

            var current = result.Value.Alternate;
            var manage = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Alternate emulator", "Emulatore alternativo"),
                Content = new TextBlock
                {
                    Text = game.Name + "\n\n" + (current is null
                        ? T("No alternate is saved. The normal Play button still uses the default emulator.",
                            "Nessun alternativo salvato. Il pulsante Gioca continua a usare l'emulatore predefinito.")
                        : T("Saved alternate: ", "Alternativo salvato: ") + current.ExecutablePath),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = current is null ? "" : T("Play with alternate", "Gioca con l'alternativo"),
                SecondaryButtonText = T("Choose or manage", "Scegli o gestisci"),
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close
            };
            var action = await manage.ShowAsync();
            if (action == ContentDialogResult.Primary && current is not null)
                reviewedLaunch = current;
            else if (action == ContentDialogResult.Secondary)
                await ChooseAlternateEmulatorAsync(root, game, current);
        }
        catch (Exception)
        {
            _status.Text = T("Could not open alternate emulator settings.", "Impossibile aprire le impostazioni dell'emulatore alternativo.");
        }
        finally { SetBusy(false); }

        // The normal launch confirmation displays the exact path and sends it with this request.
        if (reviewedLaunch is not null) await LaunchAsync(game, reviewedLaunch);
    }

    private async Task ChooseAlternateEmulatorAsync(XamlRoot root, ManualGameDto game, EmulatorAlternateChoiceDto? current)
    {
        var client = GamingOrchestratorClient.Current;
        var catalog = await client.GetEmulatorsAsync(); // disk discovery only after this explicit action
        var candidates = catalog.Succeeded && catalog.Value is { } available
            ? EmulatorAlternateUiPolicy.DetectedCandidates(game, available) : Array.Empty<EmulatorAlternateChoiceDto>();
        var list = new ComboBox { Header = T("Emulators for this game format", "Emulatori per questo formato"),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(list, "GameLibrary_AlternateEmulator_Candidates");
        foreach (var candidate in candidates)
        {
            string name = catalog.Value?.Emulators.FirstOrDefault(item =>
                string.Equals(item.Id, candidate.EmulatorId, StringComparison.OrdinalIgnoreCase))?.Name ?? candidate.EmulatorId;
            list.Items.Add(new ComboBoxItem { Content = name + " (" + candidate.ExecutablePath + ")", Tag = candidate });
        }
        // Saving requires an explicit selection, even if only one candidate was detected.
        var help = new TextBlock { Text = !catalog.Succeeded
            ? T("Could not scan installed emulators. Try again with Gaming mode off.", "Scansione non riuscita. Riprova con la modalità Gaming disattivata.")
            : candidates.Length == 0
                ? T("No alternate was detected for this game format.", "Nessun alternativo rilevato per questo formato di gioco.")
                : T("Choose a detected emulator for this game only. The default will not change.",
                    "Scegli un emulatore rilevato solo per questo gioco. Il predefinito non cambia."),
            TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(help);
        panel.Children.Add(list);
        var browse = new Button
        {
            Content = T("Choose another install of the default emulator", "Scegli un'altra installazione dell'emulatore predefinito"),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(browse, "GameLibrary_AlternateEmulator_Browse");
        panel.Children.Add(browse);
        var choose = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Manage alternate emulator", "Gestisci emulatore alternativo"),
            Content = panel,
            PrimaryButtonText = T("Save alternate", "Salva alternativo"),
            IsPrimaryButtonEnabled = false,
            SecondaryButtonText = current is null ? "" : T("Forget saved alternate", "Rimuovi alternativo salvato"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        list.SelectionChanged += (_, _) => choose.IsPrimaryButtonEnabled = list.SelectedItem is ComboBoxItem { Tag: EmulatorAlternateChoiceDto };
        browse.Click += async (_, _) =>
        {
            if (App.MainWin is null) return;
            browse.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add(".exe");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                if (string.Equals(file.Path, game.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                {
                    help.Text = T("That file is already the default emulator.", "Quel file è già l'emulatore predefinito.");
                    return;
                }
                var choice = new EmulatorAlternateChoiceDto(game.EmulatorId, file.Path);
                var existing = list.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                    item.Tag is EmulatorAlternateChoiceDto known &&
                    string.Equals(known.ExecutablePath, file.Path, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new ComboBoxItem { Content = file.Path, Tag = choice };
                    list.Items.Add(existing);
                }
                list.SelectedItem = existing;
            }
            catch (Exception)
            {
                help.Text = T("Could not open the executable picker.", "Impossibile aprire la selezione dell'eseguibile.");
            }
            finally { browse.IsEnabled = true; }
        };
        var action = await choose.ShowAsync();
        if (action == ContentDialogResult.Primary && list.SelectedItem is ComboBoxItem { Tag: EmulatorAlternateChoiceDto selected })
        {
            var saved = await client.SaveAlternateEmulatorAsync(game.Id, selected);
            _status.Text = saved.Succeeded
                ? T("Alternate saved. The default is unchanged.", "Alternativo salvato. Il predefinito non è cambiato.")
                : T("The choice was refused. Check that the executable and game file still exist.",
                    "Scelta rifiutata. Controlla che l'eseguibile e il file di gioco esistano ancora.");
        }
        else if (action == ContentDialogResult.Secondary && current is not null)
        {
            var cleared = await client.ClearAlternateEmulatorAsync(game.Id);
            _status.Text = cleared.Succeeded
                ? T("Alternate removed from this game. No files were deleted.", "Alternativo rimosso da questo gioco. Nessun file eliminato.")
                : T("Could not remove the saved alternate.", "Impossibile rimuovere l'alternativo salvato.");
        }
    }
}
