using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;

namespace PaRuX.Views
{
    /// <summary>
    /// Three owner-only surfaces over Core: installed plugins (with Remove), the activity log (with a tamper check) and outbound
    /// webhooks. Core stays authoritative; these panels only show its answers and send the owner's explicit choices.
    /// </summary>
    public sealed partial class SettingsView
    {
        private bool _ownerRecordsAdded;
        private StackPanel? _installedPluginsList;
        private TextBlock? _installedPluginsStatus;
        private StackPanel? _auditList;
        private TextBlock? _auditStatus;
        private readonly AuditReviewVisit _auditVisit = new();
        private StackPanel? _auditSection;
        private StackPanel? _auditEarlierSection;
        private StackPanel? _auditEarlierPanel;
        private long _auditEarlierGeneration;
        private Button? _auditEarlierButton;
        private TextBlock? _auditEarlierStatus;
        private AuditHistoryCursor? _auditEarlierCursor;
        private WorkflowQueueIdentity? _auditEarlierPeer;
        private AuditHistoryCategory? _auditEarlierCategory;
        private string _auditEarlierUtcFilter = string.Empty;
        private Expander? _auditCategoryExpander;
        private TextBlock? _auditCategoryText;
        private AuditVerifiedCategorySummary? _auditCategorySummary;
        private Expander? _auditExactEarlierPanel;
        private TextBox? _auditExactEarlierInput;
        private Button? _auditExactEarlierButton;
        private TextBlock? _auditExactEarlierResult;
        private (AuditReviewVisit.Read Visit, WorkflowQueueIdentity Peer, AuditHistoryCursor First)? _auditExactEarlierScope;
        private long _auditExactEarlierEdit;
        private bool _auditExactEarlierPending;
        private StackPanel? _webhookList;
        private TextBlock? _webhookStatus;
        private TextBox? _webhookUrl;
        private TextBox? _webhookEvents;

