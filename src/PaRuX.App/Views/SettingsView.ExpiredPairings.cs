using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class SettingsView
{
    private CancellationTokenSource? _expiredPairingReview;

    private Button BuildExpiredPairingReviewButton(StackPanel section)
    {
        var review = new Button { Content = T("Review expired pairings", "Rivedi gli abbinamenti scaduti") };
        AutomationProperties.SetAutomationId(review, "Settings_Roles_ReviewExpiredPairings");
        review.Click += async (_, _) => await ShowExpiredPairingReviewAsync(section, review);
        return review;
    }

    private async Task ShowExpiredPairingReviewAsync(StackPanel section, Button anchor)
    {
        if (_expiredPairingReview is not null || !anchor.IsLoaded ||
            section.Visibility != Visibility.Visible || XamlRoot is not XamlRoot root || _rolesStatus is not TextBlock status) return;
        using var lifetime = new CancellationTokenSource();
        _expiredPairingReview = lifetime;
        long revision = Interlocked.Read(ref _rolesViewRevision);
        ContentDialog? dialog = null;
        bool IsCurrent() => !lifetime.IsCancellationRequested && anchor.IsLoaded && IsLoaded
            && ReferenceEquals(XamlRoot, root) && ReferenceEquals(anchor.XamlRoot, root)
            && section.Visibility == Visibility.Visible && revision == Interlocked.Read(ref _rolesViewRevision);
        void Invalidate()
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            if (dialog?.IsLoaded != true) return;
            try { dialog.Hide(); }
            catch (InvalidOperationException) { }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        void OnUnloaded(object sender, RoutedEventArgs args) => Invalidate();
        anchor.Unloaded += OnUnloaded;
        long visibility = section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (section.Visibility != Visibility.Visible) Invalidate();
        });

        try
        {
            var offer = await RemoteAccessClient.Current.ReadExpiredPairingsAsync(lifetime.Token);
            if (!IsCurrent()) return;
            if (offer is null || offer.Rows.Count == 0)
            {
                status.Text = offer is null
                    ? T("Expired pairings could not be verified.", "Impossibile verificare gli abbinamenti scaduti.")
                    : T("No expired pairings in the saved registry.", "Nessun abbinamento scaduto nel registro salvato.");
                return;
            }

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = T("Remove one expired pairing from this PC. Saved access rules are not changed. The phone must pair again to request access.",
                    "Rimuovi un abbinamento scaduto da questo PC. Le regole di accesso salvate non cambiano. Il telefono dovrà abbinarsi di nuovo per richiedere l’accesso."),
                TextWrapping = TextWrapping.Wrap
            });
            var picker = new ComboBox { Header = T("Expired pairing", "Abbinamento scaduto") };
            AutomationProperties.SetAutomationId(picker, "Settings_Roles_ExpiredPairingPicker");
            foreach (CorporateExpiredPairing row in offer.Rows)
                picker.Items.Add(new ComboBoxItem { Content = $"{row.Name} · {row.CreatedUtc:u} · {row.Id}", Tag = row });
            content.Children.Add(picker);
            var confirmation = new ContentDialog
            {
                XamlRoot = root, Title = T("Remove expired pairing?", "Rimuovere l’abbinamento scaduto?"),
                Content = content, PrimaryButtonText = T("Remove selected pairing", "Rimuovi l’abbinamento scelto"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            dialog = confirmation;
            picker.SelectionChanged += (_, _) => confirmation.IsPrimaryButtonEnabled = picker.SelectedItem is ComboBoxItem;
            var result = await confirmation.ShowAsync();
            if (!IsCurrent() || result != ContentDialogResult.Primary ||
                picker.SelectedItem is not ComboBoxItem { Tag: CorporateExpiredPairing selected }) return;
            var outcome = await RemoteAccessClient.Current.RemoveExpiredPairingAsync(offer, selected, lifetime.Token);
            if (!IsCurrent()) return;
            await RefreshRolesAsync(outcome switch
            {
                RemoteAccessClient.ExpiredPairingOutcome.Removed =>
                    T("Selected expired pairing removed. Access rules unchanged.", "Abbinamento scaduto selezionato rimosso. Regole di accesso invariate."),
                RemoteAccessClient.ExpiredPairingOutcome.Stale =>
                    T("The review is no longer current. Reopen it before trying again.", "La revisione non è più corrente. Riaprila prima di riprovare."),
                _ => T("Removal could not be confirmed. Review the current inventory before taking another action.",
                    "Impossibile confermare la rimozione. Controlla il registro attuale prima di un’altra azione.")
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent())
                status.Text = T("Expired pairing review could not be completed.", "Impossibile completare la revisione degli abbinamenti scaduti.");
        }
        finally
        {
            anchor.Unloaded -= OnUnloaded;
            section.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibility);
            _expiredPairingReview = null;
        }
    }
}
