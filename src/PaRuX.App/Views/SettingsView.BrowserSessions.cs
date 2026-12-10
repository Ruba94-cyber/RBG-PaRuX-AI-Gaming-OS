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
            foreach (var row in offer.Rows)
            {
                string label = T("Signed in: ", "Accesso: ") + FormatBrowserSessionTime(row.IssuedUtc) + "\n"
                    + T("Last active: ", "Ultima attività: ") + FormatBrowserSessionTime(row.LastSeenUtc);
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

            picker.SelectionChanged += (_, _) => modal.IsPrimaryButtonEnabled =
                IsCurrent() && picker.SelectedItem is ListViewItem item && choices.ContainsKey(item);
            modal.PrimaryButtonClick += (_, args) =>
            {
                if (!IsCurrent() || !ReferenceEquals(modal.XamlRoot, root)
                    || picker.SelectedItem is not ListViewItem selected || !choices.TryGetValue(selected, out var row))
                {
                    args.Cancel = true;
                    return;
                }
                confirmed = row;
            };

            if (await modal.ShowAsync() != ContentDialogResult.Primary || !IsCurrent()
                || confirmed is null || picker.SelectedItem is not ListViewItem selectedItem
                || !choices.TryGetValue(selectedItem, out var currentRow) || !ReferenceEquals(confirmed, currentRow)) return;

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
