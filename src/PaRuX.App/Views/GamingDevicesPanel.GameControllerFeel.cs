using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;
using Microsoft.UI.Xaml.Automation.Peers;

namespace PaRuX.Views;

internal sealed partial class GamingDevicesPanel
{
    private CancellationTokenSource? _gameFeelVisit;
    private ContentDialog? _gameFeelDialog;
    private bool _gameFeelChoicesCurrent;
    private readonly TextBlock _gameFeelStatus = new() { TextWrapping = TextWrapping.Wrap };

    private void AddGameFeelControls(StackPanel panel)
    {
        _gameChoice.SelectionChanged += (_, _) => RetireGameFeelReview();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) RetireGameFeelReview();
        });
        var open = MakeButton(T("Load controller feel for the selected game", "Carica risposta del controller per il gioco scelto"),
            "GameDevices_GameFeel_Load", OpenGameFeelAsync);
        panel.Children.Add(open);
        AutomationProperties.SetAutomationId(_gameFeelStatus, "GameDevices_GameFeel_Status");
        AutomationProperties.SetLiveSetting(_gameFeelStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(_gameFeelStatus);
    }

    private void RetireGameFeelReview()
    {
        var previous = _gameFeelVisit;
        _gameFeelVisit = null;
        try { previous?.Cancel(); }
        catch (AggregateException) { }
        var dialog = _gameFeelDialog;
        _gameFeelDialog = null;
        try { dialog?.Hide(); }
        catch (InvalidOperationException) { }
        _gameFeelStatus.Text = string.Empty;
    }

    private bool IsGameFeelEditorVisible()
    {
        if (!IsLoaded || XamlRoot is null) return false;
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    private async Task OpenGameFeelAsync()
    {
        if (!_gameFeelChoicesCurrent || !IsGameFeelEditorVisible() || XamlRoot is not { } xaml
            || _gameChoice.SelectedItem is not ComboBoxItem { Tag: string gameId, Content: string label } selection
            || !ManualGameHdrPreferencePolicy.ValidManualGameKey(gameId)
            || PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
        {
            _gameFeelStatus.Text = T("Refresh the saved games, select a native game, and make sure Core is running.",
                "Aggiorna i giochi salvati, scegli un gioco nativo e verifica che il Core sia in esecuzione.");
            return;
        }

        RetireGameFeelReview();
        using var visit = new CancellationTokenSource();
        _gameFeelVisit = visit;
        CancellationToken ct = visit.Token;
        bool Owns() => ReferenceEquals(_gameFeelVisit, visit) && !ct.IsCancellationRequested
            && _gameFeelChoicesCurrent && IsGameFeelEditorVisible()
            && ReferenceEquals(XamlRoot, xaml) && ReferenceEquals(_gameChoice.SelectedItem, selection);
        bool Current() => Owns() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && Owns();
        string unconfirmed = T("The exact game profile could not be confirmed. Reload it before trying again.",
            "Impossibile confermare il profilo esatto del gioco. Ricaricalo prima di riprovare.");

        try
        {
            var review = await ReadGameFeelAtPeerAsync(peer, gameId, null, ct);
            if (!Current()) return;
            if (!review.IsDisplayable(gameId) || review.GameName != label)
            {
                _gameFeelStatus.Text = unconfirmed;
                return;
            }

            // These are a new override's starting values, not the global settings.
            var shown = review.Override ?? new GamingControllerProfile();
            var left = FeelNumber(T("Left stick deadzone", "Deadzone levetta sinistra"), shown.LeftDeadzone,
                GamingControllerProfile.MaxDeadzone, "GameDevices_GameFeel_Left");
            var right = FeelNumber(T("Right stick deadzone", "Deadzone levetta destra"), shown.RightDeadzone,
                GamingControllerProfile.MaxDeadzone, "GameDevices_GameFeel_Right");
            var trigger = FeelNumber(T("Trigger threshold", "Soglia grilletti"), shown.TriggerThreshold, 254, "GameDevices_GameFeel_Trigger");
            var invertLeft = new CheckBox { Content = T("Invert left stick Y", "Inverti Y levetta sinistra"), IsChecked = shown.InvertLeftY };
            var invertRight = new CheckBox { Content = T("Invert right stick Y", "Inverti Y levetta destra"), IsChecked = shown.InvertRightY };
            bool? simpleSwap = GameControllerFeelDelta.ReadSimpleSwap(shown);
            var swap = new CheckBox
            {
                Content = simpleSwap.HasValue ? T("Swap A and B", "Scambia A e B")
                    : T("Custom A/B assignments preserved", "Assegnazioni A/B personalizzate mantenute"),
                IsEnabled = simpleSwap.HasValue,
                IsChecked = simpleSwap
            };
            AutomationProperties.SetAutomationId(swap, "GameDevices_GameFeel_SwapAB");
            var fields = new StackPanel { Spacing = 6 };
            fields.Children.Add(new TextBlock
            {
                Text = review.Override is null
                    ? T("No override is saved. The values shown are starting values for a new override, not the global profile.",
                        "Nessun profilo specifico salvato. I valori mostrati sono quelli iniziali per un nuovo profilo, non quelli del profilo globale.")
                    : T("This is the saved override. Other button assignments will be preserved.",
                        "Questo è il profilo specifico salvato. Le altre assegnazioni dei pulsanti saranno mantenute."),
                TextWrapping = TextWrapping.Wrap
            });
            fields.Children.Add(new TextBlock
            {
                Text = T("Saving does not start forwarding or change the current session.",
                    "Salvare non avvia l’inoltro e non modifica la sessione attuale."),
                TextWrapping = TextWrapping.Wrap
            });
            foreach (var field in new Control[] { left, right, trigger, invertLeft, invertRight, swap }) fields.Children.Add(field);

            var editor = new ContentDialog
            {
                XamlRoot = xaml, Title = review.GameName,
                Content = new ScrollViewer { Content = fields },
                PrimaryButtonText = T("Save override", "Salva profilo specifico"),
                SecondaryButtonText = review.Override is null ? string.Empty : T("Remove override…", "Rimuovi profilo specifico…"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            _gameFeelDialog = editor;
            var decision = await editor.ShowAsync();
            if (!Current()) return;
            _gameFeelDialog = null;

            ReviewedGameControllerFeelEdit edit;
            GamingControllerProfile? expected;
            if (decision == ContentDialogResult.Primary)
            {
                if (!TryFeelValue(left, out int l) || !TryFeelValue(right, out int r) || !TryFeelValue(trigger, out int t))
                {
                    _gameFeelStatus.Text = T("Enter a whole number in each allowed range. Nothing was saved.",
                        "Inserisci un numero intero in ogni intervallo consentito. Nessun dato salvato.");
                    return;
                }
                var delta = new GameControllerFeelDelta(l, r, t, invertLeft.IsChecked == true,
                    invertRight.IsChecked == true, simpleSwap.HasValue ? swap.IsChecked : null);
                expected = delta.ApplyTo(review.Override);
                if (expected is null) { _gameFeelStatus.Text = unconfirmed; return; }
                edit = new(review.Review, ReviewedGameControllerFeelEdit.Save, delta);
            }
            else if (decision == ContentDialogResult.Secondary && review.Override is not null)
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = xaml, Title = T("Remove this game’s override?", "Rimuovere il profilo specifico di questo gioco?"),
                    Content = T("Future sessions will use the existing inherited behavior. The active controller is not changed.",
                        "Le prossime sessioni useranno il comportamento ereditato. Il controller attivo non verrà modificato."),
                    PrimaryButtonText = T("Remove override", "Rimuovi profilo specifico"),
                    CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
                };
                _gameFeelDialog = confirm;
                if (await confirm.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                _gameFeelDialog = null;
                expected = null;
                edit = new(review.Review, ReviewedGameControllerFeelEdit.Remove, null);
            }
            else return;

            if (!Current()) return;
            var result = await ReadGameFeelAtPeerAsync(peer, gameId, edit, ct);
            if (!Current()) return;
            _gameFeelStatus.Text = result.IsDisplayable(gameId) && result.GameName == review.GameName
                && result.Review == review.Review && GameControllerFeelDelta.Same(expected, result.Override)
                ? (expected is null ? T("Override removed. Future sessions use inherited behavior.",
                    "Profilo specifico rimosso. Le prossime sessioni usano il comportamento ereditato.")
                    : T("Override saved for future sessions.", "Profilo specifico salvato per le prossime sessioni."))
                : unconfirmed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Owns()) _gameFeelStatus.Text = unconfirmed;
        }
        finally
        {
            if (ReferenceEquals(_gameFeelVisit, visit)) { _gameFeelVisit = null; _gameFeelDialog = null; }
        }
    }

    private static NumberBox FeelNumber(string label, int value, int maximum, string automationId)
    {
        var box = new NumberBox { Header = label, Value = value, Minimum = 0, Maximum = maximum };
        AutomationProperties.SetAutomationId(box, automationId);
        return box;
    }

    private static bool TryFeelValue(NumberBox box, out int value)
    {
        value = 0;
        double input = box.Value;
        if (!double.IsFinite(input) || input < box.Minimum || input > box.Maximum || input != Math.Truncate(input)) return false;
        value = (int)input;
        return true;
    }

    private static async Task<ReviewedGameControllerFeel> ReadGameFeelAtPeerAsync(WorkflowQueueIdentity peer,
        string id, ReviewedGameControllerFeelEdit? edit, CancellationToken ct)
    {
        if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
            throw new LocalAiException("The selected game feel Core is no longer available.");
        var response = await MediaCheckpointsClient.SendReviewedAsync<ReviewedGameControllerFeel>(
            peer, ReviewedGameControllerFeel.PathFor(id), edit, ct, method: edit is null ? HttpMethod.Get : HttpMethod.Patch,
            maximumResponseBytes: 4096, timeout: TimeSpan.FromSeconds(8), readResponse: (http, token) =>
            {
                if (http.StatusCode != HttpStatusCode.OK || http.Headers.CacheControl?.NoStore != true
                    || http.Headers.NonValidated.Contains("Content-Range") || http.Content.Headers.ContentEncoding.Count != 0)
                    throw new LocalAiException("The selected game feel response is unconfirmed.");
                return ReviewedAuditHttpBody.ReadAsync<ReviewedGameControllerFeel>(http, 4096, token);
            });
        if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
            throw new LocalAiException("The selected game feel Core changed.");
        return response;
    }
}
