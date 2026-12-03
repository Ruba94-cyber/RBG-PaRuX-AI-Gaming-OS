using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ManualGameLibraryView
{
    private sealed record HdrPanel(StackPanel Card, StackPanel Content, CancellationTokenSource Lifetime);
    private HdrPanel? _hdrPreference;

    private void CloseHdrPreference()
    {
        var previous = _hdrPreference;
        if (previous == null) return;
        _hdrPreference = null;
        previous.Lifetime.Cancel();
        previous.Lifetime.Dispose();
        previous.Card.Children.Remove(previous.Content);
    }

    private void AddHdrPreferenceAction(StackPanel card, ManualGameDto game)
    {
        if (!ManualGameHdrPreferencePolicy.CanEdit(game)) return;
        var open = new Button
        {
            Content = T("HDR launch check", "Verifica HDR all’avvio"),
            MinHeight = _consolePresentation ? 56 : 44,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(open, "GameLibrary_HdrPreference_" + game.Id);
        AutomationProperties.SetName(open, T("HDR launch check for ", "Verifica HDR all’avvio per ") + game.Name);
        open.Click += async (_, _) => await OpenHdrPreferenceAsync(card, open, game);
        card.Unloaded += (_, _) =>
        {
            if (ReferenceEquals(_hdrPreference?.Card, card)) CloseHdrPreference();
        };
        card.Children.Add(open);
    }

    private async Task OpenHdrPreferenceAsync(StackPanel card, Button opener, ManualGameDto game)
    {
        if (!opener.IsLoaded || _busy || !ManualGameHdrPreferencePolicy.CanEdit(game) ||
            ReferenceEquals(_hdrPreference?.Card, card)) return;
        CloseHdrPreference();
        CloseCardModInventory();

        var content = new StackPanel { Spacing = 6 };
        var source = new CancellationTokenSource();
        var pane = new HdrPanel(card, content, source);
        CancellationToken token = source.Token;
        _hdrPreference = pane;

        var explanation = new TextBlock
        {
            Text = T("This checks HDR readiness before launching this game. It never turns Windows HDR on or off.",
                "Questo controllo verifica l’HDR prima dell’avvio del gioco. Non attiva né disattiva mai l’HDR di Windows."),
            TextWrapping = TextWrapping.Wrap
        };
        var modes = new ComboBox
        {
            Header = T("HDR check for this game", "Verifica HDR per questo gioco"),
            IsEnabled = false
        };
        modes.Items.Add(new ComboBoxItem { Content = T("System (no readiness check)", "Sistema (nessuna verifica)"), Tag = "system" });
        modes.Items.Add(new ComboBoxItem { Content = T("Prefer HDR (allow launch if unavailable)", "Preferisci HDR (consenti l’avvio se non disponibile)"), Tag = "prefer" });
        modes.Items.Add(new ComboBoxItem { Content = T("Require HDR (block launch if not verified)", "Richiedi HDR (blocca l’avvio se non verificato)"), Tag = "require" });
        AutomationProperties.SetAutomationId(modes, "GameLibrary_HdrPreference_Mode");
        var status = new TextBlock
        {
            Text = T("Reading the saved preference…", "Lettura della preferenza salvata…"),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(status, "GameLibrary_HdrPreference_Status");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var save = new Button { Content = T("Save HDR check", "Salva verifica HDR"), MinHeight = 44, IsEnabled = false };
        AutomationProperties.SetAutomationId(save, "GameLibrary_HdrPreference_Save");
        var close = new Button { Content = T("Close HDR options", "Chiudi opzioni HDR"), MinHeight = 44 };
        AutomationProperties.SetAutomationId(close, "GameLibrary_HdrPreference_Close");
        close.Click += (_, _) =>
        {
            if (!ReferenceEquals(_hdrPreference, pane)) return;
            CloseHdrPreference();
            if (opener.IsLoaded) opener.Focus(FocusState.Programmatic);
        };

        content.Children.Add(explanation);
        content.Children.Add(modes);
        content.Children.Add(status);
        content.Children.Add(save);
        content.Children.Add(close);
        card.Children.Insert(card.Children.IndexOf(opener) + 1, content);

        ManualGameHdrPreferenceDto? reviewed = null;
        bool saving = false;
        bool Owns() => ReferenceEquals(_hdrPreference, pane) && !token.IsCancellationRequested && opener.IsLoaded;
        bool Matches(ManualGameHdrPreferenceDto? result) =>
            result != null && string.Equals(result.GameId, game.Id, StringComparison.Ordinal) &&
            ManualGameHdrPreferencePolicy.ValidRevision(result.Revision) &&
            ManualGameHdrPreferencePolicy.ValidMode(result.HdrMode);
        void RefreshSave()
        {
            string? staged = (modes.SelectedItem as ComboBoxItem)?.Tag as string;
            save.IsEnabled = Owns() && !saving && reviewed != null && staged != reviewed.HdrMode &&
                ManualGameHdrPreferencePolicy.ValidMode(staged);
        }
        modes.SelectionChanged += (_, _) => RefreshSave();
        save.Click += async (_, _) =>
        {
            string? requested = (modes.SelectedItem as ComboBoxItem)?.Tag as string;
            if (!Owns() || saving || reviewed == null || !ManualGameHdrPreferencePolicy.ValidMode(requested) ||
                requested == reviewed.HdrMode) return;
            var expected = reviewed;
            saving = true;
            modes.IsEnabled = false;
            RefreshSave();
            status.Text = T("Saving this game’s HDR check…", "Salvataggio della verifica HDR di questo gioco…");
            try
            {
                var response = await GamingOrchestratorClient.Current.SaveManualGameHdrPreferenceAsync(game.Id,
                    new(expected.Revision, expected.HdrMode, requested!), token);
                if (!Owns()) return;
                if (Matches(response) && response!.Revision == expected.Revision && response.HdrMode == requested)
                {
                    reviewed = response;
                    modes.IsEnabled = true;
                    status.Text = T("HDR check saved. Windows HDR was not changed.",
                        "Verifica HDR salvata. L’HDR di Windows non è stato modificato.");
                }
                else
                {
                    reviewed = null;
                    status.Text = T("Save not confirmed. Close and reopen the options before retrying.",
                        "Salvataggio non confermato. Chiudi e riapri le opzioni prima di riprovare.");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                saving = false;
                if (Owns()) RefreshSave();
            }
        };

        try
        {
            var response = await GamingOrchestratorClient.Current.ReadManualGameHdrPreferenceAsync(game.Id, token);
            if (!Owns()) return;
            if (!Matches(response))
            {
                status.Text = T("The saved HDR check is unavailable. No settings were changed.",
                    "La verifica HDR salvata non è disponibile. Nessuna impostazione è stata modificata.");
                return;
            }
            reviewed = response!;
            foreach (ComboBoxItem choice in modes.Items)
                if (choice.Tag is string tag && tag == reviewed.HdrMode) { modes.SelectedItem = choice; break; }
            modes.IsEnabled = true;
            status.Text = T("Saved preference loaded. Choose a different check to change it.",
                "Preferenza salvata caricata. Scegli una verifica diversa per modificarla.");
            RefreshSave();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
