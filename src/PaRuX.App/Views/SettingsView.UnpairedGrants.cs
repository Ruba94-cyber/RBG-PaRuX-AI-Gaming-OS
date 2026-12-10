using System;
using System.Globalization;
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
    private CancellationTokenSource? _unpairedGrantBlockReview;

    private Button BuildUnpairedGrantBlockButton(StackPanel section)
    {
        var button = new Button { Content = T("Review a saved grant to block", "Valuta un’autorizzazione salvata da bloccare") };
        AutomationProperties.SetAutomationId(button, "Settings_Roles_ReviewUnpairedGrantBlock");
        button.Click += async (_, _) => await ReviewUnpairedGrantBlockAsync(section, button);
        return button;
    }

    private async Task ReviewUnpairedGrantBlockAsync(StackPanel section, Button anchor)
    {
        if (_unpairedGrantBlockReview is not null || !anchor.IsLoaded || section.Visibility != Visibility.Visible
            || XamlRoot is not XamlRoot root || _rolesStatus is not TextBlock status) return;
        using var lifetime = new CancellationTokenSource();
        _unpairedGrantBlockReview = lifetime;
        long revision = Interlocked.Read(ref _rolesViewRevision);
        ContentDialog? dialog = null;
        bool IsCurrent() => !lifetime.IsCancellationRequested && anchor.IsLoaded && IsLoaded &&
            ReferenceEquals(XamlRoot, root) && ReferenceEquals(anchor.XamlRoot, root) &&
            section.Visibility == Visibility.Visible && revision == Interlocked.Read(ref _rolesViewRevision);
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
            var review = await RemoteAccessClient.Current.ReadUnpairedGrantOffersAsync(lifetime.Token);
            if (!IsCurrent()) return;
            if (review is null || review.Rows.Count == 0)
            {
                status.Text = review is null
                    ? T("Saved grants without a pairing could not be verified.", "Impossibile verificare le autorizzazioni salvate senza abbinamento.")
                    : T("No eligible saved device grants without a matching pairing were found.",
                        "Nessuna autorizzazione salvata selezionabile senza abbinamento corrispondente.");
                return;
            }

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = T("These are saved rules, not connected devices. Convert only the selected rule to an explicit block, which will still apply if that pairing is restored. No pairing is deleted.",
                    "Sono regole salvate, non dispositivi connessi. Converti solo la regola scelta in blocco esplicito, valido anche se l’abbinamento verrà ripristinato. Nessun abbinamento viene eliminato."),
                TextWrapping = TextWrapping.Wrap
            });
            var picker = new ComboBox { Header = T("Saved grant", "Autorizzazione salvata") };
            AutomationProperties.SetAutomationId(picker, "Settings_Roles_UnpairedGrantPicker");
            foreach (CorporateUnpairedGrantOffer row in review.Rows)
            {
                string date = row.RecordedUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    ?? T("Date unconfirmed", "Data non confermata");
                picker.Items.Add(new ComboBoxItem { Content = $"{row.Fingerprint} · {row.SavedRole} · {date}", Tag = row });
            }
            content.Children.Add(picker);
            var confirmation = new ContentDialog
            {
                XamlRoot = root, Title = T("Block the selected saved rule?", "Bloccare la regola salvata scelta?"),
                Content = content, PrimaryButtonText = T("Save explicit block", "Salva blocco esplicito"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            dialog = confirmation;
            picker.SelectionChanged += (_, _) => confirmation.IsPrimaryButtonEnabled = picker.SelectedItem is ComboBoxItem;
            var choice = await confirmation.ShowAsync();
            if (!IsCurrent() || choice != ContentDialogResult.Primary ||
                picker.SelectedItem is not ComboBoxItem { Tag: CorporateUnpairedGrantOffer selected }) return;

            var outcome = await RemoteAccessClient.Current.BlockUnpairedGrantAsync(review, selected, lifetime.Token);
            if (!IsCurrent()) return;
            await RefreshRolesAsync(outcome switch
            {
                RemoteAccessClient.UnpairedGrantOutcome.Blocked =>
                    T("Explicit block saved for the selected rule. No pairing was deleted.", "Blocco esplicito salvato per la regola scelta. Nessun abbinamento eliminato."),
                RemoteAccessClient.UnpairedGrantOutcome.Stale =>
                    T("The review changed. Reopen it before trying again.", "La revisione è cambiata. Riaprila prima di riprovare."),
                _ => T("The explicit block could not be confirmed. Check the current policy before trying again.",
                    "Impossibile confermare il blocco esplicito. Controlla la policy attuale prima di riprovare.")
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent()) status.Text = T("The saved rule review could not be confirmed.", "Impossibile confermare la revisione della regola salvata.");
        }
        finally
        {
            anchor.Unloaded -= OnUnloaded;
            section.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibility);
            _unpairedGrantBlockReview = null;
        }
    }
}
