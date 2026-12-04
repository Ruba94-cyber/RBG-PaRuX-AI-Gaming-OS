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

namespace PaRuX.Views;

public sealed partial class ManualGameLibraryView
{
    private const int MaxShownCardModReceipts = 20;
    private readonly GameModCardInventoryRequests _cardModRequests = new();
    private StackPanel? _cardModPanel;
    private Panel? _cardModContainer;

    private void WireCardModInventoryLifetime()
    {
        Unloaded += (_, _) => CancelCardModView();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) CancelCardModView();
        });
    }

    private void CancelCardModView()
    {
        CloseCardModInventory();
        _cardModRequests.CancelView();
    }

    private void CloseCardModInventory()
    {
        _cardModRequests.Close();
        var panel = _cardModPanel;
        var container = _cardModContainer;
        _cardModPanel = null;
        _cardModContainer = null;
        if (panel != null && container != null) container.Children.Remove(panel);
    }

    private void AddCardModInventoryAction(StackPanel card, ManualGameDto game)
    {
        if (!GameModCardInventoryPolicy.IsEligible(game)) return;
        var button = new Button
        {
            Content = T("PaRuX mods", "Mod PaRuX"),
            MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(button, "GameLibrary_CardMods_" + game.Id);
        AutomationProperties.SetName(button, T("View PaRuX ZIP mods for ", "Mostra le mod ZIP di PaRuX per ") + game.Name);
        button.Click += async (_, _) => await OpenCardModInventoryAsync(card, button, game);
        card.Children.Add(button);
    }

    private async Task OpenCardModInventoryAsync(StackPanel card, Button source, ManualGameDto game)
    {
        if (_busy || Visibility != Visibility.Visible || !source.IsLoaded || !GameModCardInventoryPolicy.IsEligible(game)) return;
        CloseCardModInventory();
        CancellationTokenSource request = _cardModRequests.Begin();

        var status = new TextBlock
        {
            Text = T("Checking PaRuX ZIP mod records…", "Verifica delle mod ZIP registrate in PaRuX…"),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(status, "GameLibrary_CardMods_Status");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var records = new StackPanel { Spacing = 4 };
        var close = new Button
        {
            Content = T("Close PaRuX mods", "Chiudi mod PaRuX"),
            MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(close, "GameLibrary_CardMods_Close");
        AutomationProperties.SetName(close, T("Close the PaRuX mod inventory", "Chiudi l'elenco delle mod PaRuX"));
        var detail = new StackPanel { Spacing = 6 };
        detail.Children.Add(status);
        detail.Children.Add(close);
        detail.Children.Add(records);
        close.Click += (_, _) =>
        {
            if (!ReferenceEquals(_cardModPanel, detail)) return;
            CloseCardModInventory();
            if (source.IsLoaded) source.Focus(FocusState.Programmatic);
        };

        _cardModPanel = detail;
        _cardModContainer = card;
        card.Children.Insert(card.Children.IndexOf(source) + 1, detail);

        try
        {
            var result = await GamingLibraryClient.Current.ObserveGameModsAsync(game.Id, request.Token);
            if (!_cardModRequests.IsCurrent(request) || !ReferenceEquals(_cardModPanel, detail) ||
                !source.IsLoaded || Visibility != Visibility.Visible) return;
            RenderCardModInventory(status, records, result);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { _cardModRequests.Complete(request); }
    }

    private void RenderCardModInventory(TextBlock status, StackPanel records, GameModCardRead read)
    {
        GameModCardState state = GameModCardInventoryPolicy.State(read);
        status.Text = state switch
        {
            GameModCardState.Empty => T("PaRuX found no tracked ZIP mods for this game. Other mods were not checked.",
                "PaRuX non ha trovato mod ZIP registrate per questo gioco. Le altre mod non sono state controllate."),
            GameModCardState.Ready => T("Tracked PaRuX ZIP mods only. This check does not confirm that the game loads them.",
                "Solo mod ZIP registrate in PaRuX. Il controllo non conferma che il gioco le carichi."),
            GameModCardState.Deferred => T("Checking mods is paused during Gaming. Close this panel and try again after playing.",
                "La verifica delle mod è sospesa durante il Gaming. Chiudi questo pannello e riprova dopo aver giocato."),
            GameModCardState.Offline => T("The local PaRuX Core could not be reached. No mod inventory was checked.",
                "Il Core locale di PaRuX non è raggiungibile. Non è stato controllato alcun elenco delle mod."),
            GameModCardState.Error => T("Could not read the PaRuX mod inventory. Close this panel and try again.",
                "Impossibile leggere l'elenco delle mod PaRuX. Chiudi questo pannello e riprova."),
            _ => T("The PaRuX ZIP inventory is unavailable or incomplete. This does not mean there are no mods.",
                "L'elenco delle mod ZIP PaRuX non è disponibile o è incompleto. Non significa che non ci siano mod.")
        };
        if (state is not (GameModCardState.Ready or GameModCardState.Unknown) ||
            read.Value is not { State: "available" or "unknown", Items.Count: > 0 and <= 200 } value)
            return;

        var verifiedRows = value.Items.Where(GameModCardInventoryPolicy.IsKnownReceipt).Take(MaxShownCardModReceipts).ToArray();
        foreach (var row in verifiedRows)
        {
            string installed = row.State switch
            {
                "installed" => T("Installed ZIP matches", "Lo ZIP installato corrisponde"),
                "backup-only" => T("Verified backup only (not installed)", "Solo backup verificato (non installato)"),
                "missing" => T("Recorded ZIP is missing", "Lo ZIP registrato è assente"),
                "changed" => T("Installed bytes have changed", "I dati installati sono cambiati"),
                _ => T("Installed ZIP not verified", "ZIP installato non verificato")
            };
            string archive = row.State == "backup-only" ? string.Empty : row.ArchiveState switch
            {
                "staged" => T(" · Verified backup", " · Backup verificato"),
                "pending" => T(" · Backup pending", " · Backup in sospeso"),
                "unverified" => T(" · Backup not verified", " · Backup non verificato"),
                _ => string.Empty
            };
            string dependencies = row.DependencyState switch
            {
                "none" => T(" · No direct prerequisites recorded", " · Nessun prerequisito diretto registrato"),
                "verified" => T(" · Recorded direct prerequisite ZIPs match", " · Gli ZIP dei prerequisiti diretti registrati corrispondono"),
                "not-satisfied" => T(" · Not all recorded direct prerequisite ZIPs match this game",
                    " · Non tutti gli ZIP dei prerequisiti diretti registrati corrispondono a questo gioco"),
                _ => T(" · Direct prerequisites not verified", " · Prerequisiti diretti non verificati")
            };
            string prerequisiteChain = GameModCardInventoryPolicy.PrerequisiteChain(row) switch
            {
                GameModCardPrerequisiteChain.None => T("Prerequisite chain: no prerequisites recorded.",
                    "Catena dei prerequisiti: nessun prerequisito registrato."),
                GameModCardPrerequisiteChain.Verified => T("Prerequisite chain: all recorded PaRuX ZIPs match this game.",
                    "Catena dei prerequisiti: tutti gli ZIP registrati in PaRuX corrispondono a questo gioco."),
                GameModCardPrerequisiteChain.Unavailable => T("Prerequisite chain: check unavailable.",
                    "Catena dei prerequisiti: verifica non disponibile."),
                _ => T("Prerequisite chain: not verified.", "Catena dei prerequisiti: non verificata.")
            };
            string shortReceipt = row.ReceiptId[..8];
            string displayDate = row.CreatedUtc != default && row.CreatedUtc.Kind == DateTimeKind.Utc
                ? " · " + row.CreatedUtc.ToLocalTime().ToString("g")
                : string.Empty;
            records.Children.Add(new TextBlock
            {
                Text = shortReceipt + displayDate + " · " + installed + archive + dependencies + "\n" + prerequisiteChain,
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (value.Items.Count > verifiedRows.Length)
            records.Children.Add(new TextBlock
            {
                Text = T("Some receipts are not shown here. Use the Installed mods panel for the full inventory.",
                    "Alcune registrazioni non sono mostrate qui. Apri il pannello Mod installate per l'elenco completo."),
                TextWrapping = TextWrapping.Wrap
            });
    }
}
