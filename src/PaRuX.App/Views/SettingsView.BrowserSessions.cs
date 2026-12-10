using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class SettingsView
{
    private CancellationTokenSource? _browserSessionDialogLifetime;

    private async void ManageWebSessions_Click(object sender, RoutedEventArgs e)
    {
        if (_browserSessionDialogLifetime is not null || sender is not Button anchor
            || !ReferenceEquals(anchor, ManageWebSessionsButton) || XamlRoot is not XamlRoot root
            || !IsLoaded || !anchor.IsLoaded || !ReferenceEquals(anchor.XamlRoot, root)
            || BrowserAccessSection.Visibility != Visibility.Visible) return;

        using var lifetime = new CancellationTokenSource();
        _browserSessionDialogLifetime = lifetime;
        ContentDialog? dialog = null;

        bool IsCurrent() => ReferenceEquals(_browserSessionDialogLifetime, lifetime) && !lifetime.IsCancellationRequested
            && IsLoaded && anchor.IsLoaded && ReferenceEquals(XamlRoot, root) && ReferenceEquals(anchor.XamlRoot, root)
            && BrowserAccessSection.Visibility == Visibility.Visible;

        void Invalidate()
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            WebSessionManagementStatusText.Visibility = Visibility.Collapsed;
            if (dialog?.IsLoaded == true)
            {
                try { dialog.Hide(); }
                catch (InvalidOperationException) { } // The modal may be closing already.
                catch (System.Runtime.InteropServices.COMException) { } // Keep the invalidation sticky after XAML teardown.
            }
        }

        void OnUnloaded(object s, RoutedEventArgs args) => Invalidate();
        Unloaded += OnUnloaded;
        anchor.Unloaded += OnUnloaded;
        long callback = BrowserAccessSection.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (BrowserAccessSection.Visibility != Visibility.Visible) Invalidate();
        });

        void ShowStatus(string message)
        {
            if (!IsCurrent()) return;
            WebSessionManagementStatusText.Text = message;
            WebSessionManagementStatusText.Visibility = Visibility.Visible;
        }

        try
        {
            ShowStatus(T("Checking signed-in browsers…", "Controllo dei browser connessi…"));
            var service = RemoteAccessClient.Current;
            var offer = await service.ReadBrowserSessionsAsync(lifetime.Token);
            if (!IsCurrent()) return;
            if (offer is null)
            {
                ShowStatus(T("The list of signed-in browsers is unavailable.",
                    "L’elenco dei browser connessi non è disponibile."));
                return;
            }

            if (offer.Rows.Count == 0)
            {
                ShowStatus(T("No browsers are signed in.", "Nessun browser connesso."));
                return;
            }

            WebSessionManagementStatusText.Visibility = Visibility.Collapsed;
            var picker = new ListView { MaxHeight = 250, SelectionMode = ListViewSelectionMode.Single };
            AutomationProperties.SetName(picker, T("Signed-in browser sessions", "Sessioni dei browser connessi"));
            var choices = new Dictionary<ListViewItem, RemoteAccessClient.BrowserSessionRow>();
            string RoleLabel(string role) => role switch
            {
                "operator" => T("Operator", "Operatore"),
                "viewer" => T("Viewer", "Sola lettura"),
                "blocked" => T("Blocked", "Bloccata"),
                _ => string.Empty
            };

            foreach (var row in offer.Rows)
            {
                string label = T("Signed in: ", "Accesso: ") + FormatBrowserSessionTime(row.IssuedUtc) + "\n"
                    + T("Last active: ", "Ultima attività: ") + FormatBrowserSessionTime(row.LastSeenUtc);
                if (row.EffectiveRole is string effectiveRole)
                    label += "\n" + T("Corporate role: ", "Ruolo Corporate: ") + RoleLabel(effectiveRole);
                var item = new ListViewItem { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
                AutomationProperties.SetName(item, label);
                choices.Add(item, row);
                picker.Items.Add(item);
            }

            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(new TextBlock
            {
                Text = T("Select one browser session by its sign-in and last active times. Signing out blocks future requests from that session. Work already started can finish, and anyone with the passphrase can sign in again.",
                    "Seleziona una sessione in base agli orari di accesso e ultima attività. La disconnessione blocca le richieste future di quella sessione. Le attività già avviate possono terminare e chi ha la passphrase può accedere di nuovo."),
                TextWrapping = TextWrapping.Wrap
            });
            body.Children.Add(picker);
            var actionPicker = new ComboBox
            {
                Header = T("Action for selected browser", "Azione per il browser selezionato"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed
            };
            body.Children.Add(actionPicker);
            var restrictionHelp = new TextBlock
            {
                Text = T("Completed work is not undone. Future requests will use the lower role; PaRuX asks ongoing work to stop when possible.",
                    "Le modifiche già completate restano. Le richieste future usano il ruolo più restrittivo; PaRuX chiede di fermare le attività in corso quando possibile."),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            body.Children.Add(restrictionHelp);
            var modal = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Signed-in browsers", "Browser connessi"),
                Content = body,
                PrimaryButtonText = T("Sign out selected browser", "Disconnetti il browser selezionato"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            dialog = modal;
            RemoteAccessClient.BrowserSessionRow? confirmed = null;
            string? confirmedTarget = null;
            bool updatingActions = false;

            RemoteAccessClient.BrowserSessionRow? SelectedRow() =>
                picker.SelectedItem is ListViewItem selected && choices.TryGetValue(selected, out var row) ? row : null;

            string? SelectedTarget(RemoteAccessClient.BrowserSessionRow row)
            {
                if (actionPicker.SelectedItem is not ComboBoxItem { Tag: string target }) return null;
                return target.Length == 0 || row.CanRestrictTo(target) ? target : null;
            }

            void UpdatePrimaryButton()
            {
                if (updatingActions) return;
                var row = SelectedRow();
                string? target = row is null ? null : SelectedTarget(row);
                modal.IsPrimaryButtonEnabled = IsCurrent() && target is not null;
                restrictionHelp.Visibility = target is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
                modal.PrimaryButtonText = target is { Length: > 0 }
                    ? T("Confirm restriction", "Conferma la restrizione")
                    : T("Sign out selected browser", "Disconnetti il browser selezionato");
            }

            picker.SelectionChanged += (_, _) =>
            {
                updatingActions = true;
                actionPicker.Items.Clear();
                var row = SelectedRow();
                if (row is not null)
                {
                    actionPicker.Items.Add(new ComboBoxItem { Content = T("Sign out", "Disconnetti"), Tag = string.Empty });
                    foreach (string target in new[] { "viewer", "blocked" })
                    {
                        if (row.CanRestrictTo(target))
                            actionPicker.Items.Add(new ComboBoxItem
                            {
                                Content = T("Restrict to ", "Limita a: ") + RoleLabel(target),
                                Tag = target
                            });
                    }
                    actionPicker.SelectedIndex = 0;
                }
                actionPicker.Visibility = actionPicker.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                updatingActions = false;
                UpdatePrimaryButton();
            };
            actionPicker.SelectionChanged += (_, _) => UpdatePrimaryButton();
            modal.PrimaryButtonClick += (_, args) =>
            {
                var row = SelectedRow();
                string? target = row is null ? null : SelectedTarget(row);
                if (!IsCurrent() || !ReferenceEquals(modal.XamlRoot, root) || row is null || target is null)
                {
                    args.Cancel = true;
                    return;
                }
                confirmed = row;
                confirmedTarget = target;
            };

            if (await modal.ShowAsync() != ContentDialogResult.Primary || !IsCurrent()
                || confirmed is null || confirmedTarget is null || SelectedRow() is not { } currentRow
                || !ReferenceEquals(confirmed, currentRow) || SelectedTarget(currentRow) != confirmedTarget) return;

            if (confirmedTarget.Length == 0)
            {
                ShowStatus(T("Signing out the selected browser…", "Disconnessione del browser selezionato…"));
                var outcome = await service.SignOutBrowserSessionAsync(offer, confirmed, lifetime.Token);
                if (!IsCurrent()) return;
                ShowStatus(outcome switch
                {
                    RemoteAccessClient.BrowserSessionSignOutOutcome.SignedOut => T(
                        "The selected browser was signed out.", "Il browser selezionato è stato disconnesso."),
                    RemoteAccessClient.BrowserSessionSignOutOutcome.Stale => T(
                        "That session is no longer available. Open the list again to refresh it.",
                        "La sessione non è più disponibile. Riapri l’elenco per aggiornarlo."),
                    _ => T("Sign-out could not be confirmed. Open the list again to check.",
                        "Impossibile confermare la disconnessione. Riapri l’elenco per verificare.")
                });
            }
            else
            {
                ShowStatus(T("Restricting the selected browser session…", "Restrizione della sessione selezionata…"));
                var outcome = await service.RestrictBrowserSessionAsync(offer, confirmed, confirmedTarget, lifetime.Token);
                if (!IsCurrent()) return;
                ShowStatus(outcome switch
                {
                    RemoteAccessClient.BrowserSessionRestrictionOutcome.Restricted => T(
                        "Future requests from this session are restricted. Cancellation of work already running is best effort.",
                        "Le richieste future di questa sessione sono limitate. Le attività già in corso potrebbero non fermarsi."),
                    RemoteAccessClient.BrowserSessionRestrictionOutcome.Stale => T(
                        "The session or its role could not be revalidated. Open the list again before confirming.",
                        "Impossibile verificare di nuovo la sessione o il ruolo. Riapri l’elenco prima di confermare."),
                    _ => T("The restriction could not be confirmed. Open the list again to check.",
                        "Impossibile confermare la restrizione. Riapri l’elenco per verificare.")
                });
            }
            await RefreshWebAccessAsync(offer, IsCurrent, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            ShowStatus(T("Browser session management is unavailable.", "La gestione delle sessioni del browser non è disponibile."));
        }
        finally
        {
            Unloaded -= OnUnloaded;
            anchor.Unloaded -= OnUnloaded;
            BrowserAccessSection.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, callback);
            if (ReferenceEquals(_browserSessionDialogLifetime, lifetime)) _browserSessionDialogLifetime = null;
        }
    }

    private static string FormatBrowserSessionTime(DateTime time) =>
        time.ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture);
}
