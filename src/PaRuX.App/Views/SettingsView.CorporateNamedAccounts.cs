using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class SettingsView
{
    private readonly AuditReviewVisit _namedAccountVisit = new();

    private StackPanel BuildCorporateNamedAccountsSection()
    {
        StackPanel section = OwnerSection("Privacy & Network", T("LOCAL USER ACCOUNTS", "ACCOUNT UTENTE LOCALI"),
            T("Review named accounts stored on this PC. This list is separate from paired devices. Login and account changes are not available here.",
              "Consulta gli account nominativi salvati su questo PC. L’elenco è separato dai dispositivi abbinati. Da qui non è possibile accedere né modificare gli account."),
            out var list, out var status, "Settings_CorporateNamedAccounts");
        var button = new Button { Content = T("Review local accounts", "Verifica gli account locali") };
        AutomationProperties.SetAutomationId(button, "Settings_CorporateNamedAccounts_Review");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        section.Children.Add(button);

        void Retire()
        {
            _namedAccountVisit.Retire();
            list.Children.Clear();
            status.Text = T("Not reviewed in this visit.", "Non verificati in questa visita.");
            button.IsEnabled = true;
        }

        section.Unloaded += (_, _) => Retire();
        section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (section.Visibility != Visibility.Visible) Retire();
        });
        Unloaded += (_, _) => Retire();
        RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) Retire();
        });
        button.Click += async (_, _) => await ReviewCorporateNamedAccountsAsync(section, list, status, button);
        Retire();
        return section;
    }

    private async Task ReviewCorporateNamedAccountsAsync(StackPanel section, StackPanel list, TextBlock status, Button button)
    {
        XamlRoot? VisibleRoot() => CorporateMode.IsActive && IsLoaded && Visibility == Visibility.Visible
            && XamlRoot is { } root && section.IsLoaded && section.Visibility == Visibility.Visible
            && ReferenceEquals(section.XamlRoot, root) ? root : null;

        if (!button.IsEnabled || _namedAccountVisit.Begin(VisibleRoot()) is not { } visit) return;
        bool Owns() => _namedAccountVisit.Owns(visit, VisibleRoot());
        string unavailable = T("Could not verify local accounts with the same running Core.",
            "Impossibile verificare gli account locali con lo stesso Core in esecuzione.");
        button.IsEnabled = false;
        list.Children.Clear();
        status.Text = T("Checking local accounts…", "Verifica degli account locali…");
        try
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
            {
                if (Owns()) status.Text = unavailable;
                return;
            }
            var review = await _namedAccountVisit.ReadIfCurrentAsync(visit, VisibleRoot,
                async ct => await OwnerRecordsClient.Current.ReviewCorporateNamedAccountsAtPeerAsync(peer, ct)
                             ?? throw new LocalAiException("Local account review unavailable."));
            if (!Owns()) return;
            if (review is null || PaRuXServerController.TryReadReviewedCoreIdentity() != peer || !Owns())
            {
                if (Owns()) status.Text = unavailable;
                return;
            }

            status.Text = review.State switch
            {
                CorporateNamedAccountReview.Unconfigured => T("Local account setup has not been configured.",
                    "Gli account locali non sono ancora configurati."),
                CorporateNamedAccountReview.BootstrapReady => T("Local installation identity is verified. The account store has not been initialized.",
                    "L’identità locale dell’installazione è verificata. L’archivio degli account non è stato inizializzato."),
                CorporateNamedAccountReview.ProtectedLocationRequired => T("A protected local Corporate storage location is required. No settings were changed.",
                    "Serve una cartella Corporate locale protetta. Nessuna impostazione è stata modificata."),
                CorporateNamedAccountReview.IdentityOrLocationUnconfirmed => T("The installation identity or location could not be verified. No alternate store was used.",
                    "Impossibile verificare l’identità o la posizione dell’installazione. Non è stato usato un archivio alternativo."),
                CorporateNamedAccountReview.Reviewed when review.Accounts.Count == 0 => T("The verified local account store is empty.",
                    "L’archivio locale verificato non contiene account."),
                CorporateNamedAccountReview.Reviewed => T("Saved account settings on this PC. Login was not checked.",
                    "Impostazioni degli account salvate su questo PC. L’accesso non è stato verificato."),
                _ => unavailable
            };
            foreach (CorporateNamedAccountRow account in review.Accounts)
            {
                string name = account.DisplayName ?? T("Name withheld", "Nome non mostrato");
                string role = account.Role == CorporateNamedAccountReview.Viewer
                    ? T("Viewer", "Lettore") : T("Operator", "Operatore");
                string saved = account.Enabled ? T("Enabled in the store", "Abilitato nell’archivio")
                    : T("Disabled in the store", "Disabilitato nell’archivio");
                list.Children.Add(Line($"{name} · {role} · {saved}"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Owns()) status.Text = unavailable;
        }
        finally
        {
            if (Owns()) button.IsEnabled = true;
        }
    }
}
