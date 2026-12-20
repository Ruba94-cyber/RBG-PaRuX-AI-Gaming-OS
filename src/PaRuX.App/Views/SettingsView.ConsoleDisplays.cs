using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

/// <summary>
/// Settings > Gaming & AI Sharing: user-defined roles and one explicit Console TV.
/// This does not switch displays, change HDR/VRR, create virtual displays, or
/// claim control over the output monitor of an independently launched game.
/// </summary>
public sealed partial class SettingsView
{
    private bool _syncingOwnedGameRouteSwitch;
    private bool _consoleTvSettingsInitialized;
    private int _consoleDisplayRefreshVersion;
    private int _consoleCurrentMonitorRevision;
    private int _consolePowerRefreshVersion;
    private int _gameBarStatusVersion;
    private readonly SemaphoreSlim _gameBarReadbackGate = new(1, 1);

    private void ConsoleRouteOwnedGamesSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        SettingsStore.Current.Data.RouteVerifiedWindowedGamesToTv =
            ConsoleRouteOwnedGamesSwitch.IsOn;
        SettingsStore.Current.Save();
    }

    private void ConsoleAutoReturnHomeSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        SettingsStore.Current.Data.AutoShowConsoleAfterVerifiedGameExit =
            ConsoleAutoReturnHomeSwitch.IsOn;
        SettingsStore.Current.Save();
    }
    private void ConsoleStartOnTvSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        var data = SettingsStore.Current.Data;
        var result = ConsoleStartupPreferenceCommit.TryApply(data,
            ConsoleStartupPreferenceCommit.Preference.TvPresentAtStartup, ConsoleStartOnTvSwitch.IsOn,
            SettingsStore.Current.TrySave);
        if (result != ConsoleStartupPreferenceCommit.Result.NotSaved) return;

        _syncingOwnedGameRouteSwitch = true;
        try { ConsoleStartOnTvSwitch.IsOn = data.ConsoleStartOnTvWhenPresent; }
        finally { _syncingOwnedGameRouteSwitch = false; }
        ConsoleDisplaysStatus.Text = TvT(
            "The TV startup preference could not be saved. The previous setting is still in effect.",
            "Impossibile salvare la preferenza di avvio con la TV collegata. Resta attiva l’impostazione precedente.");
    }

    private void ConsoleStartOnTvConnectionSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        var data = SettingsStore.Current.Data;
        bool before = data.ConsoleStartOnTvConnection;
        data.ConsoleStartOnTvConnection = ConsoleStartOnTvConnectionSwitch.IsOn;
        if (SettingsStore.Current.TrySave())
        {
            RenderTvConnectionReadiness();
            return;
        }
        data.ConsoleStartOnTvConnection = before;
        _syncingOwnedGameRouteSwitch = true;
        try { ConsoleStartOnTvConnectionSwitch.IsOn = before; }
        finally { _syncingOwnedGameRouteSwitch = false; }
        ConsoleDisplaysStatus.Text = TvT("The TV connection preference could not be saved.", "Impossibile salvare la preferenza di collegamento TV.");
    }

    private void ConsolePowerSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        var data = SettingsStore.Current.Data;
        var result = ConsolePowerPreferenceCommit.TrySetEnabled(data, ConsolePowerSwitch.IsOn, SettingsStore.Current.TrySave);
        RenderConsolePowerPreference();
        if (result == ConsolePowerPreferenceCommit.Result.NotSaved) ShowConsolePowerSaveFailure();
        // Only an explicitly saved disable reverts an already applied plan.
        if (result == ConsolePowerPreferenceCommit.Result.SavedDisable && !data.ConsolePowerProfileEnabled)
            _ = PlayniteClient.Current.RestorePowerProfileAsync();
    }

    private void GameBarBlockSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        var data = SettingsStore.Current.Data;
        data.BlockXboxGameBar = GameBarBlockSwitch.IsOn;
        // The explanation is shown right under this switch, so turning it on here is the owner's explicit consent.
        if (GameBarBlockSwitch.IsOn) data.GameBarBlockConsentAsked = true;
        SettingsStore.Current.Save();
        GameBarPermanentSwitch.IsEnabled = GameBarBlockSwitch.IsOn;
        // Turning it off puts the previous values back right away, including a permanent block.
        _ = RefreshGameBarReadbackAsync(restore: !GameBarBlockSwitch.IsOn);
    }

    private void GameBarPermanentSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        SettingsStore.Current.Data.GameBarBlockPermanent = GameBarPermanentSwitch.IsOn;
        SettingsStore.Current.Save();
        // Back to temporary: release a permanent block now (it is re-applied for the next Console session).
        _ = RefreshGameBarReadbackAsync(restore: !GameBarPermanentSwitch.IsOn);
    }

    private async Task RefreshGameBarReadbackAsync(bool restore = false)
    {
        int version = ++_gameBarStatusVersion;
        GameBarStatusText.Text = TvT("Checking the current Game Bar settings…", "Verifica delle impostazioni attuali della Game Bar…");
        var state = GameBarBlockReadback.Unavailable;
        await _gameBarReadbackGate.WaitAsync();
        try
        {
            // Serialize observation after existing explicit toggle-off
            // restores; a fresh GET must not race a previous restore.
            // Ordinary refresh never reapplies or restores the block.
            if (restore) await PlayniteClient.Current.RestoreGameBarAsync(includePermanent: true);
            if (version != _gameBarStatusVersion) return;
            var reply = await PlayniteClient.Current.GetGameBarAsync();
            if (reply.Succeeded) state = GameBarBlockReadbackPolicy.Read(reply.Value);
        }
        catch (Exception)
        {
            // Do not display a stored preference as verified Windows state.
        }
        finally { _gameBarReadbackGate.Release(); }
        if (version != _gameBarStatusVersion) return;
        GameBarStatusText.Text = state switch
        {
            GameBarBlockReadback.SettingsMatch => TvT(
                "All four Windows settings match the PaRuX block. The Guide button itself is not tested here.",
                "Le quattro impostazioni di Windows corrispondono al blocco PaRuX. Qui non viene provato il pulsante Guide."),
            GameBarBlockReadback.SettingsMismatch => TvT(
                "PaRuX has a restore point, but could not confirm all of the current settings.",
                "PaRuX ha un punto di ripristino, ma non ha potuto confermare tutte le impostazioni attuali."),
            GameBarBlockReadback.RestorePointUnreadable => TvT(
                "PaRuX could not read the restore point. The block is not verified.",
                "PaRuX non ha potuto leggere il punto di ripristino. Il blocco non è verificato."),
            GameBarBlockReadback.NoVerifiedBlock => TvT(
                "PaRuX has not verified an active block.", "PaRuX non ha verificato un blocco attivo."),
            _ => TvT("The current Game Bar settings could not be verified.", "Le impostazioni attuali della Game Bar non sono verificabili.")
        };
    }

    private void ConsolePowerPlanCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch) return;
        string? id = (ConsolePowerPlanCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var result = ConsolePowerPreferenceCommit.TrySetPlan(SettingsStore.Current.Data, id, SettingsStore.Current.TrySave);
        if (result != ConsolePowerPreferenceCommit.Result.NotSaved) return;
        RenderConsolePowerPreference();
        ShowConsolePowerSaveFailure();
    }

    private void RenderConsolePowerPreference()
    {
        var saved = SettingsStore.Current.Data;
        _syncingOwnedGameRouteSwitch = true;
        try
        {
            ConsolePowerSwitch.IsOn = saved.ConsolePowerProfileEnabled;
            ConsolePowerPlanCombo.IsEnabled = saved.ConsolePowerProfileEnabled;
            ConsolePowerPlanCombo.SelectedItem = ConsolePowerPlanCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, saved.ConsolePowerPlanId, StringComparison.OrdinalIgnoreCase));
        }
        finally { _syncingOwnedGameRouteSwitch = false; }
    }

    private void ShowConsolePowerSaveFailure() => ConsoleDisplaysStatus.Text = TvT(
        "The Console power preference could not be saved. The previous setting is still in effect.",
        "Impossibile salvare la preferenza di alimentazione della Console. Resta attiva l’impostazione precedente.");

    /// <summary>Fills the plan list from the Core (existing Windows plans only). The saved choice stays selected when it still exists.</summary>
    private async Task RefreshConsolePowerPlansAsync()
    {
        ConsolePowerSwitch.Header = TvT("Use a Windows power plan while Console is in use", "Usa un piano di alimentazione Windows mentre la Console è in uso");
        ConsolePowerPlanCombo.Header = TvT("Power plan to use", "Piano di alimentazione da usare");
        ConsolePowerExplanation.Text = TvT(
            "PaRuX only selects a plan that already exists in Windows and puts your previous plan back when Console ends or after a crash. If you change the plan yourself meanwhile, PaRuX leaves your choice alone.",
            "PaRuX seleziona solo un piano già presente in Windows e rimette il tuo piano precedente quando la Console termina o dopo un arresto anomalo. Se nel frattempo cambi tu il piano, PaRuX rispetta la tua scelta.");
        // The automatic "Console Home" return belonged to the native Console/TV shell (removed in gaming-removal step 3). The stored
        // value is kept untouched (rollback-safe); only the switch and its explanation are no longer shown.
        ConsoleAutoReturnHomeSwitch.Visibility = Visibility.Collapsed;
        ConsoleAutoReturnExplanation.Visibility = Visibility.Collapsed;
        int version = ++_consolePowerRefreshVersion;
        try
        {
            // Keep Settings input live while the Core list is pending. The
            // shared suppression flag is only for synchronous control updates.
            var reply = await PlayniteClient.Current.GetPowerProfileAsync();
            if (version != _consolePowerRefreshVersion || !reply.Succeeded
                || reply.Value.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            if (reply.Value.TryGetProperty("restorePointReadable", out var readable) &&
                readable.ValueKind == System.Text.Json.JsonValueKind.False)
                ConsolePowerExplanation.Text += "\n\n" + TvT(
                    "PaRuX could not read the previous power plan restore point. New plan changes are blocked until that restore point is reviewed.",
                    "PaRuX non ha potuto leggere il punto di ripristino del piano di alimentazione. Le nuove modifiche sono bloccate finché il punto di ripristino non viene verificato.");
            if (!reply.Value.TryGetProperty("available", out var plans) || plans.ValueKind != System.Text.Json.JsonValueKind.Array) return;
            var items = new List<ComboBoxItem>();
            foreach (var plan in plans.EnumerateArray())
            {
                if (plan.ValueKind != System.Text.Json.JsonValueKind.Object
                    || !plan.TryGetProperty("id", out var i) || i.ValueKind != System.Text.Json.JsonValueKind.String
                    || string.IsNullOrEmpty(i.GetString())) continue;
                string id = i.GetString()!;
                string? name = plan.TryGetProperty("name", out var n) &&
                    n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() : null;
                items.Add(new ComboBoxItem { Content = string.IsNullOrWhiteSpace(name) ? id : name, Tag = id });
            }

            string? saved = SettingsStore.Current.Data.ConsolePowerPlanId;
            _syncingOwnedGameRouteSwitch = true;
            try
            {
                ConsolePowerPlanCombo.Items.Clear();
                foreach (ComboBoxItem item in items)
                    ConsolePowerPlanCombo.Items.Add(item);
                ConsolePowerPlanCombo.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, saved, StringComparison.OrdinalIgnoreCase));
            }
            finally { _syncingOwnedGameRouteSwitch = false; }
        }
        catch (Exception ex) { Log.Write("Console power plan list failed: " + ex.GetType().Name); }
    }

    private bool _syncingStartupWithoutTv;

    private void ConsoleStartWithoutTvCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_consoleTvSettingsInitialized || _syncingOwnedGameRouteSwitch || _syncingStartupWithoutTv) return;
        ApplyStartupWithoutTvSelection(ConsoleStartWithoutTvCombo, ConsoleDisplaysStatus, reportSuccess: false);
    }

    private void ApplyStartupWithoutTvSelection(ComboBox source, TextBlock? status, bool reportSuccess)
    {
        if (_syncingStartupWithoutTv) return;
        var data = SettingsStore.Current.Data;
        string? chosen = (source.SelectedItem as ComboBoxItem)?.Tag as string;
        var result = ConsoleStartupPreferenceCommit.TryApplyWithoutTv(data, chosen, SettingsStore.Current.TrySave);
        if (result == ConsoleStartupPreferenceCommit.Result.Unchanged) return;

        // Both controls edit the same value. Mirror the committed choice or
        // roll both back after failure without dispatching another save.
        int index = data.StartupWithoutTv == ConsoleStartupPolicy.FallbackMinimized ? 1 : 0;
        _syncingStartupWithoutTv = true;
        try
        {
            if (ConsoleStartWithoutTvCombo is { } console) console.SelectedIndex = index;
            if (_logonWindow is { } logon) logon.SelectedIndex = index;
        }
        finally { _syncingStartupWithoutTv = false; }

        if (status is null) return;
        if (result == ConsoleStartupPreferenceCommit.Result.NotSaved)
            status.Text = TvT(
                "The desktop startup preference could not be saved. The previous setting is still in effect.",
                "Impossibile salvare la preferenza di avvio in modalità desktop. Resta attiva l’impostazione precedente.");
        else if (reportSuccess)
            status.Text = TvT("Saved.", "Salvato.");
    }

    private GamingDisplaySnapshotDto? _lastConsoleDisplaySnapshot;
    // A failed/partial refresh must not borrow the previous routable snapshot
    // when it describes the last Settings read.
    private GamingDisplaySnapshotDto? _tvConnectionReadinessSnapshot;

    private MainWindow? _consoleTvObservedWindow;
    private readonly AuditReviewVisit _tvBaselineVisit = new();

    private void SubscribeToTvConnectionObservation()
    {
        UnsubscribeFromTvConnectionObservation();
        _consoleTvObservedWindow = App.MainWin;
        if (_consoleTvObservedWindow is { } window)
            window.TvConnectionObservationChanged += RenderTvConnectionReadiness;
    }

    private void UnsubscribeFromTvConnectionObservation()
    {
        _tvBaselineVisit.Retire();
        if (_consoleTvObservedWindow is { } window)
            window.TvConnectionObservationChanged -= RenderTvConnectionReadiness;
        _consoleTvObservedWindow = null;
    }

    private void ConsoleTvConnectionRetry_Click(object sender, RoutedEventArgs e) =>
        _consoleTvObservedWindow?.RetryPlayniteTvConnectionObserver();

    private async void ConsoleTvCheckBaseline_Click(object sender, RoutedEventArgs e)
    {
        if (_consoleTvObservedWindow is not { } window || !window.CanCheckTvBaseline()) return;
        XamlRoot? VisibleRoot() => ReferenceEquals(_consoleTvObservedWindow, window)
            && !CorporateMode.IsActive && IsLoaded && Visibility == Visibility.Visible
            && _selectedSettingsCategory == "Gaming & AI Sharing" ? XamlRoot : null;

        if (_tvBaselineVisit.Begin(VisibleRoot()) is not { } visit) return;
        bool Owns() => _tvBaselineVisit.Owns(visit, VisibleRoot());
        try
        {
            bool? established = await window.CheckTvBaselineAsync(Owns, visit.Token);
            if (!Owns() || established is null) return;
            ConsoleTvConnectionReadinessText.Text = established.Value
                ? TvT("The first TV monitoring observation is established. This check did not open Playnite.",
                    "La prima osservazione del monitoraggio TV è disponibile. Questo controllo non ha aperto Playnite.")
                : TvT("The first TV monitoring observation could not be established. Check again when PaRuX can read the selected displays.",
                    "Impossibile iniziare il monitoraggio TV. Riprova quando PaRuX riesce a leggere gli schermi selezionati.");
        }
        finally
        {
            if (_tvBaselineVisit.Owns(visit, VisibleRoot())) _tvBaselineVisit.Retire();
        }
    }

    private void RenderTvConnectionReadiness()
    {
        var settings = SettingsStore.Current.Data;
        bool canRetry = _consoleTvObservedWindow?.CanRetryPlayniteTvConnectionObserver() == true;
        ConsoleTvConnectionRetry.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        bool canCheckBaseline = _consoleTvObservedWindow?.CanCheckTvBaseline() == true;
        bool checkingBaseline = _consoleTvObservedWindow?.IsCheckingTvBaseline == true;
        ConsoleTvCheckBaseline.Visibility = canCheckBaseline || checkingBaseline ? Visibility.Visible : Visibility.Collapsed;
        ConsoleTvCheckBaseline.IsEnabled = canCheckBaseline;
        if (checkingBaseline)
        {
            ConsoleTvConnectionReadinessText.Text = TvT("Checking the first TV monitoring observation…",
                "Verifica della prima osservazione del monitoraggio TV…");
            return;
        }
        if (canCheckBaseline)
        {
            ConsoleTvConnectionReadinessText.Text = TvT("TV monitoring is on, but no first observation has been confirmed. Check it before connecting the TV; the check will not open Playnite.",
                "Il monitoraggio TV è attivo, ma la prima osservazione non è confermata. Verificala prima di collegare la TV: il controllo non apre Playnite.");
            return;
        }
        if (canRetry)
        {
            ConsoleTvConnectionReadinessText.Text = TvT(
                "Windows TV connection monitoring stopped. Retry restarts monitoring for future connections only; it does not open Playnite.",
                "Il monitoraggio dei collegamenti TV in Windows si è interrotto. Riprova riattiva solo il monitoraggio dei nuovi collegamenti e non apre Playnite.");
            return;
        }
        ConsoleTvConnectionReadinessText.Text = ConsoleModeReadiness.DescribeTvConnectionPrerequisite(
            settings.ConsoleStartOnTvConnection, settings.ConsoleTvs, _tvConnectionReadinessSnapshot, TvT);
    }

    /// <summary>"Use the primary monitor as TV": the primary connected monitor is remembered and selected. Nothing in Windows changes.</summary>
    private async void ConsoleDisplaysUseCurrent_Click(object sender, RoutedEventArgs e)
    {
        int revision = ++_consoleCurrentMonitorRevision;
        GamingDisplaySnapshotDto? snapshot;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            snapshot = await GamingCoreTopologyProvider.Provider.ReadAsync(timeout.Token).WaitAsync(timeout.Token);
            if (timeout.IsCancellationRequested) snapshot = null;
        }
        catch (Exception)
        {
            snapshot = null;
        }
        if (revision != _consoleCurrentMonitorRevision) return;

        var data = SettingsStore.Current.Data;
        var selected = ConsoleTvRegistry.SelectObservedPrimary(data.ConsoleTvs, snapshot, DateTime.UtcNow);
        if (selected is null)
        {
            ConsoleDisplaysStatus.Text = TvT(
                "The primary display selection could not be confirmed. No TV choice was changed.",
                "Impossibile confermare la scelta dello schermo principale. Nessuna TV scelta è stata modificata.");
            return;
        }

        if (!TryCommitExplicitTvChoice(selected, snapshot)) return;
        _lastConsoleDisplaySnapshot = snapshot;
        _tvConnectionReadinessSnapshot = snapshot;
        RenderConsoleDisplays(snapshot);
    }

    /// <summary>Deselects every TV: Console then opens on the current screen again.</summary>
    private void ConsoleDisplaysClear_Click(object sender, RoutedEventArgs e)
    {
        _consoleCurrentMonitorRevision++;
        var settings = SettingsStore.Current;
        var selected = ConsoleTvRegistry.Sanitize(settings.Data.ConsoleTvs).Select(t => { t.Selected = false; return t; }).ToList();
        if (TryCommitExplicitTvChoice(selected, _lastConsoleDisplaySnapshot))
            RenderConsoleDisplays(_lastConsoleDisplaySnapshot);
    }

    private bool TryCommitExplicitTvChoice(List<ConsoleTvEntry> selected, GamingDisplaySnapshotDto? snapshot)
    {
        var settings = SettingsStore.Current;
        if (ConsoleTvSettingsSync.TryCommitOwnerSelection(settings.Data, selected, snapshot,
            DateTime.UtcNow, settings.TrySave)) return true;
        ConsoleDisplaysStatus.Text = TvT(
            "The TV choice could not be saved. The previous choice is unchanged.",
            "Impossibile salvare la scelta TV. La scelta precedente non è stata modificata.");
        return false;
    }

    private static bool TvSettingsItalian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
    private static string TvT(string en, string it) => TvSettingsItalian ? it : en;

    private async void ConsoleDisplaysRefresh_Click(object sender, RoutedEventArgs e) =>
        await RefreshConsoleDisplaysAsync();

    private async Task RefreshConsoleDisplaysAsync()
    {
        ConsoleDisplaysHeading.Text = TvT("Console / TV display routing", "Destinazione schermo Console / TV");
        ConsoleDisplaysIntro.Text = TvT(
            "Choose which monitors are TVs, among the ones connected now and the ones PaRuX has seen before (kept even when unplugged). You can choose several. Each monitor is recognised by its own identity, so a TV is found again on any port. Console always starts, with or without a TV; the TV list only decides where it opens and whether PaRuX starts in TV mode. PaRuX moves its own window only and never changes Windows display settings.",
            "Scegli quali monitor sono TV, tra quelli collegati adesso e quelli già visti da PaRuX (conservati anche se scollegati). Puoi sceglierne più di uno. Ogni monitor è riconosciuto dalla sua identità, quindi una TV viene ritrovata su qualsiasi porta. La Console parte sempre, con o senza TV; l'elenco TV decide solo dove si apre e se PaRuX parte in modalità TV. PaRuX sposta soltanto la propria finestra e non cambia mai le impostazioni schermo di Windows.");
        ConsoleDisplaysRefresh.Content = TvT("Detect connected displays", "Rileva schermi collegati");
        ConsoleDisplaysUseCurrent.Content = TvT("Use the primary monitor as TV", "Usa il monitor principale come TV");
        ConsoleDisplaysClear.Content = TvT("Clear TV choice", "Azzera la scelta TV");
        ConsoleRouteOwnedGamesSwitch.Header = TvT(
            "Prefer selected TV for directly launched windowed games (never force fullscreen or third-party launchers)",
            "Preferisci la TV scelta per i giochi in finestra avviati direttamente (mai forzare fullscreen o launcher esterni)");
        ConsoleAutoReturnHomeSwitch.Header = TvT(
            "Automatically show Console Home after a verified game exit (off by default)",
            "Mostra automaticamente la Home Console dopo la chiusura verificata del gioco (disattivo di base)");
        ConsoleStartOnTvSwitch.Header = TvT(
            "Start PaRuX directly in TV mode when a chosen TV is on",
            "Avvia PaRuX direttamente in modalità TV quando una TV scelta è accesa");
        ConsoleStartOnTvExplanation.Text = TvT(
            "When PaRuX starts with a selected TV connected, it can open Playnite Fullscreen. Playnite uses its own monitor and theme preferences. If Playnite is missing or skipped, PaRuX opens normally.",
            "Se all'avvio è collegata una TV selezionata, PaRuX può aprire Playnite a schermo intero. Playnite usa le proprie preferenze per monitor e tema. Se Playnite manca o è stato saltato, PaRuX si apre normalmente.");
        ConsoleStartWithoutTvCombo.Header = TvT("When PaRuX starts (also at sign-in) and no chosen TV is connected, the window", "Quando PaRuX parte (anche all'accesso) e nessuna TV scelta è collegata, la finestra");
        ConsoleAutoReturnExplanation.Text = TvT(
            "Only a verified directly launched process exit and completed AI recovery can trigger this. Manual Return, store handoffs and unknown child processes are ignored. Windows may deny foreground activation.",
            "Si attiva soltanto dopo la chiusura verificata di un processo avviato direttamente e il ripristino dell'AI. Il ritorno manuale, gli store e i processi secondari sconosciuti sono esclusi. Windows può impedire l'attivazione in primo piano.");
        _syncingOwnedGameRouteSwitch = true;
        try
        {
            ConsoleRouteOwnedGamesSwitch.IsOn =
                SettingsStore.Current.Data.RouteVerifiedWindowedGamesToTv;
            ConsoleAutoReturnHomeSwitch.IsOn =
                SettingsStore.Current.Data.AutoShowConsoleAfterVerifiedGameExit;
            ConsoleStartOnTvSwitch.IsOn = SettingsStore.Current.Data.ConsoleStartOnTvWhenPresent;
            ConsoleStartOnTvConnectionSwitch.IsOn = SettingsStore.Current.Data.ConsoleStartOnTvConnection;
            ConsolePowerSwitch.IsOn = SettingsStore.Current.Data.ConsolePowerProfileEnabled;
            ConsolePowerPlanCombo.IsEnabled = ConsolePowerSwitch.IsOn;
            var gb = SettingsStore.Current.Data;
            GameBarBlockSwitch.IsOn = gb.BlockXboxGameBar;
            GameBarPermanentSwitch.IsOn = gb.GameBarBlockPermanent;
            GameBarPermanentSwitch.IsEnabled = gb.BlockXboxGameBar;
            GameBarBlockSwitch.Header = TvT("Block the Xbox Game Bar", "Blocca la Xbox Game Bar");
            GameBarPermanentSwitch.Header = TvT("Keep the block after Console ends (permanent)", "Mantieni il blocco anche dopo la Console (permanente)");
            GameBarBlockExplanation.Text = TvT(
                "When enabled during Console or Playnite Fullscreen, PaRuX requests a per-user block for the controller Guide/Xbox button. It changes four Windows settings without administrator rights and restores previous values when Console ends, on exit or after recovery, unless you keep the block. It respects later changes you make yourself. It does not cover Win+G.",
                "Se attivo durante Console o Playnite a schermo intero, PaRuX richiede il blocco del pulsante Guide/Xbox per il tuo utente. Modifica quattro impostazioni di Windows senza permessi di amministratore e ripristina i valori alla fine di Console, alla chiusura o dopo il recupero, a meno che tu scelga di mantenere il blocco. Rispetta le tue modifiche successive. Non copre Win+G.");
            ConsoleStartWithoutTvCombo.SelectedIndex =
                string.Equals(SettingsStore.Current.Data.StartupWithoutTv, "minimized", StringComparison.Ordinal) ? 1 : 0;
        }
        finally { _syncingOwnedGameRouteSwitch = false; }
        _consoleTvSettingsInitialized = true;
        _ = RefreshGameBarReadbackAsync();
        _ = RefreshConsolePowerPlansAsync();
        _consoleCurrentMonitorRevision++;
        int version = ++_consoleDisplayRefreshVersion;
        ConsoleDisplaysRefresh.IsEnabled = false;
        ConsoleDisplaysUseCurrent.IsEnabled = false;
        _tvConnectionReadinessSnapshot = null;
        RenderTvConnectionReadiness();
        ConsoleDisplaysStatus.Text = TvT("Detecting connected screens…", "Rilevamento schermi collegati…");
        try
        {
            var reply = await GamingOrchestratorClient.Current.GetDisplayTopologyAsync();
            if (version != _consoleDisplayRefreshVersion) return;
            if (!reply.Succeeded || reply.Value is null || !reply.Value.Supported)
            {
                // The remembered monitors can still be reviewed (and forgotten) without the live list.
                _lastConsoleDisplaySnapshot = null;
                _tvConnectionReadinessSnapshot = null;
                RenderConsoleDisplays(null);
                ConsoleDisplaysStatus.Text = TvT(
                    "Displays are unavailable. Check the local Core. Saved TV choices were not changed.",
                    "Schermi non disponibili. Controlla il Core locale. Le scelte TV salvate non sono state modificate.");
                return;
            }

            GamingDisplaySnapshotDto snapshot = reply.Value;
            _tvConnectionReadinessSnapshot = snapshot;
            _lastConsoleDisplaySnapshot = snapshot;
            // Remember what is connected and bring the older single-target fields in line with the selected TVs.
            if (ConsoleTvSettingsSync.Apply(SettingsStore.Current.Data, snapshot, ConsoleTvSimulation.Mode.Off, DateTime.UtcNow, out _))
                SettingsStore.Current.Save();
            RenderConsoleDisplays(snapshot);
        }
        catch (Exception)
        {
            if (version == _consoleDisplayRefreshVersion)
            {
                _lastConsoleDisplaySnapshot = null;
                _tvConnectionReadinessSnapshot = null;
                ConsoleDisplaysStatus.Text = TvT(
                    "Unable to read Windows displays. The saved assignment is unchanged.",
                    "Impossibile leggere gli schermi Windows. L'assegnazione salvata resta invariata.");
            }
        }
        finally
        {
            if (version == _consoleDisplayRefreshVersion)
            {
                ConsoleDisplaysRefresh.IsEnabled = true;
                ConsoleDisplaysUseCurrent.IsEnabled = true;
                RenderTvConnectionReadiness();
            }
        }
    }

    private void RenderConsoleDisplays(GamingDisplaySnapshotDto? snapshot)
    {
        ConsoleDisplaysList.Children.Clear();
        var settings = SettingsStore.Current.Data;
        settings.ConsoleTvs = ConsoleTvRegistry.Sanitize(settings.ConsoleTvs);
        RenderTvConnectionReadiness();
        bool live = snapshot is { Supported: true };
        ConsoleTvSimulation.Mode simulation = ConsoleTvSimulation.FromEnvironment();
        var connectedTvs = ConsoleTvRegistry.ConnectedTvs(settings.ConsoleTvs, snapshot, ConsoleTvSimulation.Mode.Off);
        int selectedCount = settings.ConsoleTvs.Count(t => t.Selected);

        string state = selectedCount == 0
            ? TvT("No TV chosen. Console opens on the current screen and starts normally.",
                "Nessuna TV scelta. La Console si apre sullo schermo attuale e parte normalmente.")
            : snapshot is { InventoryIncomplete: true }
                ? TvT("The display list is incomplete. Connection status for the selected TVs is not confirmed.",
                    "L’elenco schermi è incompleto. Il collegamento delle TV selezionate non è confermato.")
            : live && connectedTvs.Count > 0
                ? TvT("Chosen TVs connected now: ", "TV scelte collegate adesso: ") +
                    string.Join(", ", connectedTvs.Select(ConsoleTvRegistry.DisplayName))
                : live
                    ? TvT("Chosen TVs are not connected. The TV start preference uses its fallback; Console started from Playnite or --playnite-console still starts.",
                        "Le TV scelte non sono collegate. L'avvio in modalità TV usa l'alternativa scelta; la Console avviata da Playnite o con --playnite-console parte comunque.")
                    : string.Empty;
        if (simulation != ConsoleTvSimulation.Mode.Off)
            state += " " + TvT("[Test mode: the current monitor is simulated as a TV.]", "[Modalità di test: il monitor attuale è simulato come TV.]");
        if (state.Length > 0) ConsoleDisplaysStatus.Text = state.Trim();

        // Connected monitors first (in Windows order), then the ones only remembered, most recently seen first.
        var connected = new List<(ConsoleTvEntry Entry, GamingDisplayModeDto? Display)>();
        var remembered = new List<(ConsoleTvEntry Entry, GamingDisplayModeDto? Display)>();
        var shownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (live)
            foreach (GamingDisplayModeDto display in snapshot!.Displays)
            {
                if (!ConsoleDisplaySelectionPolicy.ValidDisplayId(display.DisplayId)) continue;
                string id = ConsoleMonitorIdentity.IdOf(display);
                ConsoleTvEntry? entry = settings.ConsoleTvs.FirstOrDefault(t => string.Equals(t.StableId, id, StringComparison.OrdinalIgnoreCase));
                if (entry is null || !shownIds.Add(entry.StableId)) continue;
                connected.Add((entry, display));
            }
        foreach (ConsoleTvEntry entry in settings.ConsoleTvs.OrderByDescending(t => t.LastSeenUtc))
            if (shownIds.Add(entry.StableId)) remembered.Add((entry, null));

        int connectedIndex = 0, rememberedIndex = 0;
        foreach (var (entry, display) in connected.Concat(remembered))
        {
            // Index 0.. over connected monitors keeps the identifiers the display cards always had.
            string idPrefix = display is not null
                ? $"Settings_ConsoleDisplay_{connectedIndex++}"
                : $"Settings_ConsoleTvHistory_{rememberedIndex++}";
            string stableId = entry.StableId;

            var panel = new StackPanel { Spacing = 8, Padding = new Thickness(10) };
            string detail = display is not null
                ? TvT("Connected", "Collegato") + $" · {display.Width} × {display.Height}" +
                    (display.RefreshRateHz > 0 ? $" · {display.RefreshRateHz} Hz" : "") +
                    (display.Primary ? TvT(" · Primary", " · Principale") : "") +
                    " · " + (display.ColorMode switch
                    {
                        "hdr" => "HDR",
                        "wcg" => TvT("WCG (not HDR)", "WCG (non HDR)"),
                        "sdr" => "SDR",
                        "advanced-color-unknown" => TvT("Advanced Color, HDR unknown", "Colore avanzato, HDR non verificato"),
                        _ => TvT("HDR status unavailable", "Stato HDR non disponibile")
                    })
                : (snapshot is { Supported: true, InventoryIncomplete: false }
                    ? TvT("Not connected · last seen ", "Non collegato · visto l'ultima volta il ")
                    : TvT("Connection not confirmed · last seen ", "Collegamento non confermato · visto l’ultima volta il ")) +
                    entry.LastSeenUtc.ToLocalTime().ToString("d", CultureInfo.CurrentUICulture);
            panel.Children.Add(new TextBlock { Text = entry.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = detail + (string.IsNullOrEmpty(entry.MonitorCode) ? "" : " · " + entry.MonitorCode), TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
            if (display is not null && snapshot is { InventoryIncomplete: false } &&
                simulation == ConsoleTvSimulation.Mode.Off &&
                snapshot.Displays.Count(d => string.Equals(d.DisplayId, display.DisplayId, StringComparison.OrdinalIgnoreCase)) == 1 &&
                System.Text.RegularExpressions.Regex.IsMatch(display.DisplayId,
                    @"\A\\\.\DISPLAY[1-9][0-9]{0,2}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = TvT("Current Windows display alias: ", "Alias Windows attuale dello schermo: ") + display.DisplayId,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.85
                });
            }


            var roleBox = new ComboBox
            {
                Header = TvT("Display type", "Tipo di schermo"),
                MinWidth = 200,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(roleBox, idPrefix + "_Role");
            roleBox.Items.Add(new ComboBoxItem { Content = TvT("PC monitor", "Monitor PC"), Tag = ConsoleDisplaySelectionPolicy.MonitorRole });
            roleBox.Items.Add(new ComboBoxItem { Content = "TV", Tag = ConsoleDisplaySelectionPolicy.TvRole });
            roleBox.SelectedIndex = entry.Selected ? 1 : 0;
            bool updatingRole = false;
            bool OwnsCard() => panel.IsLoaded && panel.Parent is Border currentCard
                && ConsoleDisplaysList.Children.Contains(currentCard);
            roleBox.SelectionChanged += (_, _) =>
            {
                if (updatingRole || !OwnsCard()
                    || (roleBox.SelectedItem as ComboBoxItem)?.Tag is not string chosen
                    || !ConsoleDisplaySelectionPolicy.ValidRole(chosen)) return;
                bool wantTv = chosen == ConsoleDisplaySelectionPolicy.TvRole;
                var data = SettingsStore.Current.Data;
                var current = data.ConsoleTvs.FirstOrDefault(t => string.Equals(t.StableId, stableId, StringComparison.OrdinalIgnoreCase));
                if (current is null || current.Selected == wantTv) return;
                int revision = ++_consoleCurrentMonitorRevision;
                var proposed = ConsoleTvRegistry.SetSelected(data.ConsoleTvs, stableId, wantTv);
                if (!TryCommitExplicitTvChoice(proposed, snapshot))
                {
                    if (!OwnsCard()) return;
                    updatingRole = true;
                    try { roleBox.SelectedIndex = current.Selected ? 1 : 0; }
                    finally { updatingRole = false; }
                    return;
                }
                // Save before yielding. Only redraw is deferred to avoid removing
                // the ComboBox during its own SelectionChanged notification.
                _dispatcher.TryEnqueue(() =>
                {
                    if (revision == _consoleCurrentMonitorRevision && OwnsCard())
                        RenderConsoleDisplays(snapshot);
                });
            };
            panel.Children.Add(roleBox);

            var forget = new Button { Content = TvT("Forget this monitor", "Dimentica questo monitor"), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(forget, idPrefix + "_Forget");
            forget.Click += (_, _) =>
            {
                if (!OwnsCard()) return;
                var data = SettingsStore.Current.Data;
                if (!data.ConsoleTvs.Any(t => string.Equals(t.StableId, stableId, StringComparison.OrdinalIgnoreCase))) return;
                _consoleCurrentMonitorRevision++;
                var proposed = ConsoleTvRegistry.Forget(data.ConsoleTvs, stableId);
                if (TryCommitExplicitTvChoice(proposed, snapshot) && OwnsCard())
                    RenderConsoleDisplays(snapshot);
            };
            panel.Children.Add(forget);

            // Reuse the existing theme's subtle surface; no custom brush keys or light/dark-specific inline colors are required.
            var card = new Border { Child = panel, CornerRadius = new CornerRadius(10) };
            if (Application.Current.Resources.TryGetValue("PaRuXSurfaceSubtleBrush", out object? brush) &&
                brush is Microsoft.UI.Xaml.Media.Brush surface)
                card.Background = surface;
            ConsoleDisplaysList.Children.Add(card);
        }
    }
}