        private void AddOwnerRecordsSections()
        {
            if (_ownerRecordsAdded || SettingsContentPanel == null) return;
            _ownerRecordsAdded = true;

            SettingsContentPanel.Children.Add(OwnerSection("PaRuX Platform", T("INSTALLED PLUGINS", "PLUGIN INSTALLATI"),
                T("Plugins you installed. Removing one deletes its skills and automations; it never touches anything else.",
                  "Plugin che hai installato. Rimuoverne uno elimina le sue competenze e automazioni, senza toccare altro."),
                out _installedPluginsList, out _installedPluginsStatus, "Settings_InstalledPlugins",
                (T("Refresh", "Aggiorna"), () => _ = RefreshInstalledPluginsAsync())));

            StackPanel audit = OwnerSection("Privacy & Network", T("ACTIVITY LOG", "REGISTRO ATTIVITÀ"),
                T("Security-relevant activity is stored on this PC. Standard mode can separately send selected events through webhooks you enable; Corporate does not export them. Checking the log shows up to 100 recent entries.",
                  "Le attività rilevanti per la sicurezza sono salvate su questo PC. In modalità Standard, i webhook che attivi possono inviare eventi selezionati; Corporate non li esporta. La verifica del registro mostra fino a 100 voci recenti."),
                out _auditList, out _auditStatus, "Settings_AuditLog",
                (T("Refresh", "Aggiorna"), () => _ = RefreshAuditAsync()),
                (T("Check the log is untouched", "Verifica che il registro sia intatto"), () => _ = VerifyAuditAsync()));
            // Corporate hides the ordinary Privacy cards behind a compact local-only panel; the activity log stays visible there, because
            // an administrator needs it most.
            AutomationProperties.SetAutomationId(audit, "Settings_AuditLog_Section");
            _auditSection = audit;
            audit.Unloaded += (_, _) => RetireAuditVisit();
            audit.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (audit.Visibility != Visibility.Visible) RetireAuditVisit();
            });
            Unloaded += (_, _) => RetireAuditVisit();
            RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) RetireAuditVisit();
            });
            if (CorporateMode.IsActive) AddEarlierAuditControls(audit);
            SettingsContentPanel.Children.Add(audit);
            if (_auditStatus is { } auditStatus) auditStatus.Text = AuditVisitPrompt();
            SettingsContentPanel.Children.Add(BuildRolesSection());

            // Corporate Lite is offline by construction: no webhooks and no Steam (the Core refuses them too).
            bool corporate = PaRuX.Contracts.CorporateMode.IsActive;
            if (corporate) SettingsContentPanel.Children.Add(BuildCorporateNamedAccountsSection());
            StackPanel webhooks = OwnerSection("Privacy & Network", T("WEBHOOKS", "WEBHOOK"),
                T("Send a signed message to an address you choose when something in the activity log happens. Off until you add one. An address outside your network needs the Internet switch on.",
                  "Invia un messaggio firmato a un indirizzo che scegli quando succede qualcosa nel registro. Spenti finché non ne aggiungi uno. Un indirizzo fuori dalla tua rete richiede l'interruttore Internet acceso."),
                out _webhookList, out _webhookStatus, "Settings_Webhooks",
                (T("Refresh", "Aggiorna"), () => _ = RefreshWebhooksAsync()));
            var card = (StackPanel)((Border)webhooks.Children[1]).Child;
            _webhookUrl = new TextBox { Header = T("Address", "Indirizzo"), PlaceholderText = T("http://192.168.1.20:8080/parux", "http://192.168.1.20:8080/parux") };
            _webhookEvents = new TextBox { Header = T("Events (comma separated)", "Eventi (separati da virgola)"), PlaceholderText = T("plugin., apikey.", "plugin., apikey.") };
            AutomationProperties.SetAutomationId(_webhookUrl, "Settings_Webhooks_Url_TextBox");
            AutomationProperties.SetAutomationId(_webhookEvents, "Settings_Webhooks_Events_TextBox");
            var add = new Button { Content = T("Add webhook", "Aggiungi webhook") };
            AutomationProperties.SetAutomationId(add, "Settings_Webhooks_Add_Button");
            add.Click += async (_, _) => await AddWebhookAsync();
            card.Children.Add(_webhookUrl);
            card.Children.Add(_webhookEvents);
            card.Children.Add(add);
            if (!corporate) SettingsContentPanel.Children.Add(webhooks);

            if (!corporate) SettingsContentPanel.Children.Add(BuildRemoteTunnelSection());
            if (!corporate) SettingsContentPanel.Children.Add(BuildSignInAppListSection());
            if (!corporate) SettingsContentPanel.Children.Add(BuildLogonStartupSection());
            if (!corporate) SettingsContentPanel.Children.Add(BuildSupportAppsSection());
            if (!corporate) SettingsContentPanel.Children.Add(BuildFreezeExclusionSection());
            if (!corporate) SettingsContentPanel.Children.Add(BuildPlayniteSection());

            _ = RefreshInstalledPluginsAsync();
            _ = RefreshWebhooksAsync();
        }

        private StackPanel? _rolesList;
        private TextBlock? _rolesStatus;
        private long _rolesViewRevision;
        private StackPanel? _rolesSection;
        private long _rolesExplanationGeneration;
        private readonly List<Action> _retireDeviceExplanations = new();
        private Button? _reviewUnpairedRules;
        private TextBlock? _unpairedRuleReport;

        /// <summary>Read-only access for a paired device: the owner picks, per device, between full access and looking only.</summary>
        private StackPanel BuildRolesSection()
        {
            StackPanel section = OwnerSection("Privacy & Network", T("DEVICE ACCESS", "ACCESSO DEI DISPOSITIVI"),
                T("Choose Operator, Viewer or Blocked for each paired device. Existing endpoint restrictions always apply; Corporate Viewer can read basic status only. The desktop owner cannot be assigned a device role.",
                  "Scegli Operator, Viewer o Bloccato per ogni dispositivo abbinato. Le restrizioni API restano valide; in Corporate Viewer può leggere solo lo stato di base. Il ruolo del proprietario desktop non può essere modificato."),
                out _rolesList, out _rolesStatus, "Settings_Roles",
                (T("Refresh", "Aggiorna"), () => _ = RefreshRolesAsync()));
            _rolesSection = section;
            section.Loaded += (_, _) => StartRoleVisit();
            section.Unloaded += (_, _) => EndRoleVisit();
            section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (section.Visibility == Visibility.Visible) StartRoleVisit();
                else EndRoleVisit();
            });

            void StartRoleVisit()
            {
                if (ReferenceEquals(_rolesSection, section) && section.IsLoaded
                    && section.Visibility == Visibility.Visible)
                    _ = RefreshRolesAsync();
            }

            void EndRoleVisit()
            {
                if (!ReferenceEquals(_rolesSection, section)) return;
                Interlocked.Increment(ref _rolesViewRevision);
                RetireDeviceExplanations();
                _retireDeviceExplanations.Clear();
                _rolesList?.Children.Clear();
                if (_rolesStatus is { } status) status.Text = string.Empty;
            }
            AutomationProperties.SetAutomationId(section, "Settings_Roles_Section");
            if (CorporateMode.IsActive)
            {
                section.Children.Add(BuildExpiredPairingReviewButton(section));
                AddUnpairedRuleReview(section);
                section.Children.Add(BuildUnpairedGrantBlockButton(section));
            }
            return section;
        }

        private string DescribePairedDeviceRoles(PairedDeviceRoleSummary? summary) => summary is null
            ? T("Paired-device role summary unavailable.", "Riepilogo dei ruoli dei dispositivi abbinati non disponibile.")
            : T($"Paired devices by role: Operator {summary.Operator}, Viewer {summary.Viewer}, Blocked {summary.Blocked}, expired pairing {summary.Expired}. This is not a connection check.",
                $"Dispositivi abbinati per ruolo: Operator {summary.Operator}, Viewer {summary.Viewer}, Bloccati {summary.Blocked}, abbinamento scaduto {summary.Expired}. Non è una verifica della connessione.");

        private async Task RefreshRolesAsync(string? currentNotice = null,
            CorporateExpiredGrantRevocation? reviewedExpiredBlock = null,
            CorporateActiveDeviceRoleEdit? reviewedActiveEdit = null, bool activeRoleReplyUnconfirmed = false)
        {
            if (_rolesList == null || _rolesStatus == null
                || _rolesSection is not { IsLoaded: true, Visibility: Visibility.Visible } section
                || section.XamlRoot is not XamlRoot root || !ReferenceEquals(XamlRoot, root)) return;
            long revision = Interlocked.Increment(ref _rolesViewRevision);
            // Old controls no longer represent the permission view being refreshed.
            RetireDeviceExplanations();
            _retireDeviceExplanations.Clear();
            long view = _rolesExplanationGeneration;
            bool IsCurrent() => revision == Interlocked.Read(ref _rolesViewRevision)
                && view == _rolesExplanationGeneration && section.IsLoaded && section.Visibility == Visibility.Visible
                && ReferenceEquals(_rolesSection, section) && ReferenceEquals(XamlRoot, root)
                && ReferenceEquals(section.XamlRoot, root);
            _rolesList.Children.Clear();
            _rolesStatus.Text = T("Reading device access…", "Lettura dell’accesso dei dispositivi…");
            try
            {
                RemoteAccessStatus remote = await OwnerRecordsClient.Current.RemoteStatusAsync(CancellationToken.None);
                if (!IsCurrent()) return;
                PrincipalRolePolicyStatus policy = await OwnerRecordsClient.Current.GetRolePolicyAsync(CancellationToken.None);
                if (!IsCurrent()) return;
                List<PrincipalRoleEntry> roles = await OwnerRecordsClient.Current.ListRolesAsync(CancellationToken.None);
                if (!IsCurrent()) return;
                _rolesStatus.Text = !policy.StoreHealthy
                    ? T("Role policy unreadable; remote access blocked. Restore a valid file and restart Core.",
                        "Policy ruoli illeggibile; accessi remoti bloccati. Ripristina un file valido e riavvia Core.")
                    : policy.Corporate
                        ? T("Corporate: remote principals are blocked until explicitly authorized. Viewer can read basic status only.",
                            "Corporate: accessi remoti bloccati fino ad autorizzazione esplicita. Viewer può leggere solo lo stato di base.")
                        : T("Standard: existing device permissions remain the default.", "Standard: i permessi esistenti dei dispositivi restano predefiniti.");
                if (reviewedExpiredBlock is not null && currentNotice is null)
                    currentNotice = DescribeExpiredGrantBlock(
                        reviewedExpiredBlock.ConfirmsRefreshedInventory(remote.Devices, policy, roles));
                if (reviewedActiveEdit is not null && currentNotice is null)
                    currentNotice = DescribeActiveCorporateRoleEdit(reviewedActiveEdit.IsExplicitBlockPin,
                        reviewedActiveEdit.ConfirmsRefreshedInventory(remote.Devices, policy, roles), activeRoleReplyUnconfirmed);
                if (currentNotice != null) _rolesStatus.Text = currentNotice + " " + _rolesStatus.Text;
                TextBlock? inventory = null;
                TextBlock? policyInventory = null;
                if (policy.Corporate)
                {
                    inventory = Line(DescribePairedDeviceRoles(policy.PairedDeviceRoles), 0.8);
                    AutomationProperties.SetAutomationId(inventory, "Settings_Roles_Inventory");
                    _rolesList.Children.Add(inventory);
                    policyInventory = Line(PairedDeviceInventoryText.DescribeStoredRules(policy.PairedDevicePolicy, UiText.IsItalian), 0.8);
                    AutomationProperties.SetAutomationId(policyInventory, "Settings_Roles_PolicyInventory");
                    _rolesList.Children.Add(policyInventory);
                }
                if (!PairedDeviceInventoryText.MatchesCorporateRoleInventory(remote.Devices, policy, roles))
                {
                    _rolesList.Children.Add(Line(T(
                        "The paired device list and role summary do not agree. No role controls are available until you refresh.",
                        "L’elenco dei dispositivi abbinati e il riepilogo dei ruoli non coincidono. Aggiorna per rendere disponibili i controlli dei ruoli."), 0.8));
                    return;
                }
                if (PairedDeviceInventoryText.DescribeEmptyList(remote.Devices.Count, policy.Corporate,
                    policy.PairedDeviceRoles, UiText.IsItalian) is { } emptyList)
                    _rolesList.Children.Add(Line(emptyList, 0.7));
                DateTime deviceActivityObservedUtc = DateTime.UtcNow;
                foreach (PairedDeviceInfo device in remote.Devices)
                {
                    string principal = "device:" + device.Id;
                    PrincipalRoleEntry? savedRole = roles.FirstOrDefault(r => r.PrincipalId == principal);
                    string current = policy.StoreHealthy
                        ? savedRole?.Role ?? policy.DefaultRole
                        : PrincipalRoles.Blocked;
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    string? expiry = UiText.PairedDeviceExpiryNotice(device.Expired);
                    string activity = PairedDeviceInventoryText.DescribeRecordedActivity(device, deviceActivityObservedUtc,
                        CultureInfo.CurrentCulture, UiText.IsItalian);
                    string deviceSummary = device.Name + " · " + activity + (expiry == null ? string.Empty : " · " + expiry);
                    row.Children.Add(Line(deviceSummary));
                    if (policy.Corporate && device.Expired)
                    {
                        var expiredControls = new StackPanel { Spacing = 4 };
                        Action<bool>? fenceExpiredExplanation = AddDeviceAccessExplanation(expiredControls, device, IsCurrent);
                        if (CorporateExpiredGrantRevocation.TryCreate(device, policy, savedRole) is { } reviewed)
                            expiredControls.Children.Add(BuildExpiredGrantBlockButton(device.Id, reviewed, IsCurrent,
                                fenceExpiredExplanation));
                        Grid.SetColumn(expiredControls, 1);
                        row.Children.Add(expiredControls);
                        _rolesList.Children.Add(row);
                        continue; // An expired Corporate pairing never offers an allow-grant selector.
                    }
                    var choice = new ComboBox { MinWidth = 180, IsEnabled = policy.StoreHealthy };
                    AutomationProperties.SetName(choice, T("Access for ", "Accesso per ") + device.Name);
                    if (expiry != null) AutomationProperties.SetHelpText(choice, expiry);
                    AutomationProperties.SetAutomationId(choice, "Settings_Roles_Device_" + device.Id);
                    choice.Items.Add(new ComboBoxItem { Content = T("Operator (device permissions)", "Operator (permessi dispositivo)"), Tag = PrincipalRoles.Operator });
                    choice.Items.Add(new ComboBoxItem { Content = policy.Corporate ? T("Viewer (status only)", "Viewer (solo stato)") : T("Read only", "Sola lettura"), Tag = PrincipalRoles.Viewer });
                    choice.Items.Add(new ComboBoxItem { Content = T("Blocked", "Bloccato"), Tag = PrincipalRoles.Blocked });
                    choice.SelectedIndex = current switch { PrincipalRoles.Operator => 0, PrincipalRoles.Viewer => 1, _ => 2 };
                    var controls = new StackPanel { Spacing = 4 };
                    controls.Children.Add(choice);
                    Action<bool>? fenceExplanation = policy.Corporate
                        ? AddDeviceAccessExplanation(controls, device, IsCurrent) : null;
                    Button? pinBlock = null;
                    if (LocalDeviceBlockPolicy.CanPin(policy, savedRole, device.Expired))
                    {
                        var blockButton = new Button { Content = T("Keep blocked", "Mantieni il blocco") };
                        pinBlock = blockButton;
                        AutomationProperties.SetAutomationId(blockButton, "Settings_Roles_PinBlock_" + device.Id);
                        AutomationProperties.SetHelpText(blockButton,
                            T("Save an explicit block that also applies in Standard mode.",
                                "Salva un blocco esplicito che vale anche in modalità Standard."));
                        controls.Children.Add(blockButton);
                    }
                    if (policy.Corporate)
                    {
                        var apply = new Button { Content = T("Apply selected role", "Applica il ruolo selezionato"), IsEnabled = false };
                        AutomationProperties.SetAutomationId(apply, "Settings_Roles_Apply_" + device.Id);
                        AutomationProperties.SetName(apply, T("Apply selected role for ", "Applica il ruolo selezionato per ") + device.Name);
                        AutomationProperties.SetHelpText(choice,
                            T("Selecting a role does not save it. Use Apply selected role to confirm.",
                                "La selezione non salva il ruolo. Usa Applica il ruolo selezionato per confermare."));
                        controls.Children.Insert(1, apply);
                        BindActiveCorporateRoleControls(choice, apply, pinBlock, device, policy, savedRole, IsCurrent, fenceExplanation);
                    }
                    else
                        choice.SelectionChanged += async (_, _) =>
                        {
                            if (!IsCurrent() || !choice.IsEnabled || choice.SelectedItem is not ComboBoxItem { Tag: string role }) return;
                            choice.IsEnabled = false;
                            try
                            {
                                List<PrincipalRoleEntry> savedRoles = await OwnerRecordsClient.Current.SetRoleAsync(
                                    principal, role, current, CancellationToken.None);
                                if (!IsCurrent()) return;
                                if (!LocalDeviceBlockPolicy.ConfirmsRoleChange(savedRoles, principal, role))
                                {
                                    await RefreshRolesAsync(T("Could not confirm the role change.",
                                        "Impossibile confermare la modifica del ruolo."));
                                    return;
                                }
                                current = role;
                                _rolesStatus!.Text = T("Saved.", "Salvato.");
                            }
                            catch (Exception)
                            {
                                if (!IsCurrent()) return;
                                // The request may have committed even if the reply was lost.
                                // The next view owns its own notice as well as the new role rows.
                                await RefreshRolesAsync(T("Could not confirm the role change.",
                                    "Impossibile confermare la modifica del ruolo."));
                            }
                            finally
                            {
                                if (IsCurrent())
                                {
                                    choice.IsEnabled = policy.StoreHealthy;
                                }
                            }
                        };
                    Grid.SetColumn(controls, 1);
                    row.Children.Add(controls);
                    _rolesList.Children.Add(row);
                }
            }
            catch (Exception)
            {
                if (!IsCurrent()) return;
                _rolesList.Children.Clear();
                if (reviewedExpiredBlock is not null) currentNotice = DescribeExpiredGrantBlock(false);
                if (reviewedActiveEdit is not null) currentNotice = DescribeActiveCorporateRoleEdit(reviewedActiveEdit.IsExplicitBlockPin, false);
                string failure = T("Could not read device access.", "Impossibile leggere l’accesso dei dispositivi.");
                _rolesStatus.Text = currentNotice == null ? failure : currentNotice + " " + failure;
            }
        }

        private void AddUnpairedRuleReview(StackPanel section)
        {
            var button = new Button
            {
                Content = T("Review rules without a pairing", "Rivedi le regole senza abbinamento")
            };
            var text = Line(string.Empty, 0.8);
            text.Visibility = Visibility.Collapsed;
            AutomationProperties.SetAutomationId(button, "Settings_Roles_ReviewUnpairedRules");
            AutomationProperties.SetAutomationId(text, "Settings_Roles_UnpairedRuleReport");
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            _reviewUnpairedRules = button;
            _unpairedRuleReport = text;
            section.Children.Add(button);
            section.Children.Add(text);
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled || !button.IsLoaded || section.Visibility != Visibility.Visible) return;
                long generation = _rolesExplanationGeneration;
                bool IsCurrent() => generation == _rolesExplanationGeneration && button.IsLoaded &&
                    section.Visibility == Visibility.Visible && ReferenceEquals(_reviewUnpairedRules, button);
                button.IsEnabled = false;
                text.Text = T("Checking saved rules against the local pairing registry…",
                    "Verifica delle regole salvate rispetto al registro locale degli abbinamenti…");
                text.Visibility = Visibility.Visible;
                try
                {
                    var report = await OwnerRecordsClient.Current.ReviewUnpairedDeviceRulesAsync(CancellationToken.None);
                    if (!IsCurrent()) return;
                    if (!report.IsValid()) throw new InvalidOperationException();
                    text.Text = DescribeUnpairedRuleGroup("Operator", report.Operator)
                        + "\n" + DescribeUnpairedRuleGroup("Viewer", report.Viewer)
                        + "\n" + DescribeUnpairedRuleGroup(T("Explicit block", "Blocco esplicito"), report.Blocked)
                        + "\n" + T("These rules have no matching record in the reviewed local pairing registry. They are not active connections; nothing was changed.",
                            "Queste regole non corrispondono ad alcuna voce nel registro locale verificato. Non sono connessioni attive; nulla è stato modificato.");
                }
                catch (Exception)
                {
                    if (IsCurrent()) text.Text = T("Saved rules without a pairing could not be verified. Refresh and check again.",
                        "Impossibile verificare le regole salvate senza abbinamento. Aggiorna e riprova.");
                }
                finally { if (IsCurrent()) button.IsEnabled = true; }
            };
        }

        private static string DescribeUnpairedRuleGroup(string label, CorporateUnpairedRuleGroup group)
        {
            string line = $"{label}: {group.Count}";
            if (group.EarliestConfirmedUtc is { } utc)
            {
                string date = utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                line += T($" · earliest confirmed date: {date} UTC", $" · prima data confermata: {date} UTC");
            }
            if (group.ConfirmedDates < group.Count)
                line += T($" · dates not confirmed: {group.Count - group.ConfirmedDates}",
                    $" · date non confermate: {group.Count - group.ConfirmedDates}");
            return line;
        }

        private void RetireDeviceExplanations()
        {
            _rolesExplanationGeneration++;
            foreach (Action retire in _retireDeviceExplanations) retire();
            if (_reviewUnpairedRules is { } button) button.IsEnabled = true;
            if (_unpairedRuleReport is { } report)
            {
                report.Text = string.Empty;
                report.Visibility = Visibility.Collapsed;
            }
        }

        private Action<bool>? AddDeviceAccessExplanation(StackPanel controls, PairedDeviceInfo device, Func<bool> isCurrentRow)
        {
            string id = device.Id;
            DateTime created = device.CreatedUtc;
            if (_rolesSection is not { } section || !CorporateExpiredPairingInventory.IsCanonicalIdentifier(id)
                || created == default || created.Kind != DateTimeKind.Utc) return null;
            var review = new Button { Content = T("Explain access", "Spiega l’accesso") };
            AutomationProperties.SetAutomationId(review, "Settings_Roles_ExplainDeviceAccess");
            controls.Children.Add(review);
            TextBlock? details = null;
            long rowRevision = 0;
            bool editing = false;
            void Clear()
            {
                rowRevision++;
                if (details is { } line)
                {
                    line.Text = string.Empty;
                    line.Visibility = Visibility.Collapsed;
                }
            }
            void Retire()
            {
                Clear();
                review.IsEnabled = !editing;
            }
            _retireDeviceExplanations.Add(Retire);
            review.Unloaded += (_, _) => Retire();
            review.Click += async (_, _) =>
            {
                if (!review.IsEnabled || !review.IsLoaded || !isCurrentRow()
                    || section.Visibility != Visibility.Visible) return;
                Clear();
                long expected = rowRevision, view = _rolesExplanationGeneration;
                bool IsCurrent() => expected == rowRevision && view == _rolesExplanationGeneration
                    && isCurrentRow() && review.IsLoaded && section.Visibility == Visibility.Visible;
                review.IsEnabled = false;
                var request = new CorporateDeviceAccessReview(Guid.NewGuid().ToString("N"), id, created);
                string text;
                try
                {
                    var result = await OwnerRecordsClient.Current.ReviewCorporateDeviceAsync(request, CancellationToken.None);
                    text = result.Matches(request) ? DescribeDeviceAccessReview(result) : DeviceAccessReviewUnavailable();
                }
                catch (Exception) { text = DeviceAccessReviewUnavailable(); }
                if (!IsCurrent())
                {
                    if (expected == rowRevision && isCurrentRow()) review.IsEnabled = true;
                    return;
                }
                if (details is null)
                {
                    details = Line(text, 0.8);
                    details.MaxWidth = 360;
                    controls.Children.Add(details);
                }
                details.Text = text;
                details.Visibility = Visibility.Visible;
                review.IsEnabled = true;
            };
            return editPending =>
            {
                editing = editPending;
                Retire();
            };
        }

        private static string DeviceAccessReviewUnavailable() => T(
            "This pairing or its policy could not be confirmed. Refresh Device Access to try again.",
            "Impossibile confermare l’abbinamento o la sua policy. Aggiorna Accesso dei dispositivi per riprovare.");

        private static string DescribeDeviceAccessReview(CorporateDeviceAccessExplanation result)
        {
            string policy = result.Decision switch
            {
                CorporateDevicePolicyDecision.UnreadablePolicy =>
                    T("The role policy is unreadable. Remote access is denied.", "La policy dei ruoli non è leggibile. L’accesso remoto è negato."),
                CorporateDevicePolicyDecision.DefaultBlock =>
                    T("No explicit rule. Corporate denies access by default.", "Nessuna regola esplicita. Corporate nega l’accesso per impostazione predefinita."),
                CorporateDevicePolicyDecision.ExplicitBlock =>
                    T("A saved rule explicitly blocks this pairing.", "Una regola salvata blocca esplicitamente questo abbinamento."),
                CorporateDevicePolicyDecision.ExplicitViewer =>
                    T("Saved Viewer rule: basic status only, and existing restrictions still apply.", "Regola Viewer salvata: solo lo stato di base, con le restrizioni esistenti."),
                CorporateDevicePolicyDecision.ExplicitOperator =>
                    T("Saved Operator rule: only already permitted device actions; no desktop-owner access.",
                        "Regola Operator salvata: solo le azioni già consentite al dispositivo, senza accesso da proprietario desktop."),
                _ => DeviceAccessReviewUnavailable()
            };
            string limit = result.Expired
                ? T("The recorded pairing has expired. A saved rule does not restore access. ",
                    "L’abbinamento registrato è scaduto. Una regola salvata non ripristina l’accesso. ")
                : string.Empty;
            return limit + policy + " " + T("Recorded local policy, not a connection check.",
                "Verifica della policy locale registrata, non della connessione.");
        }

        private sealed class AccessibleStackPanel : StackPanel
        {
            protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
        }

        private StackPanel OwnerSection(string category, string title, string description, out StackPanel list, out TextBlock status,
            string idPrefix, params (string Label, Action Run)[] buttons)
        {
            var section = new AccessibleStackPanel
            {
                Tag = category, Spacing = 8,
                Visibility = string.Equals(_selectedSettingsCategory, category, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed,
            };
            AutomationProperties.SetAccessibilityView(section, AccessibilityView.Control);
            AutomationProperties.SetName(section, title);
            AutomationProperties.SetAutomationId(section, idPrefix + "_Section");
            section.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 0) });
            var card = new Border { Padding = new Thickness(16), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out object? stroke) && stroke is Microsoft.UI.Xaml.Media.Brush brush)
                card.BorderBrush = brush;
            var content = new StackPanel { Spacing = 9 };
            content.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
            list = new StackPanel { Spacing = 6 };
            AutomationProperties.SetAutomationId(list, idPrefix + "_List");
            content.Children.Add(list);
            status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
            AutomationProperties.SetAutomationId(status, idPrefix + "_Status_Text");
            content.Children.Add(status);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach ((string label, Action run) in buttons)
            {
                var b = new Button { Content = label };
                Action captured = run;
                b.Click += (_, _) => captured();
                row.Children.Add(b);
            }
            content.Children.Add(row);
            card.Child = content;
            section.Children.Add(card);
            return section;
        }

        private static TextBlock Line(string text, double opacity = 1) =>
            new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = opacity };

        // ---- installed plugins ----

        private async Task RefreshInstalledPluginsAsync()
        {
            if (_installedPluginsList == null || _installedPluginsStatus == null) return;
            try
            {
                List<InstalledPluginDto> plugins = await OwnerRecordsClient.Current.ListPluginsAsync(CancellationToken.None);
                _installedPluginsList.Children.Clear();
                if (plugins.Count == 0) _installedPluginsList.Children.Add(Line(T("No plugins installed.", "Nessun plugin installato."), 0.7));
                foreach (InstalledPluginDto plugin in plugins)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    string name = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.PluginId : plugin.Name;
                    row.Children.Add(Line(name + " " + plugin.Version + (string.IsNullOrWhiteSpace(plugin.Publisher) ? "" : " · " + plugin.Publisher)));
                    var remove = new Button { Content = T("Remove", "Rimuovi") };
                    AutomationProperties.SetAutomationId(remove, "Settings_InstalledPlugins_Remove_" + plugin.PluginId);
                    InstalledPluginDto captured = plugin;
                    remove.Click += async (_, _) => await RemovePluginAsync(captured);
                    Grid.SetColumn(remove, 1);
                    row.Children.Add(remove);
                    _installedPluginsList.Children.Add(row);
                }
                _installedPluginsStatus.Text = string.Empty;
            }
            catch (Exception ex) { _installedPluginsStatus.Text = T("Could not read the plugin list: ", "Impossibile leggere l'elenco dei plugin: ") + ex.Message; }
        }

        private async Task RemovePluginAsync(InstalledPluginDto plugin)
        {
            var dialog = new ContentDialog
            {
                Title = T("Remove this plugin?", "Rimuovere questo plugin?"),
                Content = T("Its skills and automations are deleted. Your own skills, chats and files are not touched.",
                            "Le sue competenze e automazioni vengono eliminate. Le tue competenze, chat e file non vengono toccati."),
                PrimaryButtonText = T("Remove", "Rimuovi"), CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                PluginUninstallResult result = await OwnerRecordsClient.Current.UninstallPluginAsync(plugin.PluginId, plugin.Version, CancellationToken.None);
                if (_installedPluginsStatus != null) _installedPluginsStatus.Text = result.Message;
            }
            catch (Exception ex) { if (_installedPluginsStatus != null) _installedPluginsStatus.Text = T("Could not remove: ", "Impossibile rimuovere: ") + ex.Message; }
            await RefreshInstalledPluginsAsync();
            await RefreshAuditAsync();
        }

        // ---- activity log ----

        private void ShowAuditRows(IReadOnlyList<AuditEntry> entries, bool checkpointMatched = false)
        {
            if (_auditList is not { } host || _auditVisit.Current is not { } visit || !OwnsAuditVisit(visit)) return;
            host.Children.Clear();

            if (!checkpointMatched || AuditVerifiedRecentFilter.Capture(entries) is not { } projection)
            {
                AddRows(host, entries);
                return;
            }

            var filter = new ComboBox
            {
                Header = T("Category in recent verified entries", "Categoria nelle voci recenti verificate"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = projection.Categories.Count > 1 ? Visibility.Visible : Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(filter, "Settings_AuditLog_Recent_Category");
            filter.Items.Add(T("All categories", "Tutte le categorie"));
            foreach (AuditHistoryCategory category in projection.Categories)
                filter.Items.Add(AuditCategoryLabel(category));
            filter.SelectedIndex = 0;
            string entryLabel = T("Find recent entry number", "Trova numero voce recente");
            var entryNumber = new TextBox { Header = entryLabel, MaxLength = 64 };
            AutomationProperties.SetName(entryNumber, entryLabel);
            AutomationProperties.SetAutomationId(entryNumber, "Settings_AuditLog_Recent_EntryNumber");
            AutomationProperties.SetHelpText(entryNumber, T(
                "Enter the exact number shown after #, or clear this field to show all matching recent entries.",
                "Inserisci il numero esatto mostrato dopo # o cancella il campo per mostrare tutte le voci recenti corrispondenti."));
            string utcLabel = T("UTC date or range in recent entries", "Data o intervallo UTC nelle voci recenti");
            var utcDay = new TextBox { Header = utcLabel, MaxLength = 32 };
            AutomationProperties.SetName(utcDay, utcLabel);
            AutomationProperties.SetAutomationId(utcDay, "Settings_AuditLog_Recent_UtcDay");
            AutomationProperties.SetHelpText(utcDay, T(
                "Enter YYYY-MM-DD or YYYY-MM-DD..YYYY-MM-DD (inclusive). Only observed UTC times match; clear for all dates.",
                "Inserisci AAAA-MM-GG o AAAA-MM-GG..AAAA-MM-GG (estremi inclusi). Corrispondono solo le ore UTC osservate; cancella per vedere tutte le date."));
            var count = Line(string.Empty, 0.8);
            AutomationProperties.SetLiveSetting(count, AutomationLiveSetting.Polite);
            var rows = new StackPanel { Spacing = 6 };
            host.Children.Add(filter);
            host.Children.Add(entryNumber);
            host.Children.Add(utcDay);
            host.Children.Add(count);
            host.Children.Add(rows);
            var copy = new Button
            {
                Content = T("Copy visible redacted entries", "Copia voci visibili oscurate"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(copy, "Settings_AuditLog_Recent_CopyVisible");
            var copyStatus = Line(string.Empty, 0.8);
            AutomationProperties.SetLiveSetting(copyStatus, AutomationLiveSetting.Polite);
            host.Children.Add(copy);
            host.Children.Add(copyStatus);
            void ShowSelection()
            {
                if (!OwnsAuditVisit(visit) || !ReferenceEquals(_auditList, host) || !host.Children.Contains(filter)
                    || !host.Children.Contains(entryNumber) || !host.Children.Contains(utcDay)
                    || filter.SelectedIndex < 0 || filter.SelectedIndex > projection.Categories.Count) return;
                AuditHistoryCategory? selected = filter.SelectedIndex == 0 ? null : projection.Categories[filter.SelectedIndex - 1];
                var visible = projection.RowsFor(selected, entryNumber.Text, utcDay.Text);
                rows.Children.Clear();
                AddRows(rows, visible, numbered: true, showUtc: utcDay.Text.Length > 0);
                copyStatus.Text = string.Empty;
                copy.IsEnabled = projection.BuildRedactedCopy(selected, entryNumber.Text, utcDay.Text) is not null;
                count.Text = AuditReviewRowSelection.TryParse(entryNumber.Text, utcDay.Text, out _)
                    ? T($"Showing {visible.Count} of {projection.Count} recent verified entries.",
                        $"Mostrate {visible.Count} di {projection.Count} voci recenti verificate.")
                    : InvalidAuditFilters();
            }
            copy.Click += (_, _) =>
            {
                if (!OwnsAuditVisit(visit) || !host.IsLoaded || !ReferenceEquals(_auditList, host)
                    || !host.Children.Contains(copy) || !host.Children.Contains(copyStatus)
                    || !host.Children.Contains(filter) || !host.Children.Contains(entryNumber)
                    || !host.Children.Contains(utcDay) || !copy.IsEnabled
                    || filter.SelectedIndex < 0 || filter.SelectedIndex > projection.Categories.Count) return;
                AuditHistoryCategory? selected = filter.SelectedIndex == 0 ? null : projection.Categories[filter.SelectedIndex - 1];
                if (projection.BuildRedactedCopy(selected, entryNumber.Text, utcDay.Text) is not { } text) return;
                bool copied;
                try
                {
                    var data = new DataPackage();
                    data.SetText(text);
                    copied = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
                    {
                        IsAllowedInHistory = false,
                        IsRoamable = false
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    copied = false;
                }
                copyStatus.Text = copied
                    ? T("Visible redacted entries copied (UTC).", "Voci visibili oscurate copiate (UTC).")
                    : T("Could not copy the visible entries.", "Impossibile copiare le voci visibili.");
            };
            filter.SelectionChanged += (_, _) => ShowSelection();
            entryNumber.TextChanged += (_, _) => ShowSelection();
            utcDay.TextChanged += (_, _) => ShowSelection();
            ShowSelection();

            void AddRows(StackPanel container, IReadOnlyList<AuditEntry> visible, bool numbered = false, bool showUtc = false)
            {
                if (visible.Count == 0 && !numbered)
                    container.Children.Add(Line(T("Nothing recorded yet.", "Ancora nulla registrato."), 0.7));
                foreach (AuditEntry entry in visible)
                {
                    string timestamp = showUtc
                        ? AuditVerifiedPageFilter.FormatObservedUtc(entry.TimestampUtc) ?? T("UTC time unavailable", "Ora UTC non disponibile")
                        : ActivityLogReviewWindow.FormatRecentTimestamp(entry.TimestampUtc, CultureInfo.CurrentCulture, UiText.IsItalian);
                    string sequence = numbered ? FormattableString.Invariant($"#{entry.Sequence} · ") : string.Empty;
                    container.Children.Add(Line(sequence + timestamp
                        + " · " + entry.Action + (string.IsNullOrWhiteSpace(entry.Subject) ? "" : " · " + entry.Subject)
                        + (RoleAuditReviewText.Format(entry, checkpointMatched, UiText.IsItalian) is { } role
                            ? " · " + role : string.Empty), 0.9));
                }
            }
        }

        private void AddEarlierAuditControls(StackPanel section)
        {
            var button = new Button
            {
                Content = T("Review earlier verified entries", "Rivedi le voci verificate precedenti"),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(button, "Settings_AuditLog_Earlier_Button");
            _auditEarlierSection = section;
            _auditEarlierButton = button;
            _auditEarlierStatus = Line(string.Empty, 0.8);
            _auditEarlierPanel = new StackPanel { Spacing = 6 };
            _auditCategoryText = Line(string.Empty, 0.9);
            _auditCategoryExpander = new Expander
            {
                Header = T("Verified activity totals by category", "Totali delle attività verificate per categoria"),
                Content = _auditCategoryText,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(_auditCategoryExpander, "Settings_AuditLog_CategorySummary");
            AutomationProperties.SetLiveSetting(_auditCategoryText, AutomationLiveSetting.Polite);
            section.Children.Add(_auditCategoryExpander);
            section.Children.Add(button);
            section.Children.Add(_auditEarlierStatus);
            section.Children.Add(_auditEarlierPanel);
            button.Click += async (_, _) => await ReviewEarlierAuditAsync(section);
            AddExactEarlierAuditControls(section);
        }

        private void AddExactEarlierAuditControls(StackPanel section)
        {
            var input = _auditExactEarlierInput = new TextBox
            {
                Header = T("Older entry number", "Numero della voce precedente"), MaxLength = 11
            };
            var button = _auditExactEarlierButton = new Button
            {
                Content = T("Verify this entry", "Verifica questa voce"), IsEnabled = false
            };
            var result = _auditExactEarlierResult = Line(string.Empty, 0.9);
            var panel = _auditExactEarlierPanel = new Expander
            {
                Header = T("Find an older verified entry", "Trova una voce verificata precedente"),
                Visibility = Visibility.Collapsed,
                Content = new StackPanel { Spacing = 6, Children = { input, button, result } }
            };
            AutomationProperties.SetAutomationId(panel, "Settings_AuditLog_ExactEarlier");
            AutomationProperties.SetAutomationId(input, "Settings_AuditLog_ExactEarlier_Number");
            AutomationProperties.SetAutomationId(button, "Settings_AuditLog_ExactEarlier_Button");
            AutomationProperties.SetAutomationId(result, "Settings_AuditLog_ExactEarlier_Result");
            AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
            section.Children.Add(panel);
            input.TextChanged += (_, _) =>
            {
                _auditExactEarlierEdit++;
                result.Text = string.Empty;
                UpdateExactEarlierAuditButton();
            };
            panel.Collapsed += (_, _) =>
            {
                _auditExactEarlierEdit++;
                result.Text = string.Empty;
            };
            button.Click += async (_, _) => await ReviewExactEarlierAuditAsync(section);
        }

        private void UpdateExactEarlierAuditButton()
        {
            if (_auditExactEarlierButton is { } button)
                button.IsEnabled = !_auditExactEarlierPending && _auditExactEarlierScope is { } scope
                    && OwnsAuditVisit(scope.Visit)
                    && AuditExactEarlierEntry.Create(scope.First, _auditExactEarlierInput?.Text) != null;
        }

        private void SetExactEarlierAuditScope(AuditReviewVisit.Read visit, WorkflowQueueIdentity? peer, AuditHistoryCursor? first)
        {
            if (peer is null || first is null || PaRuXServerController.TryReadReviewedCoreIdentity() != peer
                || !OwnsAuditVisit(visit) || _auditExactEarlierPanel is not { IsLoaded: true } panel) return;
            _auditExactEarlierScope = (visit, peer, first);
            if (_auditExactEarlierInput is { } input)
                AutomationProperties.SetHelpText(input, T($"Enter a number from 1 to {first.BeforeSequence - 1}.",
                    $"Inserisci un numero da 1 a {first.BeforeSequence - 1}."));
            panel.Visibility = Visibility.Visible;
            UpdateExactEarlierAuditButton();
        }

        private async Task ReviewExactEarlierAuditAsync(StackPanel section)
        {
            if (_auditExactEarlierScope is not { } scope || _auditExactEarlierPending || !OwnsAuditVisit(scope.Visit)
                || !ReferenceEquals(section, _auditEarlierSection) || _auditExactEarlierButton is not { IsEnabled: true }
                || _auditExactEarlierPanel is not { IsLoaded: true, IsExpanded: true }
                || _auditExactEarlierResult is not { } result
                || AuditExactEarlierEntry.Create(scope.First, _auditExactEarlierInput?.Text) is not { } selection) return;
            long edit = _auditExactEarlierEdit;
            bool OwnsSelection() => OwnsAuditVisit(scope.Visit) && _auditExactEarlierScope == scope
                && ReferenceEquals(section, _auditEarlierSection) && edit == _auditExactEarlierEdit
                && _auditExactEarlierPanel is { IsLoaded: true, IsExpanded: true };
            bool SameCore() => PaRuXServerController.TryReadReviewedCoreIdentity() == scope.Peer;
            string Unavailable() => T("This entry was not verified. Check the local log again if Core or its checkpoint changed.",
                "La voce non è stata verificata. Verifica di nuovo il registro locale se Core o il checkpoint sono cambiati.");
            if (!SameCore())
            {
                result.Text = Unavailable();
                _auditExactEarlierScope = null;
                UpdateExactEarlierAuditButton();
                return;
            }

            _auditExactEarlierPending = true;
            UpdateExactEarlierAuditButton();
            result.Text = T("Checking this entry against the reviewed checkpoint…", "Verifica della voce sul checkpoint esaminato…");
            try
            {
                AuditVerifiedHistoryPage? page = await _auditVisit.ReadIfCurrentAsync(scope.Visit, VisibleAuditRoot,
                    ct => OwnerRecordsClient.Current.ReviewExactAuditEntryAtPeerAsync(scope.Peer, selection.Cursor, ct));
                if (!OwnsSelection()) return;
                if (!SameCore() || selection.Select(page) is not { } row)
                {
                    result.Text = Unavailable();
                    _auditExactEarlierScope = null;
                    return;
                }
                string timestamp = AuditVerifiedPageFilter.FormatObservedUtc(row.TimestampUtc)
                    ?? T("UTC time unavailable", "Ora UTC non disponibile");
                result.Text = $"#{row.Sequence} · {timestamp} · {AuditCategoryLabel(row.Category)}";
            }
            catch (AuditReadDeniedException)
            {
                if (OwnsAuditVisit(scope.Visit) && _auditExactEarlierScope == scope) ClearDeniedAuditReview();
            }
            catch (AuditReadInterruptedException)
            {
                if (!OwnsSelection()) return;
                result.Text = SameCore()
                    ? T("The local read was interrupted. Verify this entry again to retry.",
                        "La lettura locale si è interrotta. Verifica di nuovo questa voce per riprovare.")
                    : Unavailable();
                if (!SameCore()) _auditExactEarlierScope = null;
            }
            catch (Exception)
            {
                if (!OwnsSelection()) return;
                result.Text = Unavailable();
                _auditExactEarlierScope = null;
            }
            finally
            {
                if (OwnsAuditVisit(scope.Visit) && ReferenceEquals(section, _auditEarlierSection))
                {
                    _auditExactEarlierPending = false;
                    UpdateExactEarlierAuditButton();
                }
            }
        }

        private void ResetEarlierAudit()
        {
            _auditExactEarlierScope = null;
            _auditExactEarlierPending = false;
            _auditExactEarlierEdit++;
            if (_auditExactEarlierPanel is { } exactPanel) exactPanel.Visibility = Visibility.Collapsed;
            if (_auditExactEarlierInput is { } exactInput) exactInput.Text = string.Empty;
            if (_auditExactEarlierResult is { } exactResult) exactResult.Text = string.Empty;
            UpdateExactEarlierAuditButton();
            _auditEarlierGeneration++;
            _auditEarlierCursor = null;
            _auditEarlierPeer = null;
            _auditEarlierCategory = null;
            _auditEarlierUtcFilter = string.Empty;
            SetAuditCategorySummary(null);
            if (_auditEarlierButton is { } button)
            {
                button.IsEnabled = false;
                button.Visibility = Visibility.Collapsed;
            }
            if (_auditEarlierStatus is { } status) status.Text = string.Empty;
            _auditEarlierPanel?.Children.Clear();
        }

        private string AuditCategoryLabel(AuditHistoryCategory category) => category switch
        {
            AuditHistoryCategory.Access => T("Access", "Accesso"),
            AuditHistoryCategory.RoleChanged => T("Role changed", "Ruolo modificato"),
            AuditHistoryCategory.Runtime => T("Runtime", "Runtime"),
            AuditHistoryCategory.Models => T("Models", "Modelli"),
            AuditHistoryCategory.Documents => T("Documents", "Documenti"),
            AuditHistoryCategory.Automation => T("Automation", "Automazione"),
            AuditHistoryCategory.Backup => T("Backup", "Backup"),
            AuditHistoryCategory.Integrations => T("Integrations", "Integrazioni"),
            _ => T("Other events", "Altri eventi")
        };

        private void SetAuditCategorySummary(AuditVerifiedCategorySummary? summary)
        {
            _auditCategorySummary = summary;
            if (_auditCategoryExpander is not { } expander || _auditCategoryText is not { } text) return;
            if (summary is null)
            {
                text.Text = string.Empty;
                expander.IsExpanded = false;
                expander.Visibility = Visibility.Collapsed;
                return;
            }
            text.Text = T(
                $"Verified entries {summary.FirstSequence}–{summary.HeadSequence} ({summary.ReviewedCount} of {summary.HeadSequence}). Counts include only pages reviewed at this local checkpoint.",
                $"Voci verificate {summary.FirstSequence}–{summary.HeadSequence} ({summary.ReviewedCount} su {summary.HeadSequence}). I conteggi includono solo le pagine verificate in questo checkpoint locale.")
                + "\n" + string.Join("\n", summary.CategoryTotals().Select(item => $"{AuditCategoryLabel(item.Category)}: {item.Count}"));
            expander.Visibility = Visibility.Visible;
        }

        private void ShowEarlierAuditPage(StackPanel panel, AuditVerifiedPageFilter page, AuditReviewVisit.Read visit)
        {
            panel.Children.Clear();
            var categories = page.CategoriesIncluding(_auditEarlierCategory);

            var filter = new ComboBox
            {
                Header = T("Category on this page", "Categoria in questa pagina"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = categories.Count > 1 || _auditEarlierCategory is not null ? Visibility.Visible : Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(filter, "Settings_AuditLog_Earlier_Category");
            filter.Items.Add(T("All categories", "Tutte le categorie"));
            filter.SelectedIndex = 0;
            foreach (AuditHistoryCategory category in categories)
            {
                string option = AuditCategoryLabel(category);
                filter.Items.Add(option);
                if (category == _auditEarlierCategory)
                    filter.SelectedIndex = filter.Items.Count - 1;
            }
            panel.Children.Add(filter);
            string entryLabel = T("Find entry number on this page", "Trova numero voce in questa pagina");
            var entryNumber = new TextBox { Header = entryLabel, MaxLength = 64 };
            AutomationProperties.SetName(entryNumber, entryLabel);
            AutomationProperties.SetAutomationId(entryNumber, "Settings_AuditLog_Earlier_EntryNumber");
            AutomationProperties.SetHelpText(entryNumber, T(
                "Enter the exact number shown after #. Clear to show all entries in the selected category.",
                "Inserisci il numero esatto mostrato dopo #. Cancella il campo per vedere tutte le voci della categoria selezionata."));
            panel.Children.Add(entryNumber);
            string utcDayLabel = T("UTC date or range on this page", "Data o intervallo UTC in questa pagina");
            var utcDay = new TextBox { Header = utcDayLabel, MaxLength = 32, Text = _auditEarlierUtcFilter };
            AutomationProperties.SetName(utcDay, utcDayLabel);
            AutomationProperties.SetAutomationId(utcDay, "Settings_AuditLog_Earlier_UtcDay");
            AutomationProperties.SetHelpText(utcDay, T(
                "Enter YYYY-MM-DD or YYYY-MM-DD..YYYY-MM-DD (inclusive). Only observed UTC times match; clear for all dates.",
                "Inserisci AAAA-MM-GG o AAAA-MM-GG..AAAA-MM-GG (estremi inclusi). Corrispondono solo le ore UTC osservate; cancella per vedere tutte le date."));
            panel.Children.Add(utcDay);

            var count = Line(string.Empty, 0.8);
            AutomationProperties.SetLiveSetting(count, AutomationLiveSetting.Polite);
            panel.Children.Add(count);
            var rows = new StackPanel { Spacing = 6 };
            panel.Children.Add(rows);

            void ShowRows()
            {
                int index = filter.SelectedIndex;
                if (!OwnsAuditVisit(visit) || !panel.Children.Contains(filter) || index < 0 || index > categories.Count) return;
                _auditEarlierCategory = index == 0 ? null : categories[index - 1];
                var visible = page.RowsFor(_auditEarlierCategory, entryNumber.Text, utcDay.Text);
                count.Text = AuditReviewRowSelection.TryParse(entryNumber.Text, utcDay.Text, out _)
                    ? T($"Showing {visible.Count} of {page.Count} verified entries on this page.",
                        $"Mostrate {visible.Count} di {page.Count} voci verificate in questa pagina.")
                    : InvalidAuditFilters();
                rows.Children.Clear();
                foreach (AuditVerifiedHistoryRow row in visible)
                {
                    string timestamp = AuditVerifiedPageFilter.FormatObservedUtc(row.TimestampUtc)
                        ?? T("UTC time unavailable", "Ora UTC non disponibile");
                    rows.Children.Add(Line($"#{row.Sequence} · {timestamp} · {AuditCategoryLabel(row.Category)}", 0.9));
                }
            }

            var copy = new Button { Content = T("Copy visible redacted entries", "Copia voci visibili oscurate") };
            AutomationProperties.SetAutomationId(copy, "Settings_AuditLog_Earlier_CopyVisible");
            var copyStatus = Line(string.Empty, 0.8);
            AutomationProperties.SetLiveSetting(copyStatus, AutomationLiveSetting.Polite);
            panel.Children.Add(copy);
            panel.Children.Add(copyStatus);

            entryNumber.TextChanged += (_, _) => RefreshRowsAndCopy();
            utcDay.TextChanged += (_, _) => RefreshRowsAndCopy();
            filter.SelectionChanged += (_, _) => RefreshRowsAndCopy();
            copy.Click += (_, _) =>
            {
                if (!OwnsAuditVisit(visit) || !panel.IsLoaded || !ReferenceEquals(panel, _auditEarlierPanel)
                    || _auditEarlierSection is not { IsLoaded: true, Visibility: Visibility.Visible }
                    || !panel.Children.Contains(copy) || !panel.Children.Contains(filter)
                    || !panel.Children.Contains(entryNumber) || !panel.Children.Contains(utcDay) || !copy.IsEnabled
                    || filter.SelectedIndex < 0 || filter.SelectedIndex > categories.Count
                    || page.BuildRedactedCopy(_auditEarlierCategory, entryNumber.Text, utcDay.Text) is not { } text) return;
                bool copied;
                try
                {
                    var data = new DataPackage();
                    data.SetText(text);
                    copied = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
                    {
                        IsAllowedInHistory = false,
                        IsRoamable = false
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    copied = false;
                }
                copyStatus.Text = copied
                    ? T("Visible redacted entries copied (UTC).", "Voci visibili oscurate copiate (UTC).")
                    : T("Could not copy the visible entries.", "Impossibile copiare le voci visibili.");
            };

            void RefreshRowsAndCopy()
            {
                if (!OwnsAuditVisit(visit) || !ReferenceEquals(panel, _auditEarlierPanel)
                    || !panel.Children.Contains(copy) || !panel.Children.Contains(entryNumber)
                    || !panel.Children.Contains(utcDay)) return;
                // Keep the UTC range while paging this reviewed checkpoint. Exact numbers
                // remain page-local; the separate older-entry lookup does not use this filter.
                _auditEarlierUtcFilter = utcDay.Text;
                ShowRows();
                copyStatus.Text = string.Empty;
                copy.IsEnabled = filter.SelectedIndex >= 0 && filter.SelectedIndex <= categories.Count
                    && page.BuildRedactedCopy(_auditEarlierCategory, entryNumber.Text, utcDay.Text) is not null;
            }

            RefreshRowsAndCopy();
        }

        private string InvalidAuditFilters() => T("Enter a valid entry number or UTC date range.",
            "Inserisci un numero di voce o un intervallo di date UTC valido.");

        private void ShowEarlierAuditCursor(AuditHistoryCursor? cursor)
        {
            _auditEarlierCursor = cursor;
            if (_auditEarlierButton is not { } button) return;
            button.Visibility = cursor is null ? Visibility.Collapsed : Visibility.Visible;
            button.IsEnabled = cursor != null;
        }

        private string AuditVisitPrompt() =>
            T("Refresh or check the log to view entries in this visit.",
                "Aggiorna o verifica il registro per visualizzare le voci in questa visita.");

        private XamlRoot? VisibleAuditRoot() =>
            IsLoaded && Visibility == Visibility.Visible && _selectedSettingsCategory == "Privacy & Network"
            && XamlRoot is { } root && _auditSection is { IsLoaded: true, Visibility: Visibility.Visible } section
            && ReferenceEquals(root, section.XamlRoot) ? root : null;

        private bool OwnsAuditVisit(AuditReviewVisit.Read visit) => _auditVisit.Owns(visit, VisibleAuditRoot());

        private void ClearAuditRows()
        {
            ResetEarlierAudit();
            _auditList?.Children.Clear();
        }

        private void RetireAuditVisit()
        {
            _auditVisit.Retire();
            ClearAuditRows();
            if (_auditStatus is { } status) status.Text = AuditVisitPrompt();
        }

        private void ClearDeniedAuditReview()
        {
            RetireAuditVisit();
            if (_auditStatus is { } status)
                status.Text = T("Core denied this activity log request. The displayed review was cleared. The log requires desktop-owner access.",
                    "Core ha negato questa richiesta al registro attività. La revisione mostrata è stata rimossa. Il registro richiede l’accesso del proprietario desktop.");
        }

        private async Task ReviewEarlierAuditAsync(StackPanel section)
        {
            if (_auditVisit.Current is not { } visit || !OwnsAuditVisit(visit)
                || _auditEarlierCursor is not { } cursor || _auditEarlierButton is not { IsEnabled: true } button
                || !ReferenceEquals(section, _auditEarlierSection)
                || _auditEarlierStatus is not { } status || _auditEarlierPanel is not { } panel) return;
            bool IsCurrent() => OwnsAuditVisit(visit) && ReferenceEquals(section, _auditEarlierSection)
                && ReferenceEquals(cursor, _auditEarlierCursor);
            WorkflowQueueIdentity? peer = _auditEarlierPeer;
            bool SameCore() => peer is null ? !CorporateMode.IsActive
                : CorporateMode.IsActive && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
            bool CanContinue()
            {
                if (!IsCurrent()) return false;
                if (SameCore()) return true;
                ShowEarlierAuditCursor(null);
                status.Text = T("The reviewed local Core is no longer available. Check the local log again to continue.",
                    "Il Core locale verificato non è più disponibile. Verifica di nuovo il registro locale per proseguire.");
                return false;
            }

            if (!CanContinue()) return;
            button.IsEnabled = false;
            status.Text = T("Checking the exact local checkpoint again…", "Nuova verifica dello stesso checkpoint locale…");
            try
            {
                AuditVerifiedHistoryPage? page = await _auditVisit.ReadIfCurrentAsync(visit, VisibleAuditRoot,
                    ct => peer is null ? OwnerRecordsClient.Current.ReviewEarlierAuditAsync(cursor, ct)
                        : OwnerRecordsClient.Current.ReviewEarlierAuditAtPeerAsync(peer, cursor, ct));
                if (!CanContinue() || page is null) return;
                if (AuditVerifiedPageFilter.Capture(cursor, page) is not { } reviewed) throw new InvalidOperationException();
                ShowEarlierAuditPage(panel, reviewed, visit);
                status.Text = T("Earlier entries from the same verified local checkpoint. Only event categories are shown.",
                    "Voci precedenti dallo stesso checkpoint locale verificato. Sono mostrate solo le categorie degli eventi.");
                if (_auditCategorySummary?.Append(cursor, page) is { } updated)
                    SetAuditCategorySummary(updated);
                ShowEarlierAuditCursor(page.Next);
            }
            catch (AuditReadDeniedException)
            {
                if (CanContinue()) ClearDeniedAuditReview();
            }
            catch (AuditReadInterruptedException)
            {
                if (!CanContinue()) return;
                button.IsEnabled = true;
                status.Text = T("The local read was interrupted. Retry this page to verify the same checkpoint again.",
                    "La lettura locale si è interrotta. Riprova questa pagina per verificare di nuovo lo stesso checkpoint.");
            }
            catch (Exception)
            {
                if (!CanContinue()) return;
                // Keep the already reviewed latest and earlier pages. New
                // evidence never replaces them when the checkpoint is stale.
                ShowEarlierAuditCursor(null);
                status.Text = T("The earlier page could not be verified. Check the local log again to continue.",
                    "Impossibile verificare la pagina precedente. Verifica di nuovo il registro locale per proseguire.");
            }
        }

        private async Task RefreshAuditAsync()
        {
            if (_auditList == null || _auditStatus == null
                || _auditVisit.Begin(VisibleAuditRoot()) is not { } visit) return;
            ClearAuditRows();
            _auditStatus.Text = T("Reading local entries…", "Lettura delle voci locali…");
            try
            {
                var entries = await _auditVisit.ReadIfCurrentAsync(visit, VisibleAuditRoot,
                    ct => OwnerRecordsClient.Current.RecentAuditAsync(15, ct));
                if (!OwnsAuditVisit(visit) || entries is null) return;
                ShowAuditRows(entries);
                _auditStatus.Text = T("Recent entries; integrity not checked for this view.",
                    "Voci recenti; integrità non verificata per questa visualizzazione.");
            }
            catch (AuditReadDeniedException)
            {
                if (OwnsAuditVisit(visit)) ClearDeniedAuditReview();
            }
            catch (Exception)
            {
                if (!OwnsAuditVisit(visit)) return;
                _auditList.Children.Clear();
                _auditStatus.Text = T("The local log could not be read.", "Impossibile leggere il registro locale.");
            }
        }

        private async Task VerifyAuditAsync()
        {
            if (_auditList == null || _auditStatus == null
                || _auditVisit.Begin(VisibleAuditRoot()) is not { } visit) return;
            ClearAuditRows();
            long earlierGeneration = _auditEarlierGeneration;
            _auditStatus.Text = T("Checking the displayed log snapshot…", "Verifica dell’istantanea del registro…");
            try
            {
                bool corporate = CorporateMode.IsActive;
                WorkflowQueueIdentity? peer = corporate ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
                AuditReviewedSnapshot? snapshot = peer is null
                    ? await _auditVisit.ReadIfCurrentAsync(visit, VisibleAuditRoot,
                        ct => OwnerRecordsClient.Current.ReviewRecentAuditAsync(ActivityLogReviewWindow.Limit, ct))
                    : await _auditVisit.ReadIfCurrentAsync(visit, VisibleAuditRoot,
                        ct => OwnerRecordsClient.Current.ReviewRecentAuditAtPeerAsync(peer, ActivityLogReviewWindow.Limit, ct));
                if (!OwnsAuditVisit(visit) || snapshot is null) return;
                if (corporate != CorporateMode.IsActive ||
                    (peer is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != peer))
                    throw new InvalidOperationException();
                if (!ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot))
                {
                    ClearAuditRows();
                    _auditStatus.Text = T("The recent review did not match the reported log snapshot. Nothing was verified for this view.",
                        "La revisione recente non corrisponde all’istantanea del registro dichiarata. Nessuna verifica per questa visualizzazione.");
                    return;
                }
                AuditVerification v = snapshot.Verification;
                if (v.Intact) ShowAuditRows(snapshot.Recent, checkpointMatched: v.Checkpointed);
                else _auditList.Children.Clear();
                if (earlierGeneration == _auditEarlierGeneration &&
                    _auditEarlierSection is { IsLoaded: true, Visibility: Visibility.Visible })
                {
                    _auditEarlierPeer = peer;
                    AuditHistoryCursor? earlier = AuditHistoryCursor.FromLatest(snapshot);
                    ShowEarlierAuditCursor(corporate && peer is null ? null : earlier);
                    if (corporate && peer is null && earlier is not null && _auditEarlierStatus is { } earlierStatus)
                        earlierStatus.Text = T("The exact local Core could not be verified. Check the log again before reviewing older entries.",
                            "Impossibile verificare il Core locale esatto. Verifica di nuovo il registro prima di consultare le voci precedenti.");
                    SetExactEarlierAuditScope(visit, peer, _auditEarlierCursor);
                    SetAuditCategorySummary(AuditVerifiedCategorySummary.FromLatest(snapshot));
                }
                _auditStatus.Text = !v.Intact
                    ? ActivityLogReviewWindow.FailureStatus(v, UiText.IsItalian)
                    : v.Entries == 0
                        ? T("The log is empty.", "Il registro è vuoto.")
                        : v.Checkpointed
                            ? T("The displayed snapshot matches the local checkpoint.", "L’istantanea mostrata corrisponde al checkpoint locale.")
                            : T("The chain is intact, but the latest checkpoint is missing or outdated.",
                                "La catena è intatta, ma il checkpoint più recente è mancante o non aggiornato.");
                // Failure position is a reviewed numeric diagnostic, not stored text.
                if (ActivityLogReviewWindow.FailurePositionNotice(v, UiText.IsItalian) is { } mismatch)
                    _auditStatus.Text += " " + mismatch;
                if (ActivityLogReviewWindow.OmittedEntriesNotice(v, snapshot.Recent.Count, UiText.IsItalian) is { } notice)
                    _auditStatus.Text += " " + notice;
                if (v.ObservedWriteFailures > 0)
                    _auditStatus.Text += T(" Warning: " + v.ObservedWriteFailures + " writes failed during this Core session.",
                        " Attenzione: " + v.ObservedWriteFailures + " scritture non riuscite durante questa sessione di Core.");
            }
            catch (AuditReadDeniedException)
            {
                if (OwnsAuditVisit(visit)) ClearDeniedAuditReview();
            }
            catch (Exception)
            {
                if (!OwnsAuditVisit(visit)) return;
                _auditList.Children.Clear();
                _auditStatus.Text = T("An integrity review could not be verified.", "Impossibile verificare l’integrità del registro.");
            }
        }

        // ---- webhooks ----

        private async Task RefreshWebhooksAsync()
        {
            if (_webhookList == null || _webhookStatus == null) return;
            try
            {
                List<WebhookDto> hooks = await OwnerRecordsClient.Current.ListWebhooksAsync(CancellationToken.None);
                _webhookList.Children.Clear();
                if (hooks.Count == 0) _webhookList.Children.Add(Line(T("No webhooks.", "Nessun webhook."), 0.7));
                foreach (WebhookDto hook in hooks)
                {
                    var row = new StackPanel { Spacing = 4 };
                    string state = !hook.Enabled ? T("switched off after repeated failures", "spento dopo errori ripetuti")
                        : hook.LastAttemptUtc is null ? T("not used yet", "mai usato")
                        : T("last answer ", "ultima risposta ") + hook.LastStatus;
                    row.Children.Add(Line(hook.Url + " · " + string.Join(", ", hook.Events) + " · " + state));
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    var test = new Button { Content = T("Send a test", "Invia un test") };
                    var delete = new Button { Content = T("Delete", "Elimina") };
                    AutomationProperties.SetAutomationId(test, "Settings_Webhooks_Test_" + hook.Id);
                    AutomationProperties.SetAutomationId(delete, "Settings_Webhooks_Delete_" + hook.Id);
                    string id = hook.Id;
                    test.Click += async (_, _) =>
                    {
                        try { WebhookTestResult r = await OwnerRecordsClient.Current.TestWebhookAsync(id, CancellationToken.None); _webhookStatus.Text = r.Message; }
                        catch (Exception ex) { _webhookStatus.Text = ex.Message; }
                        await RefreshWebhooksAsync();
                    };
                    delete.Click += async (_, _) =>
                    {
                        try { await OwnerRecordsClient.Current.DeleteWebhookAsync(id, CancellationToken.None); _webhookStatus.Text = T("Webhook deleted.", "Webhook eliminato."); }
                        catch (Exception ex) { _webhookStatus.Text = ex.Message; }
                        await RefreshWebhooksAsync();
                    };
                    buttons.Children.Add(test);
                    buttons.Children.Add(delete);
                    row.Children.Add(buttons);
                    _webhookList.Children.Add(row);
                }
            }
            catch (Exception ex) { _webhookStatus.Text = T("Could not read the webhooks: ", "Impossibile leggere i webhook: ") + ex.Message; }
        }

        private async Task AddWebhookAsync()
        {
            if (_webhookUrl == null || _webhookEvents == null || _webhookStatus == null) return;
            try
            {
                var request = new CreateWebhookRequest
                {
                    Url = _webhookUrl.Text,
                    Events = _webhookEvents.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                };
                WebhookCreated created = await OwnerRecordsClient.Current.CreateWebhookAsync(request, CancellationToken.None);
                var secretBox = new TextBox { Text = created.Secret, IsReadOnly = true, MinWidth = 360 };
                var dialog = new ContentDialog
                {
                    Title = T("Copy the signing secret now", "Copia ora il segreto di firma"),
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            Line(T("PaRuX cannot show this secret again. Your receiver uses it to check the X-PaRuX-Signature header.",
                                   "PaRuX non può mostrare di nuovo questo segreto. Il tuo ricevitore lo usa per controllare l'intestazione X-PaRuX-Signature.")),
                            secretBox,
                        },
                    },
                    CloseButtonText = T("I copied it", "L'ho copiato"), XamlRoot = XamlRoot,
                };
                _webhookUrl.Text = string.Empty;
                _webhookEvents.Text = string.Empty;
                _webhookStatus.Text = T("Webhook added.", "Webhook aggiunto.");
                await RefreshWebhooksAsync();
                await dialog.ShowAsync();
            }
            catch (Exception ex) { _webhookStatus.Text = ex.Message; }
        }
    }
}
