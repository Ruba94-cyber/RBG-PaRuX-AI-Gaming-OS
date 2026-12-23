using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Microsoft.UI.Xaml.Automation.Peers;

namespace PaRuX.Views;

public sealed partial class SettingsView
{
    private readonly AuditReviewVisit _namedAccountVisit = new();
    private NamedDesktopSession? _namedDesktopSession;
    private StackPanel? _namedAccountSection;
    private Action? _retireNamedAccountSection;

    private void RetireNamedDesktopSession(bool endOnPeer = false)
    {
        var retired = _namedDesktopSession;
        _namedDesktopSession = null;
        retired?.RetireOperations();
        try { retired?.CloseHistory?.Invoke(); }
        finally
        {
            if (endOnPeer && retired is not null)
                _ = EndRetiredNamedDesktopSessionAsync(retired.Peer, retired.Capability);
        }
    }

    private static async Task EndRetiredNamedDesktopSessionAsync(WorkflowQueueIdentity peer, string capability)
    {
        // The view token has already retired. End only its exact capability on the
        // attested peer, never a current account selected after the view changed.
        try
        {
            if (!CorporateNamedHumanSignIn.IsCapability(capability)
                || PaRuXServerController.TryReadReviewedCoreIdentity() != peer) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            _ = await OwnerRecordsClient.Current.CheckOrEndNamedHumanAtPeerAsync(
                peer, CorporateNamedHumanSignIn.End, capability, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No retry or UI success: an unknown End must remain unconfirmed.
            // Core's process-local expiry still applies.
        }
    }

    // Per card and attested peer, never reflected into ordinary settings or app sessions.
    private sealed class NamedDesktopSession(AuditReviewVisit.Read visit, WorkflowQueueIdentity peer, string capability,
        CorporateNamedAccountRow reviewedAccount)
    {
        private readonly CancellationTokenSource _operations = new();
        internal CancellationToken OperationToken => _operations.Token;
        internal AuditReviewVisit.Read Visit { get; } = visit;
        internal WorkflowQueueIdentity Peer { get; } = peer;
        internal string Capability { get; } = capability;
        // The row is already owned by this reviewed card. Do not retain another
        // account identifier or match by label/value after a review retires.
        internal bool IsReviewedAccount(AuditReviewVisit.Read expectedVisit, WorkflowQueueIdentity expectedPeer,
            CorporateNamedAccountRow expectedAccount) =>
            ReferenceEquals(Visit, expectedVisit) && !Visit.Token.IsCancellationRequested && Peer == expectedPeer
                && ReferenceEquals(reviewedAccount, expectedAccount);

        internal Action? CloseHistory { get; set; }
        internal bool OperatorHint { get; set; } // Presentation only; Core always checks the live role.
        internal object? InitialRoleReview { get; set; } = new();
        internal Action? RefreshRoleControls { get; set; }
        internal bool EmbeddingCheckActive { get; set; } // Allows the exact account to sign out while its check is pending.

        internal void RetireOperations()
        {
            InitialRoleReview = null;
            RefreshRoleControls = null;
            try { _operations.Cancel(); }
            catch (AggregateException) { } // A retired UI callback cannot retain the named account card.
            finally { _operations.Dispose(); }
        }
    }


    private StackPanel BuildCorporateNamedAccountsSection()
    {
        StackPanel section = OwnerSection("Privacy & Network", T("LOCAL USER ACCOUNTS", "ACCOUNT UTENTE LOCALI"),
            T("Review named accounts stored on this PC. Named sign-in applies only within this card and is separate from paired devices.",
              "Consulta gli account nominativi salvati su questo PC. Il login nominativo vale solo in questa scheda ed è separato dai dispositivi abbinati."),
            out var list, out var status, "Settings_CorporateNamedAccounts");
        var button = new Button { Content = T("Review local accounts", "Verifica gli account locali") };
        AutomationProperties.SetAutomationId(button, "Settings_CorporateNamedAccounts_Review");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        section.Children.Add(button);
        var sessionControls = new StackPanel();
        section.Children.Add(sessionControls);
        _retireNamedAccountSection?.Invoke();
        bool firstSection = _namedAccountSection is null;
        _namedAccountSection = section;
        _retireNamedAccountSection = Retire;

        void Retire()
        {
            if (!ReferenceEquals(_namedAccountSection, section)) return;
            _namedAccountVisit.Retire();
            RetireNamedDesktopSession(endOnPeer: true);
            sessionControls.Children.Clear();
            list.Children.Clear();
            status.Text = T("Not reviewed in this visit.", "Non verificati in questa visita.");
            button.IsEnabled = true;
        }

        section.Unloaded += (_, _) => Retire();
        section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (section.Visibility != Visibility.Visible) Retire();
        });
        if (firstSection)
        {
            Unloaded += (_, _) => _retireNamedAccountSection?.Invoke();
            RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) _retireNamedAccountSection?.Invoke();
            });
        }
        button.Click += async (_, _) => await ReviewCorporateNamedAccountsAsync(section, list, status, button, sessionControls);
        Retire();
        return section;
    }

    private async Task ReviewCorporateNamedAccountsAsync(StackPanel section, StackPanel list, TextBlock status, Button button, StackPanel sessionControls)
    {
        XamlRoot? VisibleRoot() => ReferenceEquals(_namedAccountSection, section)
            && CorporateMode.IsActive && IsLoaded && Visibility == Visibility.Visible
            && XamlRoot is { } root && section.IsLoaded && section.Visibility == Visibility.Visible
            && ReferenceEquals(section.XamlRoot, root) ? root : null;

        if (!button.IsEnabled || _namedAccountVisit.Begin(VisibleRoot()) is not { } visit) return;
        RetireNamedDesktopSession(endOnPeer: true);
        sessionControls.Children.Clear();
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
            var snapshot = await _namedAccountVisit.ReadIfCurrentAsync(visit, VisibleRoot,
                async ct => await OwnerRecordsClient.Current.ReviewNamedCorporateAccessAtPeerAsync(peer, ct)
                             ?? throw new LocalAiException("Local account review unavailable."));
            if (!Owns()) return;
            if (snapshot is null || PaRuXServerController.TryReadReviewedCoreIdentity() != peer || !Owns())
            {
                if (Owns()) status.Text = unavailable;
                return;
            }

            var review = snapshot.Review;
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
            async Task SetupAsync(Button action, bool installation)
            {
                if (!action.IsEnabled || !button.IsEnabled || VisibleRoot() is not { } root
                    || !Owns() || PaRuXServerController.TryReadReviewedCoreIdentity() != peer || !Owns()) return;
                action.IsEnabled = button.IsEnabled = false;
                string step = installation ? CorporateNamedAccountSetup.Installation : CorporateNamedAccountSetup.EmptyVault;
                bool submitted = false;
                bool Current() => Owns() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && Owns();
                try
                {
                    var proposed = await OwnerRecordsClient.Current.ReviewOrConfirmCorporateNamedSetupAtPeerAsync(
                        peer, step, null, visit.Token);
                    if (!Current()) return;
                    if (proposed.State != step || proposed.Review is not string nonce)
                    {
                        status.Text = T("Setup could not be reviewed. Check local accounts again.",
                            "Impossibile verificare la configurazione. Controlla di nuovo gli account locali.");
                        return;
                    }
                    var dialog = new ContentDialog
                    {
                        XamlRoot = root,
                        Title = installation ? T("Prepare this local installation?", "Preparare questa installazione locale?")
                            : T("Create an empty local account store?", "Creare un archivio locale vuoto?"),
                        Content = installation
                            ? T("This creates a protected local installation identity, not an account store. No account or login will be enabled.",
                                "Verrà creata un’identità locale protetta, non un archivio. Non verranno abilitati account né accessi.")
                            : T("This creates an empty store for the verified local installation. No account, password or login will be enabled.",
                                "Verrà creato un archivio vuoto per l’installazione locale verificata. Non verranno abilitati account, password né accessi."),
                        PrimaryButtonText = T("Confirm setup", "Conferma configurazione"),
                        CloseButtonText = T("Cancel", "Annulla"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (!Current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                    submitted = true;
                    var confirmed = await OwnerRecordsClient.Current.ReviewOrConfirmCorporateNamedSetupAtPeerAsync(
                        peer, step, nonce, visit.Token);
                    if (!Current()) return;
                    if (confirmed.State != CorporateNamedAccountSetup.Published)
                    {
                        OfferNamedSetupReadback(button, list, status, Owns, Current, peer, visit, installation);
                        return;
                    }
                    list.Children.Clear();
                    status.Text = T("Setup confirmed. Review local accounts again to see the next state.",
                        "Configurazione confermata. Verifica di nuovo gli account locali per vedere lo stato aggiornato.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!Current()) return;
                    if (submitted) OfferNamedSetupReadback(button, list, status, Owns, Current, peer, visit, installation);
                    else
                    {
                        status.Text = T("Setup could not be reviewed. No setup was submitted.",
                            "Impossibile verificare la configurazione. Non è stato inviato alcun comando di configurazione.");
                    }
                }
                finally
                {
                    if (Owns()) action.IsEnabled = button.IsEnabled = true;
                }
            }

            if (review.State is CorporateNamedAccountReview.Unconfigured or CorporateNamedAccountReview.BootstrapReady)
            {
                bool installation = review.State == CorporateNamedAccountReview.Unconfigured;
                var setup = new Button
                {
                    Content = installation ? T("Review local installation setup", "Verifica la preparazione locale")
                        : T("Review empty account store setup", "Verifica la creazione dell’archivio vuoto")
                };
                AutomationProperties.SetAutomationId(setup, "Settings_CorporateNamedAccounts_Setup");
                setup.Click += async (_, _) => await SetupAsync(setup, installation);
                list.Children.Add(setup);
            }
            if (review.State == CorporateNamedAccountReview.Reviewed)
            {
                var enroll = new Button { Content = T("Review a new disabled account", "Verifica un nuovo account disabilitato") };
                AutomationProperties.SetAutomationId(enroll, "Settings_CorporateNamedAccounts_Enroll");
                enroll.Click += async (_, _) => await EnrollDisabledCorporateAccountAsync(button, enroll, list, status,
                    VisibleRoot, Owns, peer, visit, snapshot.EnrollmentReceiptSupported);
                list.Children.Add(enroll);
            }
            void RefreshNamedSessionControls()
            {
                if (!Owns()) return;
                sessionControls.Children.Clear();
                if (_namedDesktopSession is not { } session || !ReferenceEquals(session.Visit, visit) || session.Peer != peer) return;
                sessionControls.Children.Add(Line(T("Named sign-in applies to this review only. Reviewing again or leaving this card clears it here.",
                    "Il login nominativo vale solo per questa verifica. Una nuova verifica o l’uscita dalla scheda lo termina qui.")));
                var access = new Button { Content = T("Show my current role", "Mostra il mio ruolo attuale") };
                var check = new Button { Content = T("Check named sign-in", "Verifica login nominativo") };
                var end = new Button { Content = T("Sign out of named account", "Esci dall’account nominativo") };
                access.Click += async (_, _) => await ShowOwnNamedAccessAsync(button, status, Owns, session, RefreshNamedSessionControls);
                check.Click += async (_, _) => await CheckOrEndNamedSessionAsync(button, status, Owns, session, end: false,
                    RefreshNamedSessionControls);
                end.Click += async (_, _) => await CheckOrEndNamedSessionAsync(button, status, Owns, session, end: true,
                    RefreshNamedSessionControls);
                sessionControls.Children.Add(access);
                var roleControls = new StackPanel { Visibility = Visibility.Collapsed };
                sessionControls.Children.Add(roleControls);
                sessionControls.Children.Add(check);
                sessionControls.Children.Add(end);
                void RefreshRoleControls()
                {
                    if (!Owns() || !ReferenceEquals(_namedDesktopSession, session)
                        || !sessionControls.Children.Contains(roleControls)) return;
                    // Keep the existing session controls (and their keyboard
                    // focus) in place while the optional role read completes.
                    roleControls.Children.Clear();
                    roleControls.Visibility = Visibility.Collapsed;
                    if (!session.OperatorHint) return;
                    var history = new Button { Content = T("Review my security history", "Verifica la mia cronologia di sicurezza") };
                    history.Click += async (_, _) => await ShowOwnNamedSecurityHistoryAsync(button, status, VisibleRoot, Owns,
                        session, RefreshNamedSessionControls);
                    roleControls.Children.Add(history);
                    var asset = new Button { Content = T("Check offline MiniLM model file", "Controlla il file offline del modello MiniLM") };
                    asset.Click += async (_, _) => await CheckNamedEmbeddingAssetAsync(button, status, VisibleRoot, Owns,
                        session, RefreshNamedSessionControls);
                    roleControls.Children.Add(asset);
                    var starter = new Button { Content = T("Check offline Chat fallback", "Controlla il modello di riserva offline per la chat") };
                    starter.Click += async (_, _) => await CheckNamedEmbeddingAssetAsync(button, status, VisibleRoot,
                        Owns, session, RefreshNamedSessionControls, chatStarter: true);
                    roleControls.Children.Add(starter);
                    roleControls.Visibility = Visibility.Visible;
                }
                session.RefreshRoleControls = RefreshRoleControls;
                RefreshRoleControls();
            }
            if (snapshot.OwnerActivitySupported && snapshot.Selection is { } activitySelection)
            {
                var activity = new Button { Content = T("Review local account activity", "Verifica le attività degli account locali") };
                AutomationProperties.SetAutomationId(activity, "Settings_NamedOwnerActivity");
                activity.Click += async (_, _) => await ShowNamedOwnerActivityAsync(button, status, VisibleRoot, Owns,
                    peer, visit, activitySelection, review.Accounts);
                list.Children.Add(activity);
            }
            foreach (CorporateNamedAccountRow account in review.Accounts)
            {
                string name = account.DisplayName ?? T("Name withheld", "Nome non mostrato");
                string role = account.Role == CorporateNamedAccountReview.Viewer
                    ? T("Viewer", "Lettore") : T("Operator", "Operatore");
                string saved = account.Enabled ? T("Enabled in the store", "Abilitato nell’archivio")
                    : T("Disabled in the store", "Disabilitato nell’archivio");
                list.Children.Add(Line($"{name} · {role} · {saved}"));
                if (account.DisplayName is not null && snapshot.Selection is { } selection)
                {
                    void AddAction(string caption, string action)
                    {
                        var buttonForRow = new Button { Content = caption };
                        AutomationProperties.SetName(buttonForRow, $"{caption}: {name}");
                        buttonForRow.Click += async (_, _) => await ChangeNamedAccountAccessAsync(button, buttonForRow, list, status,
                            VisibleRoot, Owns, peer, visit, account, selection, action, RefreshNamedSessionControls);
                        list.Children.Add(buttonForRow);
                    }
                    AddAction(T("Review saved access", "Verifica accesso salvato"), CorporateNamedAccountAccess.Change);
                    AddAction(T("Review session revocation", "Verifica revoca sessioni"), CorporateNamedAccountAccess.Revoke);
                    AddAction(T("Review password recovery", "Verifica recupero password"), CorporateNamedAccountAccess.Recover);
                    if (snapshot.RenameSupported)
                        AddAction(T("Review account rename", "Verifica rinomina account"), CorporateNamedAccountAccess.Rename);
                    var history = new Button { Content = T("Review recorded owner changes", "Verifica le modifiche registrate del proprietario") };
                    AutomationProperties.SetName(history, $"{history.Content}: {name}");
                    history.Click += async (_, _) => await ShowNamedOwnerHistoryAsync(button, status, VisibleRoot, Owns,
                        peer, visit, selection, account);
                    list.Children.Add(history);
                    if (account.Enabled)
                    {
                        var signIn = new Button { Content = T("Sign in to this named account", "Accedi con questo account nominativo") };
                        AutomationProperties.SetName(signIn, $"{signIn.Content}: {name}");
                        signIn.Click += async (_, _) => await BeginNamedDesktopSessionAsync(button, status, VisibleRoot, Owns,
                            peer, visit, selection, account, RefreshNamedSessionControls);
                        list.Children.Add(signIn);
                    }
                }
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
    private async Task BeginNamedDesktopSessionAsync(Button refresh, TextBlock status, Func<XamlRoot?> visibleRoot,
        Func<bool> owns, WorkflowQueueIdentity peer, AuditReviewVisit.Read visit, string selection,
        CorporateNamedAccountRow account, Action renderSession)
    {
        bool Current() => owns() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && owns();
        if (!refresh.IsEnabled || account.DisplayName is not { } name || visibleRoot() is not { } root || !Current()) return;
        if (_namedDesktopSession is not null)
        {
            status.Text = T("Sign out of the named account on this card before signing in again.",
                "Esci dall’account nominativo in questa scheda prima di accedere di nuovo.");
            return;
        }

        refresh.IsEnabled = false;
        var password = PrivateCorporatePasswordField(T("Named account password", "Password dell’account nominativo"));
        var fields = new StackPanel();
        fields.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap });
        fields.Children.Add(new TextBlock
        {
            Text = T("This only signs in to the named account within this card. It does not change device access or other app permissions.",
                "Questo login vale solo per l’account nominativo in questa scheda. Non cambia l’accesso dei dispositivi né gli altri permessi."),
            TextWrapping = TextWrapping.Wrap
        });
        fields.Children.Add(password);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("Sign in to named account?", "Accedere all’account nominativo?"), Content = fields,
            PrimaryButtonText = T("Sign in", "Accedi"), CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (!Current() || !await OwnerRecordsClient.Current.SupportsNamedHumanSignInAtPeerAsync(peer, visit.Token)
                || !Current())
            {
                if (owns()) status.Text = NamedSignInUnavailable();
                return;
            }
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            string secret = password.Password;
            password.Password = string.Empty;
            if (secret.Length is < 15 or > 128)
            {
                status.Text = NamedSignInUnavailable();
                return;
            }
            if (!Current()) return;
            var operation = OwnerRecordsClient.Current.BeginNamedHumanAtPeerAsync(peer, selection, name, secret, visit.Token);
            secret = string.Empty;
            var result = await operation;
            bool accepted = result.State == CorporateNamedHumanSignIn.SignedIn
                && result.Capability is string issued && CorporateNamedHumanSignIn.IsCapability(issued);
            if (!Current() || _namedDesktopSession is not null)
            {
                if (accepted)
                    _ = EndRetiredNamedDesktopSessionAsync(peer, result.Capability!);
                return;
            }
            if (!accepted || result.Capability is not string capability)
            {
                status.Text = NamedSignInUnavailable();
                return;
            }
            var session = _namedDesktopSession = new(visit, peer, capability, account);
            string confirmed = T("Named sign-in confirmed on this card.", "Login nominativo confermato in questa scheda.");
            status.Text = confirmed;
            renderSession();
            _ = ReadInitialNamedRoleAsync(status, owns, session, confirmed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (owns()) status.Text = NamedSignInUnavailable();
        }
        finally
        {
            password.Password = string.Empty;
            if (owns()) refresh.IsEnabled = true;
        }
    }

    private async Task ReadInitialNamedRoleAsync(TextBlock status, Func<bool> owns,
        NamedDesktopSession session, string confirmed)
    {
        if (session.InitialRoleReview is not { } review) return;
        bool Current() => owns() && ReferenceEquals(_namedDesktopSession, session)
            && !session.Visit.Token.IsCancellationRequested && ReferenceEquals(session.InitialRoleReview, review)
            && PaRuXServerController.TryReadReviewedCoreIdentity() == session.Peer && owns();
        void ExplainUnconfirmed()
        {
            if (Current() && string.Equals(status.Text, confirmed, StringComparison.Ordinal))
                status.Text = T("Named sign-in confirmed. Use Show my current role to verify the role when ready.",
                    "Login nominativo confermato. Usa Mostra il mio ruolo attuale per verificare il ruolo.");
        }
        try
        {
            if (!Current()) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.OperationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var access = await OwnerRecordsClient.Current.ReadNamedHumanOwnAccessAtPeerAsync(session.Peer,
                session.Capability, timeout.Token);
            if (!Current()) return;
            if (timeout.IsCancellationRequested || !access.IsDisplayable()
                || access.State != CorporateNamedHumanOwnAccess.Confirmed)
            {
                ExplainUnconfirmed();
                return;
            }
            if (access.Role == CorporateNamedAccountReview.Operator)
            {
                session.OperatorHint = true;
                session.RefreshRoleControls?.Invoke();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional initial metadata only. It never retires a confirmed
            // sign-in, supplies a role from the owner list, or retries the read.
            ExplainUnconfirmed();
        }
        finally
        {
            if (ReferenceEquals(session.InitialRoleReview, review)) session.InitialRoleReview = null;
        }
    }

    private async Task ShowOwnNamedAccessAsync(Button refresh, TextBlock status, Func<bool> owns,
        NamedDesktopSession session, Action renderSession)
    {
        bool OwnsSession() => owns() && ReferenceEquals(_namedDesktopSession, session) && !session.Visit.Token.IsCancellationRequested;
        bool OnPeer() => PaRuXServerController.TryReadReviewedCoreIdentity() == session.Peer;
        if (!refresh.IsEnabled || !OwnsSession()) return;
        session.InitialRoleReview = null; // An explicit read supersedes presentation from initial hydration.
        refresh.IsEnabled = false;
        try
        {
            if (!OnPeer() || !OwnsSession()) throw new LocalAiException("Named sign-in Core changed.");
            var access = await OwnerRecordsClient.Current.ReadNamedHumanOwnAccessAtPeerAsync(session.Peer,
                session.Capability, session.Visit.Token);
            if (!OwnsSession()) return;
            if (!OnPeer() || !OwnsSession()) throw new LocalAiException("Named sign-in Core changed.");
            if (access.IsDisplayable() && access is { State: CorporateNamedHumanOwnAccess.Confirmed, DisplayName: { } name, Role: { } role })
            {
                status.Text = T($"Verified own account: {name} · {EnglishRole()}. Permissions elsewhere in PaRuX are unchanged.",
                    $"Account nominativo verificato: {name} · {ItalianRole()}. I permessi nel resto di PaRuX non cambiano.");
                string EnglishRole() => role == CorporateNamedAccountReview.Viewer ? "Viewer" : "Operator";
                string ItalianRole() => role == CorporateNamedAccountReview.Viewer ? "Lettore" : "Operatore";
                session.OperatorHint = role == CorporateNamedAccountReview.Operator;
                renderSession();
                return;
            }
            RetireNamedDesktopSession();
            status.Text = NamedSignInUnavailable();
            renderSession();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!OwnsSession()) return;
            RetireNamedDesktopSession();
            status.Text = T("Your named role could not be verified on the same Core. Nothing was retried.",
                "Impossibile verificare il ruolo nominativo sullo stesso Core. Nessun nuovo tentativo.");
            renderSession();
        }
        finally
        {
            if (owns() && !session.Visit.Token.IsCancellationRequested) refresh.IsEnabled = true;
        }
    }

    private async Task ShowNamedOwnerActivityAsync(Button refresh, TextBlock status, Func<XamlRoot?> visibleRoot,
        Func<bool> owns, WorkflowQueueIdentity peer, AuditReviewVisit.Read visit, string selection,
        IReadOnlyList<CorporateNamedAccountRow> accounts)
    {
        if (!refresh.IsEnabled || visibleRoot() is not { } root) return;
        var namedVisit = _namedDesktopSession;
        if (namedVisit?.CloseHistory is not null) return;
        bool OwnsView() => owns() && ReferenceEquals(visibleRoot(), root) && !visit.Token.IsCancellationRequested;
        bool Current() => OwnsView() && ReferenceEquals(_namedDesktopSession, namedVisit)
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && OwnsView();
        if (!Current()) return;

        refresh.IsEnabled = false;
        string unavailable = T("Could not verify recorded account activity. Review local accounts again.",
            "Impossibile verificare le attività registrate. Verifica di nuovo gli account locali.");
        try
        {
            var reviewed = await OwnerRecordsClient.Current.ReadNamedOwnerActivityAtPeerAsync(peer, selection, visit.Token);
            if (!Current()) return;
            var names = accounts.Where(row => row.DisplayName is not null)
                .Select(row => row.DisplayName!).ToHashSet(StringComparer.Ordinal);
            if (reviewed.State != CorporateNamedOwnerActivity.Reviewed
                || reviewed.Events.Any(row => !names.Contains(row.CurrentName)))
            {
                status.Text = unavailable;
                return;
            }

            var entries = new StackPanel { Spacing = 8 };
            entries.Children.Add(Line(T(
                "Most recent recorded changes first, under current account names. The recorded actor is the local desktop owner, not a verified named sign-in. Ordinary activity and sign-ins are not recorded here.",
                "Modifiche registrate più recenti per prime, con i nomi attuali. L’autore registrato è il proprietario locale del desktop, non un utente autenticato per nome. L’attività ordinaria e gli accessi non compaiono qui.")));
            if (reviewed.Limited)
                entries.Children.Add(Line(T("Only part of the recorded history is available in this window.",
                    "In questa finestra è disponibile solo una parte della cronologia registrata.")));
            if (reviewed.Events.Count == 0)
                entries.Children.Add(Line(T("No recorded owner changes for current accounts in this window.",
                    "Nessuna modifica registrata del proprietario per gli account attuali in questa finestra.")));
            foreach (var row in reviewed.Events)
            {
                var item = row.Change;
                string action = item.Event.Action switch
                {
                    CorporateNamedHumanSecurityEvent.Enrolled => T("Account enrolled", "Account creato"),
                    CorporateNamedHumanSecurityEvent.AccessChanged => T("Saved access changed", "Accesso salvato modificato"),
                    CorporateNamedHumanSecurityEvent.SessionsRevoked => T("Prior sessions revoked", "Sessioni precedenti revocate"),
                    CorporateNamedHumanSecurityEvent.Renamed => T("Account renamed", "Account rinominato"),
                    CorporateNamedHumanSecurityEvent.CredentialReset => T("Credential replaced", "Credenziale sostituita"),
                    _ => string.Empty
                };
                if (action.Length == 0) { status.Text = unavailable; return; }
                string role = item.SavedRole == CorporateNamedAccountReview.Viewer ? T("Viewer", "Lettore") : T("Operator", "Operatore");
                string saved = item.SavedEnabled ? T("Enabled at the time", "Abilitato in quel momento")
                    : T("Disabled at the time", "Disabilitato in quel momento");
                entries.Children.Add(Line($"{row.CurrentName} · {item.Event.EventUtc:u} · {action} · {role} · {saved}"));
            }

            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Recorded local account activity", "Attività registrate degli account locali"),
                Content = new ScrollViewer { Content = entries, MaxHeight = 360 },
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close
            };
            bool showing = false, retired = false;

            void Scrub()
            {
                if (retired) return;
                retired = true;
                entries.Children.Clear();
                dialog.Title = string.Empty;
                dialog.Content = null;
                if (showing)
                {
                    try { dialog.Hide(); }
                    catch (InvalidOperationException) { }
                }
            }

            if (namedVisit is not null) namedVisit.CloseHistory = Scrub;
            using var retirement = visit.Token.Register(Scrub);
            try
            {
                if (retired || !Current()) return;
                showing = true;
                await dialog.ShowAsync();
            }
            finally
            {
                showing = false;
                if (namedVisit is not null && namedVisit.CloseHistory == Scrub) namedVisit.CloseHistory = null;
                Scrub();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) status.Text = unavailable;
        }
        finally
        {
            if (OwnsView()) refresh.IsEnabled = true;
        }
    }

    private async Task ShowNamedOwnerHistoryAsync(Button refresh, TextBlock status, Func<XamlRoot?> visibleRoot,
        Func<bool> owns, WorkflowQueueIdentity peer, AuditReviewVisit.Read visit, string selection, CorporateNamedAccountRow account)
    {
        if (!refresh.IsEnabled || visibleRoot() is not { } root
            || account.DisplayName is not string safeName || !CorporateNamedAccountReview.IsDisplayNameSafe(safeName)) return;
        bool OwnsView() => owns() && ReferenceEquals(visibleRoot(), root) && !visit.Token.IsCancellationRequested;
        bool Current() => OwnsView() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && OwnsView();
        if (!Current()) return;
        refresh.IsEnabled = false;
        string unavailable = T("Could not verify the selected account's recorded owner changes. Review the current account list again.",
            "Impossibile verificare le modifiche registrate per l’account selezionato. Riapri l’elenco corrente degli account.");
        try
        {
            var reviewed = await OwnerRecordsClient.Current.ReadNamedOwnerHistoryAtPeerAsync(peer, selection, account, visit.Token);
            if (!Current()) return;
            if (reviewed.State != CorporateNamedOwnerHistory.Reviewed)
            {
                status.Text = unavailable;
                return;
            }
            var reviewedRows = new CorporateNamedOwnerEvent[reviewed.Events.Count];
            for (int i = 0; i < reviewedRows.Length; i++) reviewedRows[i] = reviewed.Events[i];
            string ActionLabel(string action) => action switch
            {
                CorporateNamedHumanSecurityEvent.Enrolled => T("Account enrolled", "Account creato"),
                CorporateNamedHumanSecurityEvent.AccessChanged => T("Saved access changed", "Accesso salvato modificato"),
                CorporateNamedHumanSecurityEvent.SessionsRevoked => T("Prior sessions revoked", "Sessioni precedenti revocate"),
                CorporateNamedHumanSecurityEvent.Renamed => T("Account renamed", "Account rinominato"),
                CorporateNamedHumanSecurityEvent.CredentialReset => T("Credential replaced", "Credenziale sostituita"),
                _ => string.Empty
            };
            string filterLabel = T("Filter recorded changes by type", "Filtra le modifiche registrate per tipo");
            var filter = new ComboBox
            {
                Header = filterLabel, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
                IsEnabled = reviewedRows.Length > 0
            };
            AutomationProperties.SetAutomationId(filter, "Settings_NamedOwnerHistory_ActionFilter");
            AutomationProperties.SetName(filter, filterLabel);
            filter.Items.Add(new ComboBoxItem { Content = T("All recorded changes", "Tutte le modifiche registrate") });
            foreach (string action in new[] { CorporateNamedHumanSecurityEvent.Enrolled, CorporateNamedHumanSecurityEvent.AccessChanged,
                         CorporateNamedHumanSecurityEvent.SessionsRevoked, CorporateNamedHumanSecurityEvent.Renamed,
                         CorporateNamedHumanSecurityEvent.CredentialReset })
            {
                string label = ActionLabel(action);
                var option = new ComboBoxItem
                {
                    Tag = action, Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }
                };
                AutomationProperties.SetName(option, label);
                filter.Items.Add(option);
            }
            filter.SelectedIndex = 0;
            var caption = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(caption, "Settings_NamedOwnerHistory_FilterStatus");
            AutomationProperties.SetLiveSetting(caption, AutomationLiveSetting.Polite);
            var entries = new StackPanel { Spacing = 6 };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Recorded owner changes: ", "Modifiche registrate del proprietario: ") + safeName,
                Content = new StackPanel
                {
                    Spacing = 8, Children =
                    {
                        new TextBlock
                        {
                            Text = T("Recent owner changes for this account only. The reviewed window is limited; this does not list sign-ins or ordinary activity.",
                                "Modifiche recenti del proprietario solo per questo account. La finestra è limitata e non include accessi o attività ordinarie."),
                            TextWrapping = TextWrapping.Wrap
                        },
                        filter, caption, new ScrollViewer { Content = entries, MaxHeight = 325 }
                    }
                },
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close
            };
            bool showing = false, retired = false;

            void Scrub()
            {
                if (retired) return;
                retired = true;
                reviewedRows = [];
                entries.Children.Clear();
                caption.Text = string.Empty;
                dialog.Title = string.Empty;
                dialog.Content = null;
                if (showing)
                {
                    try { dialog.Hide(); }
                    catch (InvalidOperationException) { } // The retiring visual root may have closed it already.
                }
            }

            void RenderFilter()
            {
                if (retired) return;
                if (!Current()) { Scrub(); return; }
                if (filter.SelectedItem is not ComboBoxItem selected || !filter.Items.Contains(selected)
                    || (selected.Tag is not null && (selected.Tag is not string action || ActionLabel(action).Length == 0))) return;
                string? chosen = selected.Tag as string;
                entries.Children.Clear();
                foreach (CorporateNamedOwnerEvent row in reviewedRows)
                {
                    if (chosen is not null && row.Event.Action != chosen) continue;
                    string label = ActionLabel(row.Event.Action);
                    string role = row.SavedRole == CorporateNamedAccountReview.Viewer ? T("Viewer", "Lettore") : T("Operator", "Operatore");
                    string saved = row.SavedEnabled ? T("Enabled in the store", "Abilitato nell’archivio")
                        : T("Disabled in the store", "Disabilitato nell’archivio");
                    entries.Children.Add(Line($"{row.Event.EventUtc:u} · {label} · {role} · {saved}"));
                }
                int visible = entries.Children.Count;
                caption.Text = reviewedRows.Length == 0
                    ? T("No owner changes for this account in the reviewed window.",
                        "Nessuna modifica del proprietario per questo account nella finestra verificata.")
                    : visible == 0
                        ? T("No changes of this type in the reviewed window.",
                            "Nessuna modifica di questo tipo nella finestra verificata.")
                        : T($"Showing {visible} of {reviewedRows.Length} recorded changes in this window.",
                            $"Mostrate {visible} di {reviewedRows.Length} modifiche registrate in questa finestra.");
            }

            filter.SelectionChanged += (_, _) => RenderFilter();
            using var retirement = visit.Token.Register(Scrub);
            try
            {
                RenderFilter();
                if (retired || !Current()) return;
                showing = true;
                await dialog.ShowAsync();
            }
            finally
            {
                showing = false;
                Scrub();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (OwnsView()) status.Text = unavailable;
        }
        finally
        {
            if (OwnsView()) refresh.IsEnabled = true;
        }
    }

    private async Task ShowOwnNamedSecurityHistoryAsync(Button refresh, TextBlock status, Func<XamlRoot?> visibleRoot,
        Func<bool> owns, NamedDesktopSession session, Action renderSession)
    {
        bool OwnsSession() => owns() && ReferenceEquals(_namedDesktopSession, session) && !session.Visit.Token.IsCancellationRequested;
        bool OnPeer() => PaRuXServerController.TryReadReviewedCoreIdentity() == session.Peer;
        if (!refresh.IsEnabled || !session.OperatorHint || visibleRoot() is not { } root || !OwnsSession()) return;
        refresh.IsEnabled = false;
        try
        {
            if (!OnPeer() || !OwnsSession()) throw new LocalAiException("Named sign-in Core changed.");
            var history = await OwnerRecordsClient.Current.ReadNamedHumanOwnSecurityHistoryAtPeerAsync(session.Peer,
                session.Capability, session.Visit.Token);
            if (!OwnsSession()) return;
            if (!OnPeer() || !OwnsSession()) throw new LocalAiException("Named sign-in Core changed.");
            if (!history.IsDisplayable() || history.State != CorporateNamedHumanSecurityHistory.Reviewed)
            {
                session.OperatorHint = false;
                status.Text = T("Your security history could not be verified. Check your current role again.",
                    "Impossibile verificare la tua cronologia di sicurezza. Controlla di nuovo il tuo ruolo attuale.");
                renderSession();
                return;
            }

            var entries = new StackPanel();
            entries.Children.Add(new TextBlock
            {
                Text = history.Events.Count == 0
                    ? T("No events for your account in the reviewed window.", "Nessun evento per il tuo account nella finestra verificata.")
                    : T("Recent security events for your account only. The reviewed window is limited; this is not a complete audit.",
                        "Eventi di sicurezza recenti del tuo solo account. La finestra verificata è limitata: non è un audit completo."),
                TextWrapping = TextWrapping.Wrap
            });
            foreach (var row in history.Events)
            {
                string label = row.Action switch
                {
                    CorporateNamedHumanSecurityEvent.Enrolled => T("Account enrolled", "Account creato"),
                    CorporateNamedHumanSecurityEvent.AccessChanged => T("Saved access changed", "Accesso salvato modificato"),
                    CorporateNamedHumanSecurityEvent.SessionsRevoked => T("Prior sessions revoked", "Sessioni precedenti revocate"),
                    CorporateNamedHumanSecurityEvent.Renamed => T("Account renamed", "Account rinominato"),
                    CorporateNamedHumanSecurityEvent.OfflineMiniLmChecked => T("Offline MiniLM file checked", "File offline MiniLM controllato"),
                    CorporateNamedHumanSecurityEvent.OfflineChatStarterChecked => T("Offline Chat starter checked", "Modello iniziale Chat offline controllato"),
                    _ => T("Credential replaced", "Credenziale sostituita")
                };
                entries.Children.Add(Line($"{row.EventUtc.ToLocalTime():g} · {label}"));
            }
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("My security history", "La mia cronologia di sicurezza"),
                Content = new ScrollViewer { Content = entries, MaxHeight = 325 },
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close
            };
            if (!OnPeer() || !OwnsSession()) return;
            bool OwnsPresentation() => OwnsSession() && session.OperatorHint
                && ReferenceEquals(visibleRoot(), root) && OnPeer() && OwnsSession();
            if (!OwnsPresentation() || session.CloseHistory is not null) return;
            using var dismissed = new CancellationTokenSource();
            bool showing = false;
            void Scrub()
            {
                if (dismissed.IsCancellationRequested) return;
                dismissed.Cancel();
                entries.Children.Clear();
                if (showing)
                {
                    try { dialog.Hide(); }
                    catch (InvalidOperationException)
                    {
                        // A retiring visual root may already have torn down the dialog.
                        // Its private content was cleared before asking WinUI to close it.
                    }
                }
            }

            // The UI can retire a session without replacing its Settings visit.
            session.CloseHistory = Scrub;
            using var retirement = session.Visit.Token.Register(Scrub);
            Task? monitor = null;
            try
            {
                if (!OwnsPresentation() || dismissed.IsCancellationRequested) return;
                var shown = dialog.ShowAsync();
                showing = true;
                monitor = NamedHistoryPresentation.ObserveAsync(OwnsPresentation, async ct =>
                    await OwnerRecordsClient.Current.CheckOrEndNamedHumanAtPeerAsync(session.Peer,
                        CorporateNamedHumanSignIn.Status, session.Capability, ct) == CorporateNamedHumanSignIn.Active,
                    Scrub, dismissed.Token);
                await shown;
            }
            finally
            {
                showing = false;
                dismissed.Cancel();
                entries.Children.Clear();
                if (session.CloseHistory == Scrub) session.CloseHistory = null;
                if (monitor is not null) await monitor;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!OwnsSession()) return;
            session.OperatorHint = false;
            status.Text = T("Your security history could not be verified on the same Core. Nothing was retried.",
                "Impossibile verificare la cronologia sullo stesso Core. Nessun nuovo tentativo.");
            renderSession();
        }
        finally
        {
            if (owns() && !session.Visit.Token.IsCancellationRequested) refresh.IsEnabled = true;
        }
    }

    private async Task CheckNamedEmbeddingAssetAsync(Button refresh, TextBlock status, Func<XamlRoot?> visibleRoot,
        Func<bool> owns, NamedDesktopSession session, Action renderSession, bool chatStarter = false)
    {
        if (!refresh.IsEnabled || !session.OperatorHint || visibleRoot() is not { } root
            || !owns() || !ReferenceEquals(_namedDesktopSession, session) || session.Visit.Token.IsCancellationRequested)
            return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(session.OperationToken, session.Visit.Token);
        bool OwnsSession() => !operation.IsCancellationRequested && owns() && session.OperatorHint
            && ReferenceEquals(_namedDesktopSession, session) && ReferenceEquals(visibleRoot(), root);
        bool Current() => OwnsSession() && PaRuXServerController.TryReadReviewedCoreIdentity() == session.Peer && OwnsSession();
        if (!Current()) return;
        refresh.IsEnabled = false;
        session.EmbeddingCheckActive = true;
        status.Text = T("Reviewing the local file check…", "Verifica preliminare del controllo del file locale…");
        try
        {
            var reviewed = await OwnerRecordsClient.Current.ReviewOrRunNamedEmbeddingAssetAtPeerAsync(
                session.Peer, session.Capability, null, operation.Token, chatStarter);
            if (!Current()) return;
            if (reviewed.State != CorporateNamedEmbeddingAssetCheck.Ready || reviewed.Review is not string nonce)
            {
                status.Text = reviewed.State == CorporateNamedEmbeddingAssetCheck.Busy
                    ? T("A package file check is already running.", "È già in corso un controllo del file del pacchetto.")
                    : T("The file check could not be reviewed. Check your named role again.",
                        "Impossibile verificare il controllo del file. Controlla di nuovo il tuo ruolo nominativo.");
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = chatStarter ? T("Check the configured offline Chat fallback?", "Controllare il modello di riserva offline configurato?")
                    : T("Check the packaged MiniLM model file?", "Controllare il file del modello MiniLM del pacchetto?"),
                Content = chatStarter
                    ? T("Checks the configured fallback marker and the referenced local file’s minimum size and GGUF header. It does not check your Chat selection, start a model, download files or verify package authenticity.",
                        "Controlla l’indicatore del modello di riserva configurato, la dimensione minima e l’intestazione GGUF del file locale indicato. Non controlla la selezione della chat, non avvia modelli, non scarica file e non verifica l’autenticità del pacchetto.")
                    : T("Checks only the size of the fixed local MiniLM file in this Corporate installation. Does not read file contents, start a model, download files or check the whole package.",
                    "Controlla solo le dimensioni del file MiniLM previsto da questa installazione Corporate. Non legge il contenuto, non avvia modelli, non scarica file e non verifica l’intero pacchetto."),
                PrimaryButtonText = T("Run local check", "Esegui controllo locale"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            bool showing = false;
            ContentDialogResult choice;
            // Both session and visit retirement originate on this Settings UI.
            using (operation.Token.Register(() =>
            {
                if (!showing) return;
                try { dialog.Hide(); }
                catch (InvalidOperationException) { } // WinUI may already have retired this root.
            }))
            {
                if (!Current()) return;
                showing = true;
                try { choice = await dialog.ShowAsync(); }
                finally { showing = false; }
            }
            if (!Current()) return;
            if (choice != ContentDialogResult.Primary)
            {
                status.Text = T("Local file check was not run.", "Il controllo del file locale non è stato eseguito.");
                return;
            }

            var result = await OwnerRecordsClient.Current.ReviewOrRunNamedEmbeddingAssetAtPeerAsync(
                session.Peer, session.Capability, nonce, operation.Token, chatStarter);
            if (!Current()) return;
            if (result.State is CorporateNamedEmbeddingAssetCheck.Present or CorporateNamedEmbeddingAssetCheck.Missing
                or CorporateNamedEmbeddingAssetCheck.Incomplete)
            {
                // A fixed-file receipt can arrive after this named grant was retired in Core.
                // Recheck the exact existing capability once before showing the observation.
                string active = await OwnerRecordsClient.Current.CheckOrEndNamedHumanAtPeerAsync(session.Peer,
                    CorporateNamedHumanSignIn.Status, session.Capability, operation.Token);
                if (!Current()) return;
                if (active == CorporateNamedHumanSignIn.Unavailable)
                {
                    // This is the exact peer's typed Status for this capability,
                    // not the generic file-check result or a transport failure.
                    RetireNamedDesktopSession();
                    status.Text = T("Named sign-in could not be confirmed after the check. No file result is shown.",
                        "Login nominativo non confermato dopo il controllo. Nessun esito del file è mostrato.");
                    renderSession();
                    if (owns() && !session.Visit.Token.IsCancellationRequested) refresh.IsEnabled = true;
                    return;
                }
                if (active != CorporateNamedHumanSignIn.Active) return;
            }

            status.Text = chatStarter ? DescribeNamedOfflineChatStarter(result.State) : result.State switch
            {
                CorporateNamedEmbeddingAssetCheck.Present
                    => T("Packaged MiniLM file is present and meets the minimum size. The model was not loaded.",
                        "Il file MiniLM del pacchetto è presente e raggiunge la dimensione minima. Il modello non è stato caricato."),
                CorporateNamedEmbeddingAssetCheck.Missing
                    => T("The packaged MiniLM file was not found. No other files were checked.",
                        "File MiniLM del pacchetto non trovato. Non sono stati verificati altri file."),
                CorporateNamedEmbeddingAssetCheck.Incomplete
                    => T("The packaged MiniLM file is smaller than the minimum expected size.",
                        "Il file MiniLM del pacchetto è più piccolo della dimensione minima prevista."),
                CorporateNamedEmbeddingAssetCheck.Busy
                    => T("A package file check is already running.", "È già in corso un controllo del file del pacchetto."),
                _ => T("The packaged MiniLM file could not be verified. No other locations were checked.",
                    "Impossibile verificare il file MiniLM del pacchetto. Non sono state controllate altre posizioni.")
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current())
                status.Text = T("The check could not be confirmed on the same Core. Nothing was retried.",
                    "Impossibile confermare il controllo sullo stesso Core. Nessun nuovo tentativo.");
        }
        finally
        {
            session.EmbeddingCheckActive = false;
            if (owns() && !session.Visit.Token.IsCancellationRequested && ReferenceEquals(_namedDesktopSession, session))
            {
                if (OwnsSession() && !Current())
                    status.Text = T("The local Core changed. Review the current named account before trying again.",
                        "Il Core locale è cambiato. Verifica l’account nominativo attuale prima di riprovare.");
                refresh.IsEnabled = true;
            }
        }
    }

    private static string DescribeNamedOfflineChatStarter(string state) => state switch
    {
        CorporateNamedEmbeddingAssetCheck.Present
            => T("The configured fallback and a local file with the expected size and GGUF header were observed. No model was loaded or verified for inference.",
                "Sono stati osservati il modello di riserva configurato e un file locale con dimensione minima e intestazione GGUF attese. Nessun modello è stato caricato o verificato per l’inferenza."),
        CorporateNamedEmbeddingAssetCheck.Missing
            => T("The offline fallback marker or its referenced model was not found. No other files were checked.",
                "Non è stato trovato l’indicatore del modello di riserva offline o il modello indicato. Non sono stati verificati altri file."),
        CorporateNamedEmbeddingAssetCheck.Incomplete
            => T("The fallback marker or the referenced model’s minimum size or GGUF header is invalid.",
                "L’indicatore del modello di riserva, la dimensione minima o l’intestazione GGUF del modello indicato non è valido."),
        CorporateNamedEmbeddingAssetCheck.Busy
            => T("An offline Chat fallback check is already running.", "È già in corso un controllo del modello di riserva offline."),
        _ => T("The configured offline Chat fallback could not be confirmed. No other locations were checked.",
            "Impossibile confermare il modello di riserva offline configurato. Non sono state controllate altre posizioni.")
    };

    private async Task CheckOrEndNamedSessionAsync(Button refresh, TextBlock status, Func<bool> owns,
        NamedDesktopSession session, bool end, Action renderSession)
    {
        bool SameVisit() => owns() && !session.Visit.Token.IsCancellationRequested;
        bool Exact() => SameVisit() && ReferenceEquals(_namedDesktopSession, session);
        if (!Exact() || (!refresh.IsEnabled && !(end && session.EmbeddingCheckActive))) return;
        refresh.IsEnabled = false;
        if (end)
        {
            RetireNamedDesktopSession(); // Drop the exact local grant before the one best-effort call.
            renderSession();
        }
        bool MayPresent() => end ? SameVisit() && _namedDesktopSession is null : Exact();
        try
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != session.Peer || !MayPresent())
                throw new LocalAiException("Named sign-in Core changed.");
            string outcome = await OwnerRecordsClient.Current.CheckOrEndNamedHumanAtPeerAsync(session.Peer,
                end ? CorporateNamedHumanSignIn.End : CorporateNamedHumanSignIn.Status, session.Capability, session.Visit.Token);
            if (!MayPresent()) return;
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != session.Peer)
                throw new LocalAiException("Named sign-in Core changed.");
            if (!MayPresent()) return;
            if (end)
                status.Text = T("Signed out of this named account.", "Accesso all’account nominativo terminato.");
            else if (outcome == CorporateNamedHumanSignIn.Active)
                status.Text = T("Named sign-in is still valid on this card.", "Il login nominativo è ancora valido in questa scheda.");
            else
            {
                RetireNamedDesktopSession();
                status.Text = NamedSignInUnavailable();
                renderSession();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!MayPresent()) return;
            RetireNamedDesktopSession();
            status.Text = end
                ? T("Signed out on this desktop. The same Core could not confirm; nothing was retried.",
                    "Uscita effettuata su questo desktop. Lo stesso Core non ha confermato; nessun nuovo tentativo.")
                : NamedSignInUnavailable();
            renderSession();
        }
        finally
        {
            if (SameVisit()) refresh.IsEnabled = true;
        }
    }

    private string NamedSignInUnavailable() =>
        T("Named sign-in could not be verified.", "Impossibile verificare il login nominativo.");

    private void OfferNamedSetupReadback(Button refresh, StackPanel list, TextBlock status, Func<bool> owns, Func<bool> current,
        WorkflowQueueIdentity peer, AuditReviewVisit.Read visit, bool installation)
    {
        if (!current()) return;
        list.Children.Clear();
        status.Text = T("The setup response was not confirmed. Nothing was retried.",
            "La risposta della configurazione non è stata confermata. Non è stato eseguito alcun nuovo tentativo.");
        var check = new Button { Content = T("Check current setup (read only)", "Controlla la configurazione attuale (sola lettura)") };
        AutomationProperties.SetAutomationId(check, "Settings_CorporateNamedAccounts_CheckSetup");
        list.Children.Add(check);
        check.Click += async (_, _) =>
        {
            bool OwnsCheck() => owns() && list.Children.Contains(check);
            if (!check.IsEnabled || !refresh.IsEnabled || !OwnsCheck()) return;
            if (!current())
            {
                if (OwnsCheck()) list.Children.Remove(check);
                return;
            }
            if (!OwnsCheck()) return;
            bool verified = false;
            check.IsEnabled = refresh.IsEnabled = false;
            try
            {
                var observed = await OwnerRecordsClient.Current.ReviewCorporateNamedAccountsAtPeerAsync(peer, visit.Token);
                if (!OwnsCheck() || !current() || !OwnsCheck()) return;
                // This is a new observation, never a receipt attributing
                // publication to the earlier request and never an account list.
                bool verifiedStore = observed?.State == CorporateNamedAccountReview.Reviewed;
                bool verifiedIdentity = observed?.State == CorporateNamedAccountReview.BootstrapReady;
                if (verifiedStore || installation && verifiedIdentity)
                {
                    status.Text = verifiedStore
                        ? T("The local account store is currently verified. This does not confirm the earlier request. Review local accounts to continue.",
                            "L’archivio locale degli account è ora verificato. Questo non conferma la richiesta precedente. Verifica gli account locali per proseguire.")
                        : T("The local installation identity is currently verified. This does not confirm the earlier request. Review local accounts to continue.",
                            "L’identità dell’installazione locale è ora verificata. Questo non conferma la richiesta precedente. Verifica gli account locali per proseguire.");
                    verified = true;
                }
                else
                {
                    status.Text = verifiedIdentity
                        ? T("The installation identity is verified, but the account store could not be confirmed. No setup was retried.",
                            "L’identità dell’installazione è verificata, ma l’archivio degli account non è confermato. Nessun nuovo tentativo di configurazione.")
                        : T("Current setup could not be verified. No setup was retried.",
                            "Impossibile verificare la configurazione attuale. Nessun nuovo tentativo di configurazione.");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (OwnsCheck() && current() && OwnsCheck())
                    status.Text = T("Current setup could not be verified. No setup was retried.",
                        "Impossibile verificare la configurazione attuale. Nessun nuovo tentativo di configurazione.");
            }
            finally
            {
                if (OwnsCheck())
                {
                    bool retireCheck = verified || !current();
                    if (OwnsCheck())
                    {
                        if (retireCheck) list.Children.Remove(check);
                        else check.IsEnabled = true;
                        refresh.IsEnabled = true;
                    }
                }
            }
        };
    }

    private async Task ChangeNamedAccountAccessAsync(Button refresh, Button button, StackPanel list, TextBlock status,
        Func<XamlRoot?> visibleRoot, Func<bool> owns, WorkflowQueueIdentity peer, AuditReviewVisit.Read visit,
        CorporateNamedAccountRow account, string selection, string action, Action renderSession)
    {
        bool Current() => owns() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && owns();
        if (!refresh.IsEnabled || !button.IsEnabled || account.DisplayName is not { } name
            || visibleRoot() is not { } root || !Current()) return;
        var reviewedSession = _namedDesktopSession;
        refresh.IsEnabled = button.IsEnabled = false;

        void RetireConfirmedTarget()
        {
            if (!Current() || reviewedSession is null || !ReferenceEquals(_namedDesktopSession, reviewedSession)
                || !reviewedSession.IsReviewedAccount(visit, peer, account)) return;
            // Core already advanced the target generation. Release only this
            // card's stale grant and presentation; do not send a second End.
            RetireNamedDesktopSession();
            renderSession();
        }

        string Role(string selected) => selected == CorporateNamedAccountReview.Viewer ? T("Viewer", "Lettore") : T("Operator", "Operatore");
        string Saved(bool value) => value ? T("Enabled in the store", "Abilitato nell’archivio")
            : T("Disabled in the store", "Disabilitato nell’archivio");
        bool revokeOnly = action == CorporateNamedAccountAccess.Revoke;
        bool recovering = action == CorporateNamedAccountAccess.Recover;
        bool renaming = action == CorporateNamedAccountAccess.Rename;
        string? submittedReview = null;
        string AppliedMessage() => renaming
            ? T("Account renamed and prior session authorization revoked. Review local accounts again to sign in with the new name.",
                "Account rinominato e autorizzazione delle sessioni precedenti revocata. Verifica di nuovo gli account locali per accedere con il nuovo nome.")
            : recovering
            ? T("Password replaced and prior session authorization revoked. Saved status did not change; no new sign-in was performed.",
                "Password sostituita e autorizzazione delle sessioni precedenti revocata. Lo stato salvato non cambia; non è stato effettuato un nuovo login.")
            : revokeOnly
                ? T("Prior session authorization revoked. Review local accounts again.", "Autorizzazione delle sessioni precedenti revocata. Verifica di nuovo gli account locali.")
                : T("Account access saved. No sign-in was performed. Review local accounts again.", "Ruolo e stato salvati. Non è stato effettuato un login. Verifica di nuovo gli account locali.");
        string UnconfirmedMessage() => T("The result could not be confirmed. Nothing was retried.",
            "Impossibile confermare l’esito. Non è stato eseguito alcun nuovo tentativo.");

        void OfferResultCheck()
        {
            list.Children.Clear();
            status.Text = UnconfirmedMessage();
            if (submittedReview is not { } exact || !Current()) return;
            var check = new Button { Content = T("Check result (read only)", "Verifica esito (sola lettura)") };
            AutomationProperties.SetAutomationId(check, "Settings_CorporateNamedAccounts_CheckResult");
            list.Children.Add(check);
            check.Click += async (_, _) =>
            {
                if (!check.IsEnabled || !refresh.IsEnabled || !Current()) return;
                check.IsEnabled = refresh.IsEnabled = false;
                try
                {
                    bool applied = await OwnerRecordsClient.Current.ReadNamedCorporateAccessReceiptAtPeerAsync(peer, exact, visit.Token);
                    if (!Current()) return;
                    if (applied) RetireConfirmedTarget();
                    status.Text = applied
                        ? T("Earlier request confirmed: ", "Richiesta precedente confermata: ") + AppliedMessage()
                        : UnconfirmedMessage();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (Current()) status.Text = UnconfirmedMessage();
                }
                finally
                {
                    if (owns())
                    {
                        list.Children.Remove(check);
                        refresh.IsEnabled = true;
                    }
                }
            };
        }
        string? role = null;
        bool? enabled = null;
        string? replacementName = null;
        try
        {
            if (action == CorporateNamedAccountAccess.Change)
            {
                var roles = new ComboBox { Header = T("Saved role", "Ruolo salvato") };
                roles.Items.Add(Role(CorporateNamedAccountReview.Viewer));
                roles.Items.Add(Role(CorporateNamedAccountReview.Operator));
                roles.SelectedIndex = account.Role == CorporateNamedAccountReview.Viewer ? 0 : 1;
                var flags = new ComboBox { Header = T("Saved status", "Stato salvato") };
                flags.Items.Add(Saved(false));
                flags.Items.Add(Saved(true));
                flags.SelectedIndex = account.Enabled ? 1 : 0;
                var fields = new StackPanel();
                fields.Children.Add(Line(name));
                fields.Children.Add(roles);
                fields.Children.Add(flags);
                var select = new ContentDialog
                {
                    XamlRoot = root, Title = T("Review saved account access", "Verifica accesso salvato dell’account"),
                    Content = fields, PrimaryButtonText = T("Review change", "Verifica modifica"),
                    CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
                };
                if (await select.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                if (roles.SelectedIndex is not (0 or 1) || flags.SelectedIndex is not (0 or 1)) return;
                role = roles.SelectedIndex == 0 ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator;
                enabled = flags.SelectedIndex == 1;
                if (role == account.Role && enabled == account.Enabled)
                {
                    status.Text = T("No change selected.", "Nessuna modifica selezionata.");
                    return;
                }
            }

            if (renaming)
            {
                var replacement = new TextBox { Header = T("New name used to sign in", "Nuovo nome per accedere"), MaxLength = 80, Text = name };
                var select = new ContentDialog
                {
                    XamlRoot = root, Title = T("Review account rename", "Verifica rinomina account"),
                    Content = replacement, PrimaryButtonText = T("Review change", "Verifica modifica"),
                    CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
                };
                if (await select.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                replacementName = CorporateNamedAccountEnrollment.NormalizeDisplayName(replacement.Text);
                if (replacementName is null || replacementName == name)
                {
                    status.Text = T("Enter a different valid account name.", "Inserisci un nome account valido e diverso.");
                    return;
                }
            }

            var request = new CorporateNamedAccessProposal(selection, name, account.Role, account.Enabled,
                action, role, enabled, replacementName);
            if (!Current()) return;
            var reviewed = await OwnerRecordsClient.Current.ReviewOrConfirmNamedCorporateAccessAtPeerAsync(
                peer, request, null, visit.Token);
            if (!Current()) return;
            if (reviewed.State != CorporateNamedAccountAccess.Ready || reviewed.Review is not string nonce)
            {
                list.Children.Clear();
                status.Text = reviewed.State == CorporateNamedAccountAccess.Busy
                    ? T("One account operation is in progress. Review local accounts again later.",
                        "È in corso un’operazione su un account. Verifica gli account locali più tardi.")
                    : T("This account view is no longer current. Review local accounts again.",
                        "Questa vista dell’account non è più attuale. Verifica di nuovo gli account locali.");
                return;
            }

            CorporateNamedAccountAccess? confirmed;
            if (recovering)
            {
                confirmed = await ConfirmCorporatePasswordRecoveryAsync(root, name,
                    $"{Role(account.Role)} · {Saved(account.Enabled)}", status, peer, nonce, Current, visit,
                    () => submittedReview = nonce);
                if (confirmed is null) return;
            }
            else
            {
                string detail = renaming
                    ? T("The same account keeps its password, saved role and status. Prior sessions will no longer be valid. This does not sign in the account.",
                        "Lo stesso account conserva password, ruolo e stato salvato. Le sessioni precedenti non saranno più valide. L’account non verrà autenticato.")
                    : revokeOnly
                    ? T("This invalidates prior session authorization. Saved role and status will not change. This does not sign in the account.",
                        "Verrà invalidata l’autorizzazione delle sessioni precedenti. Ruolo e stato salvati non cambieranno. L’account non viene autenticato.")
                    : T("This saves the role and status and invalidates prior session authorization. It does not sign in the account.",
                        "Verranno salvati ruolo e stato e invalidata l’autorizzazione delle sessioni precedenti. L’account non verrà autenticato.");
                string current = $"{Role(account.Role)} · {Saved(account.Enabled)}";
                string changes = renaming ? $"{current}{Environment.NewLine}→ {replacementName}" : revokeOnly ? current : $"{current}{Environment.NewLine}→ {Role(role!)} · {Saved(enabled!.Value)}";
                var confirmation = new ContentDialog
                {
                    XamlRoot = root,
                    Title = renaming ? T("Save this account name?", "Salvare questo nome account?")
                        : revokeOnly ? T("Revoke authorization for prior sessions?", "Revocare l’autorizzazione delle sessioni precedenti?")
                        : T("Save this account access change?", "Salvare questa modifica di accesso?"),
                    Content = new TextBlock { Text = string.Join(Environment.NewLine, name, changes, string.Empty, detail), TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = revokeOnly ? T("Confirm revocation", "Conferma revoca") : T("Confirm change", "Conferma modifica"),
                    CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
                };
                if (!Current() || await confirmation.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                submittedReview = nonce;
                confirmed = await OwnerRecordsClient.Current.ReviewOrConfirmNamedCorporateAccessAtPeerAsync(
                    peer, null, nonce, visit.Token);
            }
            if (!Current()) return;
            if (confirmed.State == CorporateNamedAccountSetup.Unavailable)
            {
                OfferResultCheck();
                return;
            }
            if (confirmed.State == CorporateNamedAccountAccess.Applied) RetireConfirmedTarget();
            list.Children.Clear();
            status.Text = confirmed.State switch
            {
                CorporateNamedAccountAccess.Applied => AppliedMessage(),
                CorporateNamedAccountEnrollment.InvalidPassword
                    => T("The replacement password was not accepted. Review local accounts again.", "La nuova password non è stata accettata. Verifica di nuovo gli account locali."),
                _ => T("The action was not confirmed. Review local accounts again before another action.",
                    "Azione non confermata. Verifica di nuovo gli account locali prima di procedere.")
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (renaming ? Current() : owns()) OfferResultCheck();
        }
        finally
        {
            if (owns()) refresh.IsEnabled = button.IsEnabled = true;
        }
    }

    private PasswordBox PrivateCorporatePasswordField(string label) => new()
    {
        Header = label, MaxLength = 128, PasswordRevealMode = PasswordRevealMode.Hidden
    };

    private async Task<CorporateNamedAccountAccess?> ConfirmCorporatePasswordRecoveryAsync(XamlRoot root,
        string name, string saved, TextBlock status, WorkflowQueueIdentity peer, string nonce,
        Func<bool> current, AuditReviewVisit.Read visit, Action onDispatch)
    {
        var password = PrivateCorporatePasswordField(T("Replacement password (15–128 characters)", "Nuova password (15–128 caratteri)"));
        var repeat = PrivateCorporatePasswordField(T("Repeat replacement password", "Ripeti la nuova password"));
        var fields = new StackPanel();
        fields.Children.Add(new TextBlock { Text = $"{name} · {saved}", TextWrapping = TextWrapping.Wrap });
        fields.Children.Add(new TextBlock
        {
            Text = T("Choose a new password for this account, not your own. This invalidates prior session authorization. Saved role and status do not change; this does not sign in the account.",
                "Scegli una nuova password per questo account, non la tua. Verrà invalidata l’autorizzazione delle sessioni precedenti. Ruolo e stato salvati non cambiano; l’account non viene autenticato."),
            TextWrapping = TextWrapping.Wrap
        });
        fields.Children.Add(password);
        fields.Children.Add(repeat);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("Replace this account’s password?", "Sostituire la password di questo account?"),
            Content = fields, PrimaryButtonText = T("Replace password", "Sostituisci password"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (!current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !current()) return null;
            string secret = password.Password;
            bool matches = string.Equals(secret, repeat.Password, StringComparison.Ordinal);
            password.Password = repeat.Password = string.Empty;
            if (!matches || secret.Length is < 15 or > 128)
            {
                status.Text = T("Passwords must match and be 15–128 characters. Nothing was sent.",
                    "Le password devono corrispondere e avere 15–128 caratteri. Non è stato inviato nulla.");
                return null;
            }
            if (!current()) return null;
            onDispatch();
            var confirmation = OwnerRecordsClient.Current.ConfirmNamedCorporateRecoveryAtPeerAsync(peer, nonce, secret, visit.Token);
            secret = string.Empty;
            return await confirmation;
        }
        finally
        {
            password.Password = repeat.Password = string.Empty;
        }
    }

    private async Task EnrollDisabledCorporateAccountAsync(Button refresh, Button enroll, StackPanel list, TextBlock status,
        Func<XamlRoot?> visibleRoot, Func<bool> owns, WorkflowQueueIdentity peer, AuditReviewVisit.Read visit, bool receiptSupported)
    {
        bool Current() => owns() && PaRuXServerController.TryReadReviewedCoreIdentity() == peer && owns();
        if (!refresh.IsEnabled || !enroll.IsEnabled || visibleRoot() is not { } root || !Current()) return;
        refresh.IsEnabled = enroll.IsEnabled = false;
        string? submittedReview = null;
        string CreatedMessage() => T("Disabled account created. Review local accounts to see it.",
            "Account disabilitato creato. Verifica gli account locali per vederlo.");
        string Unconfirmed() => T("Enrollment could not be confirmed. Review local accounts again; nothing was retried.",
            "Impossibile confermare la creazione. Verifica di nuovo gli account locali; non è stato eseguito alcun nuovo tentativo.");

        void OfferReceiptCheck()
        {
            list.Children.Clear();
            status.Text = Unconfirmed();
            if (!receiptSupported || submittedReview is not { } exact || !Current()) return;
            var check = new Button { Content = T("Check enrollment result (read only)", "Verifica esito creazione (sola lettura)") };
            AutomationProperties.SetAutomationId(check, "Settings_CorporateNamedAccounts_CheckEnrollment");
            list.Children.Add(check);
            check.Click += async (_, _) =>
            {
                if (!check.IsEnabled || !refresh.IsEnabled || !Current()) return;
                check.IsEnabled = refresh.IsEnabled = false;
                try
                {
                    bool created = await OwnerRecordsClient.Current.ReadDisabledCorporateEnrollmentReceiptAtPeerAsync(peer, exact, visit.Token);
                    if (Current()) status.Text = created ? CreatedMessage() : Unconfirmed();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (Current()) status.Text = Unconfirmed();
                }
                finally
                {
                    if (owns())
                    {
                        list.Children.Remove(check);
                        refresh.IsEnabled = true;
                    }
                }
            };
        }

        try
        {
            var name = new TextBox { Header = T("Display name", "Nome visualizzato"), MaxLength = 80 };
            var role = new ComboBox { Header = T("Local account role", "Ruolo dell’account locale"), SelectedIndex = 0 };
            string viewer = T("Viewer", "Lettore"), localOperator = T("Operator", "Operatore");
            role.Items.Add(viewer);
            role.Items.Add(localOperator);
            role.SelectedIndex = 0;
            var proposalFields = new StackPanel();
            proposalFields.Children.Add(name);
            proposalFields.Children.Add(role);
            var proposal = new ContentDialog
            {
                XamlRoot = root, Title = T("Review a disabled account", "Verifica un account disabilitato"),
                Content = proposalFields, PrimaryButtonText = T("Review", "Verifica"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            if (await proposal.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            string? displayName = CorporateNamedAccountEnrollment.NormalizeDisplayName(name.Text);
            name.Text = string.Empty;
            if (displayName is null || role.SelectedIndex is not (0 or 1))
            {
                status.Text = T("Use a display name of up to 80 characters without paths or addresses.",
                    "Usa un nome di massimo 80 caratteri senza percorsi o indirizzi.");
                return;
            }
            bool isViewer = role.SelectedIndex == 0;
            string wireRole = isViewer ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator;
            var review = await OwnerRecordsClient.Current.ReviewDisabledCorporateEnrollmentAtPeerAsync(
                peer, displayName, wireRole, visit.Token);
            if (!Current()) return;
            if (review.State != CorporateNamedAccountEnrollment.Ready || review.Review is not string nonce)
            {
                status.Text = review.State == CorporateNamedAccountEnrollment.Duplicate
                    ? T("This display name is already in use.", "Questo nome visualizzato è già in uso.")
                    : T("Enrollment could not be reviewed. Review local accounts again.",
                        "Impossibile verificare la creazione. Verifica di nuovo gli account locali.");
                return;
            }

            var password = PrivateCorporatePasswordField(T("Initial password (15–128 characters)", "Password iniziale (15–128 caratteri)"));
            var repeat = PrivateCorporatePasswordField(T("Repeat initial password", "Ripeti la password iniziale"));
            var credentials = new StackPanel();
            credentials.Children.Add(new TextBlock
            {
                Text = displayName + " · " + (isViewer ? viewer : localOperator),
                TextWrapping = TextWrapping.Wrap
            });
            credentials.Children.Add(new TextBlock
            {
                Text = T("Only set this account’s new password. Do not reuse your own password. This creates a disabled account and does not allow sign-in.",
                    "Imposta una nuova password per questo account. Non riutilizzare la tua. L’account sarà disabilitato e non potrà accedere."),
                TextWrapping = TextWrapping.Wrap
            });
            credentials.Children.Add(password);
            credentials.Children.Add(repeat);
            var confirm = new ContentDialog
            {
                XamlRoot = root, Title = T("Create this disabled account?", "Creare questo account disabilitato?"),
                Content = credentials, PrimaryButtonText = T("Create disabled account", "Crea account disabilitato"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            CorporateNamedAccountEnrollment result;
            try
            {
                if (!Current() || await confirm.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                string secret = password.Password;
                bool matches = string.Equals(secret, repeat.Password, StringComparison.Ordinal);
                password.Password = repeat.Password = string.Empty;
                if (!matches || secret.Length is < 15 or > 128)
                {
                    status.Text = T("Passwords must match and be 15–128 characters. Nothing was sent.",
                        "Le password devono corrispondere e avere 15–128 caratteri. Non è stato inviato nulla.");
                    return;
                }
                if (!Current()) return;
                submittedReview = nonce;
                result = await OwnerRecordsClient.Current.ConfirmDisabledCorporateEnrollmentAtPeerAsync(
                    peer, nonce, secret, visit.Token);
            }
            finally
            {
                password.Password = repeat.Password = string.Empty;
            }

            if (!Current()) return;
            if (result.State == CorporateNamedAccountSetup.Unavailable)
            {
                OfferReceiptCheck();
                return;
            }
            list.Children.Clear();
            status.Text = result.State switch
            {
                CorporateNamedAccountEnrollment.Created => CreatedMessage(),
                CorporateNamedAccountEnrollment.InvalidPassword => T("The password was not accepted. Review local accounts again.",
                    "La password non è stata accettata. Verifica di nuovo gli account locali."),
                _ => T("Enrollment was not confirmed. Review local accounts again before another action.",
                    "Creazione non confermata. Verifica di nuovo gli account locali prima di procedere.")
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) OfferReceiptCheck();
        }
        finally
        {
            if (owns()) refresh.IsEnabled = enroll.IsEnabled = true;
        }
    }

}
