using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.System;

namespace PaRuX.Views
{
    /// <summary>
    /// Ownership-aware update surface. Application upgrades are GitHub MSI major upgrades and are
    /// offered only after a detached signed manifest matches the exact release asset and the MSI
    /// bytes pass the signed size/SHA-256 check. The actual elevated handoff goes through the
    /// installed PaRuX Update Helper, which re-authenticates the envelope and copies the MSI into
    /// Program Files protected staging before Windows Installer sees it. PaRuX-managed runtimes
    /// reuse the Core's verified install/rollback pipeline; USER_MANAGED software is never mutated.
    /// </summary>
    public sealed class UpdateManagerView : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly ProgressBar _busy = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        private readonly Border _activityBar = new Border
        {
            Padding = new Thickness(16, 10, 16, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        private readonly Button _cancelButton = new Button
        {
            Content = T("Cancel", "Annulla"),
            Visibility = Visibility.Collapsed
        };
        private readonly StackPanel _app = new StackPanel { Spacing = 8 };
        private readonly StackPanel _components = new StackPanel { Spacing = 10 };
        private readonly StackPanel _models = new StackPanel { Spacing = 8 };
        private readonly UpdateManagerSession _session = new();
        private CancellationTokenSource? _operation;
        private CancellationTokenSource? _msiDownload;
        private CancellationTokenSource? _msiCacheReview;
        private CancellationTokenSource? _cancelPending;
        private string? _activeInstallId;
        private ReviewedComfyRuntimeOffer? _activeComfyOffer;

        public UpdateManagerView()
        {
            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            Content = BuildUi();
            Loaded += async (_, _) => { if (Visibility == Visibility.Visible) await RefreshAsync(); };
            RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) RetireView();
            });
            Unloaded += (_, _) =>
            {
                RetireView();
                _operation?.Cancel();
            };
        }

        private void RetireView()
        {
            _session.Hide();
            _msiDownload?.Cancel();
            _msiCacheReview?.Cancel();
        }

        public async void OnShown() => await RefreshAsync();

        private UIElement BuildUi()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            if (Application.Current.Resources.TryGetValue("PaRuXSurfaceSubtleBrush", out object? bg) && bg is Microsoft.UI.Xaml.Media.Brush bgBrush)
                _activityBar.Background = bgBrush;
            if (Application.Current.Resources.TryGetValue("PaRuXStrokeBrush", out object? border) && border is Microsoft.UI.Xaml.Media.Brush borderBrush)
                _activityBar.BorderBrush = borderBrush;

            _cancelButton.Click += async (_, _) => await CancelActiveOperationAsync();
            _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateActivityBarVisibility());

            var barInner = new StackPanel { Spacing = 6, MaxWidth = 1050, HorizontalAlignment = HorizontalAlignment.Stretch };
            barInner.Children.Add(_busy);
            var barStatusRow = new Grid { ColumnSpacing = 12 };
            barStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            barStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _status.VerticalAlignment = VerticalAlignment.Center;
            barStatusRow.Children.Add(_status);
            Grid.SetColumn(_cancelButton, 1);
            barStatusRow.Children.Add(_cancelButton);
            barInner.Children.Add(barStatusRow);
            _activityBar.Child = barInner;
            Grid.SetRow(_activityBar, 0);
            root.Children.Add(_activityBar);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            var body = new StackPanel
            {
                Spacing = 18,
                Margin = new Thickness(24),
                MaxWidth = 1050,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            scroll.Content = body;
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            var titleRow = new Grid { ColumnSpacing = 8 };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleRow.Children.Add(new TextBlock { Text = T("Update Manager", "Update Manager"), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var refresh = new Button { Content = T("Check again", "Controlla di nuovo") };
            refresh.Click += async (_, _) => await RunButtonBusyAsync(refresh, T("Checking…", "Controllo…"), RefreshAsync);
            Grid.SetColumn(refresh, 1); titleRow.Children.Add(refresh);
            body.Children.Add(titleRow);
            body.Children.Add(new TextBlock
            {
                Text = T("Review application and runtime updates. PaRuX never modifies user-managed software or replaces models without approval.", "Controlla gli aggiornamenti di applicazione e runtime. PaRuX non modifica mai il software gestito dall'utente né sostituisce i modelli senza approvazione."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });
            body.Children.Add(GuidanceUi.Intro(WorkspaceGuideIds.Updates));
            body.Children.Add(Section(T("PARUX APPLICATION", "APPLICAZIONE PARUX"), _app));
            body.Children.Add(Section(T("MANAGED RUNTIMES & COMPONENTS", "MOTORI E COMPONENTI GESTITI"), _components));
            body.Children.Add(Section(T("MODEL CONTENT", "CONTENUTI DEI MODELLI"), _models));
            return root;
        }

        // A button keeps its existing callback and tab position while the action
        // panel remeasures. The wrapped visual label also has an explicit accessible name.
        private static Button UpdateActionButton(string text)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetName(button, text);
            return button;
        }

        private async Task RefreshAsync()
        {
            if (Visibility != Visibility.Visible) return;
            if (_session.BeginRefresh() is not { } revision)
            {
                _msiCacheReview?.Cancel();
                return;
            }
            _app.Children.Clear();
            _components.Children.Clear();
            _models.Children.Clear();
            SetBusy(true, T("Checking update state…", "Controllo lo stato degli aggiornamenti…"));
            try
            {
                UpdateManagerRefreshReport? report = await UpdateManagerRefreshReport.ReadAsync(
                    () => _session.IsCurrent(revision),
                    new(() => RefreshAppAsync(revision), () =>
                    {
                        ShowReadUnavailable(_app, T("Application release could not be checked.",
                            "Non è stato possibile verificare il rilascio dell’app."));
                        AddSavedStagedUpdateReview(revision);
                    }),
                    new(() => ReadInventoryAsync(RefreshComponentsAsync), () => ShowReadUnavailable(_components,
                        T("Runtime inventory could not be read.", "Non è stato possibile leggere l’inventario dei runtime."))),
                    new(() => ReadInventoryAsync(RefreshModelsAsync), () => ShowReadUnavailable(_models,
                        T("Model inventory could not be read.", "Non è stato possibile leggere l’inventario dei modelli."))));
                if (report is not null && _session.IsCurrent(revision))
                    _status.Text = report.Summary(UiText.IsItalian);

                async Task<UpdateSectionReadState> ReadInventoryAsync(Func<object, Task> refresh)
                {
                    await refresh(revision);
                    return UpdateSectionReadState.Read;
                }
            }
            finally
            {
                if (_session.IsCurrent(revision))
                {
                    _session.EndRefresh(revision);
                    SetBusy(false);
                }
            }
        }

        private static void ShowReadUnavailable(Panel pane, string message)
        {
            pane.Children.Clear();
            pane.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        }

        private async Task<UpdateSectionReadState> RefreshAppAsync(object revision)
        {
            AppReleaseStatus release = await AppUpdateClient.Current.CheckLatestAsync(CancellationToken.None);
            if (!_session.IsCurrent(revision)) return UpdateSectionReadState.Unavailable;
            UpdateSectionReadState state = UpdateManagerRefreshReport.ReleaseState(release);
            _app.Children.Clear();
            _app.Children.Add(new TextBlock
            {
                Text = T("Installed: ", "Installata: ") + release.CurrentVersion
                    + (string.IsNullOrWhiteSpace(release.LatestVersion) ? string.Empty : T(" · Published: ", " · Pubblicata: ") + release.LatestVersion),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            _app.Children.Add(new TextBlock { Text = release.Message, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
            _app.Children.Add(new TextBlock
            {
                Text = release.SecureInstallerMessage,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = release.SecureInstallerReady ? 0.9 : 0.68
            });
            if (release.PublishedUtc.HasValue)
                _app.Children.Add(new TextBlock { Text = T("Published ", "Pubblicata ") + release.PublishedUtc.Value.ToLocalTime().ToString("g"), FontSize = 12, Opacity = 0.68 });

            var actions = new MediaOutputActionPanel();
            TextBlock? stagedStatus = null;
            if (state == UpdateSectionReadState.Read && ReviewedMsiUpdate.Capture(release) is { } reviewed)
            {
                var install = UpdateActionButton(T("Download & install verified MSI", "Scarica e installa l'MSI verificato"));
                install.Click += async (_, _) => await RunReviewedActionAsync(revision, action => InstallAppUpdateAsync(reviewed, action));
                actions.Children.Add(install);
                stagedStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
                var evidence = stagedStatus;
                var checkStaged = UpdateActionButton(T("Check staged update files", "Controlla i file di aggiornamento preparati"));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(checkStaged, "UpdateManager_CheckStagedMsi_Button");
                string? recoveryRoot = null;
                var recover = UpdateActionButton(T("Recover the local signed envelope…", "Recupera la busta firmata locale…"));
                recover.Visibility = Visibility.Collapsed;
                void ArmRecovery(string? observedRoot)
                {
                    recoveryRoot = AppUpdateClient.CanReviewSavedStagedEnvelope ? observedRoot : null;
                    recover.Visibility = recoveryRoot is null ? Visibility.Collapsed : Visibility.Visible;
                }
                checkStaged.Click += async (_, _) => await RunReviewedActionAsync(revision,
                    action => CheckStagedUpdateAsync(reviewed, action, checkStaged, evidence, ArmRecovery));
                recover.Click += async (_, _) =>
                {
                    if (recoveryRoot is not { } exactRoot) return;
                    await RunReviewedActionAsync(revision,
                        action => RecoverStagedUpdateAsync(reviewed, exactRoot, action, recover, evidence, ArmRecovery));
                };
                actions.Children.Add(checkStaged);
                actions.Children.Add(recover);
            }
            if (state == UpdateSectionReadState.Read && release.UpdateAvailable && Uri.TryCreate(release.ReleaseUrl, UriKind.Absolute, out Uri? releaseUri))
            {
                var open = UpdateActionButton(T("Review GitHub Release", "Vedi la GitHub Release"));
                open.Click += async (_, _) => await Launcher.LaunchUriAsync(releaseUri);
                actions.Children.Add(open);
            }
            if (actions.Children.Count > 0) _app.Children.Add(actions);
            if (stagedStatus is not null) _app.Children.Add(stagedStatus);

            // Store edition: no MSI/GitHub self-update story to explain; the Store owns app updates.
            if (!PaRuX.Contracts.PackageIdentity.AllowsInAppSelfUpdate) return state;

            _app.Children.Add(new TextBlock
            {
                Text = T("Security boundary: a trusted in-app upgrade requires the detached PaRuX release signature, an exact GitHub version/asset match and MSI SHA-256 verification. After UAC, the installed Update Helper independently re-verifies that same signed envelope, copies the MSI into Program Files protected staging, verifies the protected copy again, waits for PaRuX to exit, and only then starts Windows Installer. Project/model/runtime state lives outside Program Files and is not part of the MSI replacement.", "Confine di sicurezza: un aggiornamento attendibile in-app richiede la firma di rilascio PaRuX separata, una corrispondenza esatta di versione/asset su GitHub e la verifica SHA-256 dell'MSI. Dopo l'UAC, l'Update Helper installato riverifica in modo indipendente la stessa busta firmata, copia l'MSI nella staging protetta di Program Files, verifica di nuovo la copia protetta, attende che PaRuX esca e solo allora avvia Windows Installer. I dati di progetti, modelli ed esecuzioni restano fuori dalla cartella di installazione dell'MSI."),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.68
            });
            AddSavedStagedUpdateReview(revision);
            return state;
        }

        private void AddSavedStagedUpdateReview(object revision)
        {
            if (!AppUpdateClient.CanReviewSavedStagedEnvelope || !_session.IsCurrent(revision)) return;
            var caption = new TextBlock
            {
                Text = T("Offline, you can verify a signed envelope already saved under PaRuX data > updates > app. This does not check for a newer release or install anything.",
                    "Offline puoi verificare una busta firmata già salvata in PaRuX data > updates > app. Il controllo non cerca versioni più recenti e non installa nulla."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.78
            };
            var read = new Button { Content = T("Verify a saved staged update…", "Verifica un aggiornamento già preparato…") };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(read, "UpdateManager_VerifySavedStaged_Button");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            read.Click += async (_, _) => await RunReviewedActionAsync(revision,
                action => VerifySavedStagedUpdateAsync(action, read, status));
            _app.Children.Add(caption);
            _app.Children.Add(read);
            _app.Children.Add(status);
        }

        private async Task VerifySavedStagedUpdateAsync(UpdateManagerSession.ActionLease action, Button button, TextBlock result)
        {
            var root = XamlRoot;
            string? dataRoot = PaRuXDataRoot.ReadResolvedPath();
            bool Owns() => _session.IsCurrent(action) && !App.IsShuttingDown && root is not null
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(button.XamlRoot, root)
                && ReferenceEquals(result.XamlRoot, root) && AppUpdateClient.CanReviewSavedStagedEnvelope
                && dataRoot is not null
                && string.Equals(dataRoot, PaRuXDataRoot.ReadResolvedPath(), StringComparison.Ordinal);

            if (!Owns() || !button.IsEnabled || App.MainWin is not { } window) return;
            using var check = new CancellationTokenSource();
            _msiCacheReview = check;
            CancellationToken ct = check.Token;
            bool Current() => Owns() && !ct.IsCancellationRequested && ReferenceEquals(_msiCacheReview, check);
            button.IsEnabled = false;
            result.Text = string.Empty;
            string unconfirmed = T("The selected staged update could not be confirmed. Nothing was changed.",
                "Impossibile confermare l’aggiornamento preparato selezionato. Nessun file è stato modificato.");

            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                    { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add(".json");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                var selected = await picker.PickSingleFileAsync();
                if (!Current() || selected?.Path is not { Length: > 0 } selectedPath) return;
                result.Text = T("Verifying only the selected local update…", "Verifica del solo aggiornamento locale selezionato…");
                var verified = await AppUpdateClient.Current.CheckSelectedSavedStagedEnvelopeAsync(selectedPath, dataRoot!, ct);
                if (!Current()) return;
                result.Text = SavedStagedCaption(verified, unconfirmed);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (Current()) result.Text = unconfirmed;
            }
            finally
            {
                if (ReferenceEquals(_msiCacheReview, check)) _msiCacheReview = null;
                if (Owns()) button.IsEnabled = true;
            }
        }

        private static string SavedStagedCaption(SavedStagedMsiReview verified, string unconfirmed) => verified.State switch
        {
            SavedStagedMsiState.OutsideCache => T("Choose an exact saved envelope inside the PaRuX update cache. The selected file was not read.",
                "Seleziona una busta esatta nella cache degli aggiornamenti PaRuX. Il file selezionato non è stato letto."),
            SavedStagedMsiState.EnvelopeMissing => T("The selected staged envelope is no longer present.",
                "La busta preparata selezionata non è più presente."),
            SavedStagedMsiState.NotNewer => T("Signed cached version ", "Versione firmata in cache ") + verified.Version
                + T(" is not newer than this installation. The MSI was not checked.", " non è più recente di questa installazione. L’MSI non è stato controllato."),
            SavedStagedMsiState.EnvelopeOnly => T("Signed cached version ", "Versione firmata in cache ") + verified.Version
                + T(": envelope verified, matching MSI absent.", ": busta verificata, MSI corrispondente assente."),
            SavedStagedMsiState.PackageMismatch => StagedPackageMismatchCaption(),
            SavedStagedMsiState.VerifiedPair => T("Signed cached version ", "Versione firmata in cache ") + verified.Version
                + T(": exact staged MSI and envelope verified offline. This is not a latest-release check or approval to install.",
                    ": MSI e busta preparati verificati offline. Non è una verifica dell’ultima versione né un’approvazione all’installazione."),
            _ => unconfirmed
        };

        private static string StagedPackageMismatchCaption() => T(
            "The cached MSI does not match the signed release’s size or checksum. Do not install this copy. No files were changed.",
            "La dimensione o l’impronta dell’MSI in cache non corrisponde al rilascio firmato. Non installare questa copia. Nessun file è stato modificato.");

        private static string StagedEnvelopeMismatchCaption() => T(
            "The cached envelope does not match the reviewed signed release. Do not use this cached copy. No files were changed.",
            "La busta in cache non corrisponde al rilascio firmato esaminato. Non usare questa copia in cache. Nessun file è stato modificato.");

        private async Task RunReviewedActionAsync(object revision, Func<UpdateManagerSession.ActionLease, Task> run)
        {
            if (_session.BeginAction(revision) is not { } action) return;
            try { await run(action); }
            catch (Exception ex)
            {
                if (_session.IsCurrent(action))
                    _status.Text = T("Update action did not complete: ", "Operazione di aggiornamento non completata: ") + ex.Message;
            }
            finally
            {
                SetBusy(false);
                if (_session.EndAction(action)) await RefreshAsync();
            }
        }

        private async Task CheckStagedUpdateAsync(ReviewedMsiUpdate reviewed, UpdateManagerSession.ActionLease action,
            Button button, TextBlock result, Action<string?> armRecovery)
        {
            var root = XamlRoot;
            string? dataRoot = PaRuXDataRoot.ReadResolvedPath();
            bool OwnsCard() => _session.IsCurrent(action) && !App.IsShuttingDown && root is not null
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(button.XamlRoot, root)
                && ReferenceEquals(result.XamlRoot, root);
            bool OwnsCache() => OwnsCard() && string.Equals(dataRoot, PaRuXDataRoot.ReadResolvedPath(), StringComparison.Ordinal);
            if (!OwnsCache() || !button.IsEnabled) return;
            using var check = new CancellationTokenSource();
            _msiCacheReview = check;
            CancellationToken ct = check.Token;
            button.IsEnabled = false;
            armRecovery(null);
            result.Text = T("Checking local update files only…", "Controllo dei soli file di aggiornamento locali…");
            string unconfirmed = T("The staged update files could not be confirmed. This check did not change any files.",
                "Impossibile confermare i file di aggiornamento preparati. Il controllo non ha modificato alcun file.");
            try
            {
                var state = await AppUpdateClient.Current.CheckStagedUpdateAsync(reviewed.ToDownloadRequest(), dataRoot, ct);
                if (!OwnsCache() || ct.IsCancellationRequested || _msiCacheReview != check) return;
                if (state == StagedMsiReviewState.VerifiedMsiOnly) armRecovery(dataRoot);
                result.Text = state switch
                {
                    StagedMsiReviewState.VerifiedPair => T("The staged MSI and its exact signed envelope were verified. A future install still requires fresh verification and approval.",
                        "L’MSI preparato e la sua busta firmata esatta sono stati verificati. L’installazione richiederà comunque una nuova verifica e approvazione."),
                    StagedMsiReviewState.VerifiedMsiOnly => T("The staged MSI was verified, but its exact signed envelope is not staged.",
                        "L’MSI preparato è stato verificato, ma la sua busta firmata esatta non è stata preparata."),
                    StagedMsiReviewState.ExactEnvelopeOnly => T("The exact signed envelope is staged, but its MSI is not staged.",
                        "La busta firmata esatta è stata preparata, ma l’MSI non è stato preparato."),
                    StagedMsiReviewState.PackageMismatch => StagedPackageMismatchCaption(),
                    StagedMsiReviewState.EnvelopeMismatch => StagedEnvelopeMismatchCaption(),
                    StagedMsiReviewState.NothingStaged => T("No staged files were found for this exact update.",
                        "Nessun file preparato trovato per questo aggiornamento esatto."),
                    _ => unconfirmed
                };
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (OwnsCache() && !ct.IsCancellationRequested && _msiCacheReview == check) result.Text = unconfirmed;
            }
            finally
            {
                if (_msiCacheReview == check) _msiCacheReview = null;
                if (OwnsCard())
                {
                    if (!OwnsCache()) result.Text = string.Empty;
                    button.IsEnabled = true;
                }
            }
        }

        private async Task RecoverStagedUpdateAsync(ReviewedMsiUpdate reviewed, string dataRoot,
            UpdateManagerSession.ActionLease action, Button button, TextBlock result, Action<string?> armRecovery)
        {
            var root = XamlRoot;
            bool Owns() => _session.IsCurrent(action) && !App.IsShuttingDown && root is not null
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(button.XamlRoot, root)
                && ReferenceEquals(result.XamlRoot, root) && AppUpdateClient.CanReviewSavedStagedEnvelope
                && string.Equals(dataRoot, PaRuXDataRoot.ReadResolvedPath(), StringComparison.Ordinal);
            if (!Owns() || !button.IsEnabled) return;
            using var recovery = new CancellationTokenSource();
            _msiCacheReview = recovery;
            CancellationToken ct = recovery.Token;
            bool Current() => Owns() && !ct.IsCancellationRequested && ReferenceEquals(_msiCacheReview, recovery);
            button.IsEnabled = false;
            try
            {
                var confirm = new ContentDialog
                {
                    Title = T("Recover the signed envelope only?", "Recuperare soltanto la busta firmata?"),
                    Content = T("PaRuX will recheck the existing local MSI for this reviewed version and save only its exact signed envelope. No files are downloaded or replaced. PaRuX will not install anything or request administrator approval.",
                        "PaRuX ricontrollerà l’MSI locale della versione esaminata e salverà soltanto la sua busta firmata esatta. Non verrà scaricato o sostituito alcun file. PaRuX non installerà nulla e non chiederà l’approvazione dell’amministratore."),
                    PrimaryButtonText = T("Recover envelope", "Recupera busta"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                armRecovery(null);
                result.Text = T("Rechecking the existing update…", "Nuova verifica dell’aggiornamento esistente…");
                bool verified = await AppUpdateClient.Current.RecoverReviewedStagedEnvelopeAsync(reviewed, dataRoot, ct);
                if (Current())
                    result.Text = verified
                        ? T("The exact local MSI and signed envelope are now verified for offline review. Nothing was installed.",
                            "L’MSI locale e la busta firmata esatti sono verificati per la revisione offline. Non è stato installato nulla.")
                        : RecoveryUnconfirmed();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (Current()) result.Text = RecoveryUnconfirmed();
            }
            finally
            {
                if (ReferenceEquals(_msiCacheReview, recovery)) _msiCacheReview = null;
                if (Owns()) button.IsEnabled = true;
            }

            static string RecoveryUnconfirmed() => T("Recovery could not be confirmed. Check the staged update files again before any further action.",
                "Impossibile confermare il recupero. Ricontrolla i file di aggiornamento preparati prima di procedere.");
        }

        private async Task InstallAppUpdateAsync(ReviewedMsiUpdate reviewed, UpdateManagerSession.ActionLease action)
        {
            var confirmation = new StackPanel { Spacing = 8 };
            confirmation.Children.Add(new TextBlock
            {
                Text = T("PaRuX ", "PaRuX ") + reviewed.Version + T(" will use the exact signed GitHub Release asset. A previously staged copy is reused only after fresh verification. Its signed envelope and MSI hash are checked before elevation and independently checked again by the installed Update Helper after UAC.", " userà l’asset firmato esatto della GitHub Release. Una copia già preparata viene riusata solo dopo una nuova verifica. La busta firmata e l'hash dell'MSI vengono controllati prima dell'elevazione e controllati di nuovo in modo indipendente dall'Update Helper installato dopo l'UAC."),
                TextWrapping = TextWrapping.Wrap
            });
            confirmation.Children.Add(new TextBlock
            {
                Text = T("Windows will request administrator approval for PaRuX Update Helper. The helper stages the verified MSI under Program Files, starts Windows Installer only from that protected copy, and waits for this PaRuX process to close before the Major Upgrade begins. Your Projects, models, settings, runtime data and generated files are outside the MSI install directory and are not intentionally removed by this upgrade.", "Windows chiederà l'approvazione dell'amministratore per PaRuX Update Helper. L'helper prepara l'MSI verificato in Program Files, avvia Windows Installer solo da quella copia protetta e attende la chiusura di questo processo PaRuX prima dell'aggiornamento maggiore. Progetti, modelli, impostazioni, dati dei runtime e file generati si trovano fuori dalla cartella di installazione dell'MSI e non vengono rimossi intenzionalmente da questo aggiornamento."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75
            });

            var dialog = new ContentDialog
            {
                Title = T("Install verified PaRuX update?", "Installare l'aggiornamento verificato di PaRuX?"),
                Content = confirmation,
                PrimaryButtonText = T("Download, verify & install", "Scarica, verifica e installa"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_session.AcceptConsent(action)) return;

            var reviewRoot = XamlRoot;
            MsiHandoffObservation handoff = MsiHandoffObservation.NotDispatched;
            void Report(MsiHandoffObservation value)
            {
                if (reviewRoot is not null && ReferenceEquals(XamlRoot, reviewRoot) && _session.IsCurrent(action))
                    _status.Text = MsiHandoffPresentation.Caption(value, UiText.IsItalian);
            }

            AppReleaseStatus release = reviewed.ToDownloadRequest();
            using var download = new CancellationTokenSource();
            _operation = _msiDownload = download;
            CancellationToken ct = download.Token;
            SetBusy(true, T("Preparing the verified PaRuX MSI…", "Preparazione dell’MSI verificato di PaRuX…"));

            try
            {
                var progress = new Progress<AppUpdateDownloadProgress>(p =>
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_session.IsCurrent(action) || _msiDownload != download || ct.IsCancellationRequested) return;
                        var presentation = InstallProgressPresenter.Present(p.BytesDownloaded, p.TotalBytes, "downloading", prefix: "Downloading PaRuX MSI");
                        _busy.IsIndeterminate = presentation.IsIndeterminate;
                        if (presentation.Fraction.HasValue)
                        {
                            _busy.Minimum = 0;
                            _busy.Maximum = 1;
                            _busy.Value = presentation.Fraction.Value;
                        }
                        _status.Text = presentation.FullText;
                    });
                });

                string msiPath = await AppUpdateClient.Current.DownloadVerifiedMsiAsync(release, progress, ct);
                ct.ThrowIfCancellationRequested();
                if (!_session.IsCurrent(action)) return;
                string envelopePath = await AppUpdateClient.Current.PersistVerifiedEnvelopeForHandoffAsync(release, msiPath, ct);
                ct.ThrowIfCancellationRequested();
                if (!_session.IsCurrent(action)) return;

                string helperPath = AppUpdateInstallBoundary.ResolveProtectedHelperPath();

                _status.Text = T("MSI + signed envelope verified. Requesting protected updater elevation…", "MSI e busta firmata verificati. Richiesta di elevazione protetta dell'updater…");
                var helperInfo = new ProcessStartInfo
                {
                    FileName = helperPath,
                    UseShellExecute = true, // parux:shell-execute-reviewed: Verb="runas" UAC elevation requires it; helperPath is the app's own verified install path, checked above.
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(helperPath) ?? AppContext.BaseDirectory
                };
                helperInfo.ArgumentList.Add("--msi");
                helperInfo.ArgumentList.Add(msiPath);
                helperInfo.ArgumentList.Add("--envelope");
                helperInfo.ArgumentList.Add(envelopePath);
                helperInfo.ArgumentList.Add("--wait-pid");
                helperInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

                // After this boundary, cancellation only hides a view; it cannot undo elevation.
                _operation = _msiDownload = null;
                SetBusy(true);
                ct.ThrowIfCancellationRequested();
                if (!_session.IsCurrent(action)) return;
                // From the start call onward, failure to observe a receipt is not
                // proof that the elevation or protected worker did not run.
                handoff = MsiHandoffObservation.Unconfirmed;
                Process? started;
                try { started = Process.Start(helperInfo); }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    Report(MsiHandoffObservation.ApprovalCancelled);
                    return;
                }
                using Process? bootstrap = started;
                if (bootstrap is null)
                {
                    Report(handoff);
                    return;
                }

                // Do not cancel this wait after UAC has been approved. Exit code 0 means an elevated
                // worker has already copied and re-verified the update under protected Program Files
                // staging and is waiting for this exact Desktop PID to terminate.
                await bootstrap.WaitForExitAsync();
                if (bootstrap.ExitCode != 0)
                {
                    Report(handoff);
                    return;
                }

                handoff = MsiHandoffObservation.ProtectedHandoffAccepted;
                Report(handoff);
                global::PaRuX.App.ExitApplication();
            }
            catch (OperationCanceledException) when (handoff == MsiHandoffObservation.NotDispatched)
            {
                Report(MsiHandoffObservation.PreparationCancelled);
            }
            catch (Exception)
            {
                Report(handoff);
            }
            finally
            {
                if (_operation == download) _operation = null;
                if (_msiDownload == download) _msiDownload = null;
            }
        }

        private async Task RefreshComponentsAsync(object revision)
        {
            List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(CancellationToken.None);
            if (!_session.IsCurrent(revision)) return;
            RenderComponents(revision, components);
        }

        private void RenderComponents(object revision, List<ComponentStatus> components)
        {
            _components.Children.Clear();
            foreach (ComponentStatus component in components)
            {
                var card = new Border { Padding = new Thickness(12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9) };
                var body = new StackPanel { Spacing = 5 };
                card.Child = body;
                body.Children.Add(new TextBlock
                {
                    Text = component.DisplayName + " · " + Ownership(component.Ownership),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                body.Children.Add(new TextBlock
                {
                    Text = (component.Detected ? component.Health : component.Skipped ? T("skipped", "saltato") : T("not configured", "non configurato"))
                        + (string.IsNullOrWhiteSpace(component.Version) ? string.Empty : " · " + component.Version)
                        + T(" · validation ", " · validazione ") + component.ValidationStatus,
                    FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.72
                });

                string? backend = Backend(component.Id);
                if (component.Ownership == ComponentOwnership.PARUX_MANAGED && backend != null)
                {
                    var actions = new MediaOutputActionPanel();
                    var update = UpdateActionButton(T("Check / update…", "Controlla / aggiorna…"));
                    update.Click += async (_, _) => await RunButtonBusyAsync(update, T("Checking…", "Controllo…"), () => RunReviewedActionAsync(revision, action => CheckRuntimeBuildsAsync(component, backend, action)));
                    if (PaRuX.Contracts.StoreEditionPolicy.AllowsExecutableDownloads) actions.Children.Add(update);
                    if (component.Actions.Contains("rollback"))
                    {
                        var rollback = UpdateActionButton(T("Rollback…", "Ripristina la versione precedente…"));
                        rollback.Click += async (_, _) => await RunButtonBusyAsync(rollback, T("Checking…", "Controllo…"), () => RunReviewedActionAsync(revision, action => RollbackAsync(component, backend, action)));
                        actions.Children.Add(rollback);
                    }
                    body.Children.Add(actions);
                }
                else if (component.Ownership == ComponentOwnership.USER_MANAGED)
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = T("Managed by you. PaRuX can use/validate this location but Update Manager will not modify it.", "Gestito da te. PaRuX può usare/convalidare questa posizione ma Update Manager non la modificherà."),
                        FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.68
                    });
                }
                else if (component.Ownership == ComponentOwnership.SYSTEM_DETECTED)
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = T("System-detected dependency. Update it through the operating system or its own package source.", "Dipendenza rilevata dal sistema. Aggiornala tramite il sistema operativo o la sua fonte di pacchetti."),
                        FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.68
                    });
                }
                _components.Children.Add(card);
            }
        }

        private async Task CheckRuntimeBuildsAsync(ComponentStatus component, string backend, UpdateManagerSession.ActionLease action)
        {
            try
            {
                SetBusy(true, "Loading verified builds for " + component.DisplayName + "…");
                bool comfy = backend == ReviewedComfyRuntimeProtocol.Backend;
                var options = new List<(string Label, bool Recommended, bool Installed, object Value)>();
                if (comfy)
                {
                    var offers = await RuntimeManagerClient.Current.GetReviewedComfyBuildsAsync(CancellationToken.None);
                    if (!_session.IsCurrent(action)) return;
                    options.AddRange(offers.Select(offer => (offer.Label, offer.Recommended, offer.InstalledLocally, (object)offer)));
                    if (options.Count == 0) throw new InvalidOperationException(T(
                        "No exact ComfyUI variant is available for review. The current Core did not confirm a supported offer.",
                        "Nessuna variante ComfyUI esatta è disponibile. Il Core corrente non ha confermato un’offerta supportata."));
                }
                else
                {
                    List<RuntimeBuildOption> available = await RuntimeManagerClient.Current.GetAvailableBuildsAsync(backend, CancellationToken.None);
                    if (!_session.IsCurrent(action)) return;
                    options.AddRange(available.Select(build => (build.Tag
                        + (string.IsNullOrWhiteSpace(build.Variant) ? string.Empty : " / " + build.Variant),
                        build.Recommended, build.InstalledLocally, (object)build)));
                }
                if (options.Count == 0) throw new InvalidOperationException("No compatible verified build is currently advertised.");

                var combo = new ComboBox { MinWidth = 560 };
                foreach (var option in options)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = option.Label + (option.Recommended ? T(" · recommended", " · consigliato") : string.Empty)
                            + (option.Installed ? T(" · already installed", " · già installato") : string.Empty),
                        Tag = option.Value
                    });
                }
                int recommended = options.FindIndex(x => x.Recommended);
                combo.SelectedIndex = recommended >= 0 ? recommended : 0;
                var dialog = new ContentDialog
                {
                    Title = T("Install / update ", "Installa / aggiorna ") + component.DisplayName,
                    Content = combo,
                    PrimaryButtonText = T("Install selected build", "Installa la build selezionata"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) { SetBusy(false); return; }
                if (combo.SelectedItem is not ComboBoxItem item) { SetBusy(false); return; }
                if (!_session.IsCurrent(action)) return;
                ReviewedComfyRuntimeOffer? comfyOffer = comfy ? item.Tag as ReviewedComfyRuntimeOffer : null;
                ReviewedRuntimeInstall? reviewed = comfy ? comfyOffer?.Build :
                    item.Tag is RuntimeBuildOption selected ? ReviewedRuntimeInstall.Capture(backend, selected) : null;
                if (reviewed is null)
                {
                    if (_session.IsCurrent(action)) _status.Text = ReviewedRuntimeInstall.Unconfirmed(UiText.IsItalian);
                    return;
                }
                if (_session.AcceptConsent(action)) await InstallRuntimeAsync(component, reviewed, action, comfyOffer);
            }
            catch (UnconfirmedRuntimeInstallException)
            {
                if (_session.IsCurrent(action)) _status.Text = ReviewedRuntimeInstall.Unconfirmed(UiText.IsItalian);
            }
            catch (Exception ex) { if (_session.IsCurrent(action)) _status.Text = T("Runtime update failed: ", "Aggiornamento del runtime non riuscito: ") + ex.Message; SetBusy(false); }
        }

        private sealed class UnconfirmedRuntimeInstallException : Exception { }

        private async Task InstallRuntimeAsync(ComponentStatus component, ReviewedRuntimeInstall build, UpdateManagerSession.ActionLease action,
            ReviewedComfyRuntimeOffer? comfyOffer)
        {
            using var operation = new CancellationTokenSource();
            _operation = operation;
            CancellationToken ct = operation.Token;
            SetBusy(true, T("Unloading active model before updating runtime…", "Scaricamento del modello attivo prima dell'aggiornamento del runtime…"));
            try
            {
                if (build.Backend == ReviewedComfyRuntimeProtocol.Backend &&
                    (comfyOffer is null || !_session.IsCurrent(action))) return;
                RuntimeInstallStatus started = comfyOffer is not null
                    ? await RuntimeManagerClient.Current.StartReviewedComfyInstallAsync(comfyOffer, ct)
                    : await RuntimeManagerClient.Current.StartInstallAsync(build.Backend, build.Tag, build.Variant ?? string.Empty, ct, autoUnload: true);
                if (ct.IsCancellationRequested) return;
                if (!build.IsSameJob(started, started.Id))
                {
                    if (_session.IsCurrent(action)) _status.Text = ReviewedRuntimeInstall.Unconfirmed(UiText.IsItalian);
                    return;
                }
                string id = started.Id;
                _activeInstallId = id;
                _activeComfyOffer = comfyOffer;
                if (_session.IsCurrent(action)) SetBusy(true);
                void Progress(RuntimeInstallStatus progress)
                {
                    if (!build.IsSameJob(progress, id))
                        throw new UnconfirmedRuntimeInstallException();
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_session.IsCurrent(action) || _operation != operation || _activeInstallId != id) return;
                        var presentation = InstallProgressPresenter.Present(progress, component.DisplayName);
                        _busy.IsIndeterminate = presentation.IsIndeterminate;
                        if (presentation.Fraction.HasValue)
                        {
                            _busy.Minimum = 0;
                            _busy.Maximum = 1;
                            _busy.Value = presentation.Fraction.Value;
                        }
                        _status.Text = presentation.FullText;
                    });
                }
                RuntimeInstallStatus final = comfyOffer is not null
                    ? await RuntimeManagerClient.Current.WaitForReviewedComfyInstallAsync(comfyOffer, id, Progress, ct)
                    : await RuntimeManagerClient.Current.WaitForInstallAsync(id, Progress, ct);
                if (!_session.IsCurrent(action) || ct.IsCancellationRequested) return;
                if (!build.IsSameJob(final, id))
                {
                    _status.Text = ReviewedRuntimeInstall.Unconfirmed(UiText.IsItalian);
                    return;
                }
                if (final.Stage != "completed") throw new InvalidOperationException(final.Error ?? "Update ended as " + final.Stage + ".");
                _status.Text = build.DescribeCompletion(component.DisplayName, final, UiText.IsItalian);
            }
            finally
            {
                if (_operation == operation)
                {
                    _activeInstallId = null;
                    _activeComfyOffer = null;
                    _operation = null;
                }
                if (_session.IsCurrent(action))
                {
                    try { await RefreshComponentsAsync(action.ViewRevision); }
                    catch (Exception)
                    {
                        if (_session.IsCurrent(action)) _status.Text += T(" Could not refresh the runtime list.", " Impossibile aggiornare l’elenco dei runtime.");
                    }
                }
            }
        }

        private async Task RollbackAsync(ComponentStatus component, string backend, UpdateManagerSession.ActionLease action)
        {
            var root = XamlRoot;
            bool CurrentView() => _session.IsCurrent(action) && root is not null && ReferenceEquals(XamlRoot, root);
            try
            {
                if (!CurrentView()) return;
                var core = PaRuXServerController.TryReadReviewedCoreIdentity()
                    ?? throw new LocalAiException("The owned PaRuX Core is unavailable.");
                bool CurrentReview() => CurrentView() && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
                List<RuntimeBuildOption> installed = await RuntimeManagerClient.Current.GetReviewedRollbackInventoryAsync(
                    core, backend, CancellationToken.None);
                if (!CurrentReview()) return;
                IReadOnlyList<ReviewedRuntimeRollback> targets = ReviewedRuntimeRollback.Targets(backend, installed);
                if (targets.Count == 0 || !ReviewedRuntimeRollback.TryObserveIncumbent(backend, installed, out var incumbent))
                { _status.Text = T("No unambiguous managed build is available for rollback.", "Nessuna build gestita non ambigua disponibile per il ripristino."); return; }
                var combo = new ComboBox { MinWidth = 520 };
                foreach (ReviewedRuntimeRollback target in targets)
                    combo.Items.Add(new ComboBoxItem { Content = target.Label, Tag = target });
                combo.SelectedIndex = 0;
                var dialog = new ContentDialog
                {
                    Title = T("Rollback ", "Ripristino di ") + component.DisplayName,
                    Content = combo,
                    PrimaryButtonText = T("Rollback", "Ripristina"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (combo.SelectedItem is not ComboBoxItem item || item.Tag is not ReviewedRuntimeRollback selected
                    || !targets.Contains(selected) || !CurrentReview() || !_session.AcceptConsent(action)) return;

                SetBusy(true, T("Confirming the reviewed rollback target…", "Verifica della build selezionata per il ripristino…"));
                try
                {
                    if (!await RuntimeManagerClient.Current.ApplyReviewedRollbackAsync(core, selected, incumbent, component.Id, CurrentReview,
                        CancellationToken.None))
                    {
                        if (CurrentView())
                            _status.Text = T("Rollback was not confirmed. Refresh the runtime list before retrying.",
                                "Ripristino non confermato. Aggiorna l’elenco dei runtime prima di riprovare.");
                        return;
                    }
                }
                catch (Exception)
                {
                    if (CurrentView())
                        _status.Text = T("Rollback request not confirmed. Check the current runtime before retrying.",
                            "Richiesta di ripristino non confermata. Controlla il runtime attuale prima di riprovare.");
                    return;
                }
                if (!CurrentReview()) return;

                bool observedActive = false;
                try
                {
                    List<RuntimeBuildOption> observed = await RuntimeManagerClient.Current.GetReviewedRollbackInventoryAsync(
                        core, backend, CancellationToken.None);
                    observedActive = selected.IsObservedActive(observed);
                }
                catch (Exception)
                {
                    // The request was acknowledged; an inventory read failure cannot reverse it.
                }
                if (!CurrentReview()) return;

                _status.Text = observedActive
                    ? component.DisplayName + T(" · configured build observed: ", " · build configurata rilevata: ") + selected.Label + "."
                    : T("Rollback was acknowledged, but the selected build is not confirmed as active. Check the runtime before retrying.",
                        "Ripristino riconosciuto, ma la build selezionata non è confermata come attiva. Controlla il runtime prima di riprovare.");
                try
                {
                    List<ComponentStatus> components = await RuntimeManagerClient.Current.GetReviewedRollbackComponentsAsync(
                        core, CancellationToken.None);
                    if (CurrentReview()) RenderComponents(action.ViewRevision, components);
                }
                catch (Exception)
                {
                    if (CurrentView()) _status.Text += T(" Could not refresh the runtime list.", " Impossibile aggiornare l’elenco dei runtime.");
                }
            }
            catch (Exception)
            {
                if (CurrentView())
                    _status.Text = T("Could not review rollback builds on the current Core.", "Impossibile verificare le build da ripristinare sul Core attuale.");
            }
            finally { if (CurrentView()) SetBusy(false); }
        }

        private async Task RefreshModelsAsync(object revision)
        {
            List<ManagedModelInfo> models;
            WorkflowQueueIdentity? reviewedPeer = PaRuXServerController.TryReadReviewedCoreIdentity();
            if (reviewedPeer is { } peer)
            {
                // Capture an independently attested inventory for the new
                // review lane; the existing informational list may still load normally.
                try { models = await ModelDownloadClient.Current.ReadReviewedManagedModelsAsync(peer, CancellationToken.None, includeSplitUpdateReview: true); }
                catch
                {
                    if (!_session.IsCurrent(revision)) return;
                    reviewedPeer = null;
                    models = await ModelDownloadClient.Current.ListManagedModelsAsync(CancellationToken.None);
                }
            }
            else models = await ModelDownloadClient.Current.ListManagedModelsAsync(CancellationToken.None);
            if (!_session.IsCurrent(revision)) return;
            _models.Children.Clear();
            AddSavedModelOffers(revision);
            if (reviewedPeer is { } exact && PaRuXServerController.TryReadReviewedCoreIdentity() == exact)
            {
                var missing = models.Select(ReviewedSplitUpdatePolicy.CaptureMissing).OfType<ManagedSplitMissingReview>()
                    .Take(30).ToArray();
                if (missing.Length > 0)
                    _models.Children.Add(new TextBlock
                    {
                        Text = T("Incomplete recorded model sets. Inspect local files in Model Hub. No hashes or publisher availability were checked.",
                            "Set di modelli registrati incompleti. Controlla i file locali nel Model Hub. Hash e disponibilità presso l’editore non verificati.")
                            + "\n" + string.Join("\n", missing.Select(row => row.Label
                                + T($" · Missing {row.MissingParts} of {row.PartCount} parts",
                                    $" · Mancano {row.MissingParts} parti su {row.PartCount}"))),
                        TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                    });
            }
            var installed = models.Where(model => model.MissingSplitUpdateReview is null).ToList();
            _models.Children.Add(new TextBlock
            {
                Text = installed.Count + T(" installed model file(s). Select a model below to inspect its quantization and source.", " file di modello installati. Seleziona un modello qui sotto per vedere quantizzazione e origine."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75
            });
            foreach (ManagedModelInfo model in installed.Take(30))
            {
                var detail = new TextBlock
                {
                    Text = T("File: ", "File: ") + model.FileName + "\n"
                        + T("Quantization: ", "Quantizzazione: ") + (string.IsNullOrWhiteSpace(model.Quantization) ? T("unknown", "sconosciuto") : model.Quantization) + "\n"
                        + T("Source: ", "Origine: ") + (string.IsNullOrWhiteSpace(model.RepoId) ? T("unknown", "sconosciuto") : model.RepoId),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.76
                };
                UIElement content = detail;
                if (reviewedPeer is not null && ReviewedSplitUpdatePolicy.Capture(model) is { } split)
                    content = BuildWholeSplitReview(revision, reviewedPeer, split, detail);
                _models.Children.Add(new Expander
                {
                    Header = ModelHubRowPresentation.CompactManualLabel(model.Alias, model.FileName),
                    Content = content,
                    IsExpanded = false
                });
            }
            if (installed.Count > 30)
                _models.Children.Add(new TextBlock
                {
                    Text = T("Showing the first 30 files. Open Model Hub to browse all installed models.", "Mostrati i primi 30 file. Apri il Model Hub per sfogliare tutti i modelli installati."),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72
                });
        }

        private CancellationTokenSource? _wholeSplitReview;

        private UIElement BuildWholeSplitReview(object revision, WorkflowQueueIdentity peer,
            ManagedSplitUpdateReviewRequest selection, TextBlock detail)
        {
            var panel = new StackPanel { Spacing = 6 };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
            var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
            var review = new Button { Content = T("Check this whole set online", "Controlla online tutto il set") };
            var cancel = new Button { Content = T("Cancel check", "Annulla controllo"), Visibility = Visibility.Collapsed };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(review, "UpdateManager_CheckWholeSplitSet");
            panel.Children.Add(detail);
            panel.Children.Add(new TextBlock
            {
                Text = T("Checks every installed shard and reads public publisher metadata. No model is downloaded or installed.",
                    "Controlla ogni parte installata e legge i metadati pubblici dell’editore. Non scarica né installa alcun modello."),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(review);
            panel.Children.Add(cancel);
            panel.Children.Add(status);
            panel.Children.Add(notice);
            AddLocalWholeSplitReview(panel, revision, peer, selection);
            bool Owns() => _session.IsCurrent(revision) && IsLoaded && review.IsLoaded
                && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
            review.Click += async (_, _) => await RunButtonBusyAsync(review, T("Checking…", "Controllo…"), async () =>
            {
                if (!Owns()) return;
                if (_wholeSplitReview is not null)
                {
                    notice.Text = T("Another whole-set check is in progress.", "È in corso un altro controllo di un set completo.");
                    return;
                }
                using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(4.5));
                _wholeSplitReview = lifetime;
                void Stop(object sender, RoutedEventArgs args) => lifetime.Cancel();
                review.Unloaded += Stop;
                cancel.Click += Stop;
                cancel.Visibility = Visibility.Visible;
                notice.Text = string.Empty;
                try
                {
                    ManagedSplitUpdateReview reply = await ModelDownloadClient.ReadManagedSplitUpdateAsync(peer, selection, lifetime.Token);
                    if (!Owns() || lifetime.IsCancellationRequested) return;
                    if (reply.Status is "changed" or "unchanged")
                        status.Text = T("Last verified: ", "Ultima verifica: ") + DateTimeOffset.Now.ToString("g")
                            + " · " + WholeSplitReviewText(reply);
                    else notice.Text = WholeSplitReviewText(reply);
                }
                catch (OperationCanceledException)
                {
                    if (Owns()) notice.Text = T("Check cancelled or timed out. No models were changed.",
                        "Controllo annullato o scaduto. Nessun modello è stato modificato.");
                }
                catch (Exception)
                {
                    if (_session.IsCurrent(revision) && IsLoaded && review.IsLoaded)
                        notice.Text = T("The same Core could not confirm the set. Refresh Update Manager; nothing was changed.",
                            "Lo stesso Core non ha potuto confermare il set. Aggiorna il Gestore aggiornamenti; nulla è stato modificato.");
                }
                finally
                {
                    review.Unloaded -= Stop;
                    cancel.Click -= Stop;
                    cancel.Visibility = Visibility.Collapsed;
                    if (ReferenceEquals(_wholeSplitReview, lifetime)) _wholeSplitReview = null;
                }
            });
            return panel;
        }

        private void AddLocalWholeSplitReview(StackPanel panel, object revision, WorkflowQueueIdentity peer,
            ManagedSplitUpdateReviewRequest exact)
        {
            var review = new Button
            {
                Content = T("Verify installed shards locally", "Verifica in locale le parti installate"),
                IsEnabled = exact.InstalledTotalBytes <= ManagedSplitLocalReview.MaximumReviewBytes
            };
            var cancel = new Button
            {
                Content = T("Cancel local check", "Annulla verifica locale"),
                Visibility = Visibility.Collapsed
            };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(review, "UpdateManager_VerifyLocalSplitSet");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cancel, "UpdateManager_CancelVerifyLocalSplitSet");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            panel.Children.Add(new TextBlock
            {
                Text = T("Checks local files against their recorded publisher hashes without contacting the publisher or loading the model. Limit: 32 GiB and 40 seconds.",
                    "Controlla i file locali con gli hash registrati dell’editore senza contattarlo e senza caricare il modello. Limite: 32 GiB e 40 secondi."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75
            });
            panel.Children.Add(review);
            panel.Children.Add(cancel);
            panel.Children.Add(status);
            bool Owns() => _session.IsCurrent(revision) && IsLoaded && review.IsLoaded
                && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
            review.Click += async (_, _) => await RunButtonBusyAsync(review, T("Verifying…", "Verifica…"), async () =>
            {
                if (!Owns() || exact.InstalledTotalBytes > ManagedSplitLocalReview.MaximumReviewBytes) return;
                if (_wholeSplitReview is not null)
                {
                    status.Text = T("Another whole-set check is in progress.", "È in corso un altro controllo di un set completo.");
                    return;
                }
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                _wholeSplitReview = lifetime;
                bool OwnsActiveCheck() => ReferenceEquals(_wholeSplitReview, lifetime) && Owns();
                void Stop(object sender, RoutedEventArgs args) { if (ReferenceEquals(_wholeSplitReview, lifetime)) lifetime.Cancel(); }
                review.Unloaded += Stop;
                cancel.Click += Stop;
                cancel.Visibility = Visibility.Visible;
                status.Text = string.Empty;
                try
                {
                    ManagedSplitLocalReview reply = await ModelDownloadClient.ReadManagedSplitLocalAsync(peer, exact, lifetime.Token);
                    if (!OwnsActiveCheck() || lifetime.IsCancellationRequested) return;
                    status.Text = LocalWholeSplitReviewText(reply);
                }
                catch (OperationCanceledException)
                {
                    if (OwnsActiveCheck())
                        status.Text = T("Local check cancelled or timed out. No models were changed.",
                            "Verifica locale annullata o scaduta. Nessun modello è stato modificato.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (OwnsActiveCheck())
                        status.Text = T("The same Core could not confirm this local set. Refresh Update Manager to check again.",
                            "Lo stesso Core non ha potuto confermare questo set locale. Aggiorna il Gestore aggiornamenti per riprovare.");
                }
                finally
                {
                    review.Unloaded -= Stop;
                    cancel.Click -= Stop;
                    cancel.Visibility = Visibility.Collapsed;
                    if (ReferenceEquals(_wholeSplitReview, lifetime)) _wholeSplitReview = null;
                }
            });
        }

        private static string LocalWholeSplitReviewText(ManagedSplitLocalReview reply) => reply.Status switch
        {
            "local_verified" when reply.VerifiedUtc is { } verified =>
                T("All local shards matched the recorded hashes at ", "Tutte le parti locali corrispondevano agli hash registrati alle ")
                + verified.ToLocalTime().ToString("g")
                + T(". This does not check the current publisher revision or whether the runtime can load the model.",
                    ". Non verifica la revisione attuale dell’editore né se il runtime possa caricare il modello."),
            "gaming" => T("Local checks are unavailable in Gaming Mode.", "Verifiche locali non disponibili in Modalità gioco."),
            "busy" => T("The check did not run or finish while Core was busy. Try again when generation and transfers are idle.",
                "La verifica non è partita o non è terminata perché Core era occupato. Riprova senza generazioni o trasferimenti attivi."),
            "review_budget" => T("The local check exceeded its size or time limit. No whole-set match was confirmed.",
                "La verifica locale ha superato il limite di dimensione o di tempo. Corrispondenza del set non confermata."),
            _ => T("The exact local set could not be verified.", "Impossibile verificare il set locale esatto.")
        };

        private static string WholeSplitReviewText(ManagedSplitUpdateReview reply)
        {
            string note = T(" No download or install is offered here.", " Qui non viene proposto alcun download o installazione.");
            if (reply.Status is "unchanged" or "changed")
            {
                string result = reply.Status == "unchanged"
                    ? T("All local shards match the current publisher bytes.", "Tutte le parti locali corrispondono ai file attuali dell’editore.")
                    : T("Changed publisher shards: ", "Parti dell’editore cambiate: ") + reply.ChangedParts + "/" + reply.Reviewed.PartCount + ".";
                return result + " " + T("Publisher revision ", "Revisione dell’editore ") + reply.PublisherRevision
                    + " · " + reply.PublisherLicense + " · " + reply.PublisherTotalBytes?.ToString("N0") + " bytes." + note;
            }
            return reply.Status switch
            {
                "selection_unavailable" => T("The exact installed set could not be verified.", "Impossibile verificare il set installato esatto."),
                "publisher_layout_unavailable" => T("The publisher layout changed or is incomplete.", "La struttura dell’editore è cambiata o è incompleta."),
                "internet_unavailable" => T("Current Internet permission is required for this check.", "Per questo controllo serve il consenso Internet attuale."),
                "gaming" => T("This check is unavailable in Gaming Mode.", "Questo controllo non è disponibile in Modalità gioco."),
                "busy" => T("Core was busy, so the check did not start or finish. Try again when generation and transfers are idle.",
                    "Core era occupato e la verifica non è partita o non è terminata. Riprova senza generazioni o trasferimenti attivi."),
                _ => T("Current publisher evidence could not be verified.", "Impossibile verificare i metadati attuali dell’editore.")
            } + note;
        }

        private void AddSavedModelOffers(object revision)
        {
            var review = new Button { Content = T("Review saved model updates", "Esamina aggiornamenti modelli salvati") };
            var results = new StackPanel { Spacing = 6 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(review, "UpdateManager_ReviewSavedModelOffers");
            review.Click += async (_, _) => await RunButtonBusyAsync(review, T("Reading…", "Lettura…"), async () =>
            {
                if (!_session.IsCurrent(revision) || !review.IsLoaded) return;
                results.Children.Clear();
                string unavailable = T("The saved offers could not be read from this Core. Refresh Update Manager and try again.",
                    "Impossibile leggere le proposte salvate da questo Core. Aggiorna Update Manager e riprova.");
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                RoutedEventHandler unloaded = (_, _) => lifetime.Cancel();
                review.Unloaded += unloaded;
                try
                {
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } reviewedCore)
                    {
                        AddLine(unavailable);
                        return;
                    }
                    var response = await MediaCheckpointsClient.SendReviewedAsync<List<System.Text.Json.JsonElement>>(
                        reviewedCore, ManagedModelOfferDismissal.ReviewedListRoute, null, lifetime.Token,
                        method: System.Net.Http.HttpMethod.Get,
                        maximumResponseBytes: 96 * 1024, timeout: TimeSpan.FromSeconds(4));
                    if (!_session.IsCurrent(revision) || !review.IsLoaded) return;
                    if (lifetime.IsCancellationRequested)
                    {
                        AddLine(unavailable);
                        return;
                    }
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                    {
                        AddLine(unavailable);
                        return;
                    }
                    var models = await MediaCheckpointsClient.SendReviewedAsync<List<ManagedModelInfo>>(
                        reviewedCore, "/api/v1/models/library", null, lifetime.Token, method: System.Net.Http.HttpMethod.Get,
                        maximumResponseBytes: 128 * 1024, timeout: TimeSpan.FromSeconds(4));
                    if (!_session.IsCurrent(revision) || !review.IsLoaded) return;
                    if (lifetime.IsCancellationRequested)
                    {
                        AddLine(unavailable);
                        return;
                    }
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                    {
                        AddLine(unavailable);
                        return;
                    }
                    var offers = SavedManagedModelOffers.Select(response, models);
                    AddLine(offers.Count == 0
                        ? T("No matching saved offer. This did not check online.", "Nessuna proposta salvata corrispondente. Non è stato fatto alcun controllo online.")
                        : T("Saved offers only. Availability was not rechecked. Nothing will download or install.",
                            "Solo proposte salvate. La disponibilità non è stata ricontrollata. Nulla verrà scaricato o installato."));
                    if (offers.Count == 0) return;

                    var cards = new StackPanel { Spacing = 6 };
                    var navigation = new MediaOutputActionPanel();
                    var previous = UpdateActionButton(T("Previous offers", "Proposte precedenti"));
                    var next = UpdateActionButton(T("Next offers", "Proposte successive"));
                    var position = new TextBlock { TextWrapping = TextWrapping.Wrap };
                    results.Children.Add(position);
                    if (offers.Count > SavedManagedModelOffers.PageSize)
                    {
                        navigation.Children.Add(previous);
                        navigation.Children.Add(next);
                        results.Children.Add(navigation);
                    }
                    results.Children.Add(cards);

                    int page = 0;
                    bool dismissing = false;
                    var submitted = new HashSet<Guid>();
                    previous.Click += (_, _) => RenderPage(page - 1);
                    next.Click += (_, _) => RenderPage(page + 1);
                    RenderPage(0);

                    void RenderPage(int requestedPage)
                    {
                        if (!_session.IsCurrent(revision) || !review.IsLoaded || !results.Children.Contains(cards)) return;
                        if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                        {
                            review.Focus(FocusState.Programmatic);
                            results.Children.Clear();
                            AddLine(unavailable);
                            return;
                        }
                        var rows = SavedManagedModelOffers.Page(offers, requestedPage);
                        if (rows.Count == 0) return;
                        page = requestedPage;
                        int first = page * SavedManagedModelOffers.PageSize + 1;
                        int last = first + rows.Count - 1;
                        position.Text = T($"Offers {first}–{last} of {offers.Count}", $"Proposte {first}–{last} di {offers.Count}");
                        if (page > 0) previous.IsEnabled = true;
                        if (last < offers.Count) next.IsEnabled = true;
                        if (last == offers.Count && next.FocusState != FocusState.Unfocused)
                            previous.Focus(FocusState.Programmatic);
                        if (page == 0 && previous.FocusState != FocusState.Unfocused)
                            next.Focus(FocusState.Programmatic);
                        previous.IsEnabled = page > 0;
                        next.IsEnabled = last < offers.Count;
                        cards.Children.Clear();
                        foreach (var offer in rows)
                        {
                            string savedDate = offer.DiscoveredUtc is { } discovered
                                ? T("Offer first saved: ", "Proposta salvata la prima volta: ")
                                  + discovered.UtcDateTime.ToString("u", System.Globalization.CultureInfo.InvariantCulture)
                                : T("Offer date unavailable.", "Data della proposta non disponibile.");
                            var card = new StackPanel { Spacing = 4 };
                            card.Children.Add(new TextBlock
                            {
                                Text = offer.FileName + " · " + offer.Repository + "\n" + savedDate + "\n"
                                    + SavedManagedModelOffers.DescribeRevisions(offer, UiText.IsItalian),
                                TextWrapping = TextWrapping.Wrap
                            });
                            cards.Children.Add(card);
                            if (offer.DismissalReview is not { } exact
                                || !SavedManagedModelOffers.IsCurrentDismissal(exact, DateTimeOffset.UtcNow)) continue;

                            var dismiss = UpdateActionButton(T("Dismiss this exact version…", "Ignora questa versione esatta…"));
                            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dismiss, "UpdateManager_DismissExactModelOffer");
                            var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
                            card.Children.Add(dismiss);
                            card.Children.Add(notice);
                            dismiss.IsEnabled = !submitted.Contains(exact.Scope.ReviewId);
                            dismiss.Click += async (_, _) =>
                            {
                                XamlRoot? anchor = XamlRoot;
                                bool Owns() => anchor is not null && _session.IsCurrent(revision) && IsLoaded && review.IsLoaded
                                    && card.IsLoaded && dismiss.IsLoaded && ReferenceEquals(XamlRoot, anchor)
                                    && ReferenceEquals(dismiss.XamlRoot, anchor) && results.Children.Contains(cards)
                                    && cards.Children.Contains(card) && offers.Any(value => ReferenceEquals(value, offer))
                                    && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore;
                                bool Current() => Owns() && SavedManagedModelOffers.IsCurrentDismissal(exact, DateTimeOffset.UtcNow);
                                if (dismissing || !dismiss.IsEnabled || submitted.Contains(exact.Scope.ReviewId) || !Owns()) return;
                                dismissing = true;
                                dismiss.IsEnabled = false;
                                try
                                {
                                    var receipt = await ConfirmExactModelDismissalAsync(exact, reviewedCore, dismiss, Current,
                                        () => submitted.Add(exact.Scope.ReviewId));
                                    if (receipt == "declined" || !Owns()) return;
                                    if (receipt != "dismissed")
                                    {
                                        notice.Text = T("Dismissal could not be confirmed. Read saved offers again before retrying.",
                                            "Impossibile confermare che la proposta sia stata ignorata. Rileggi le proposte salvate prima di riprovare.");
                                        return;
                                    }
                                    offers = offers.Where(value => !ReferenceEquals(value, offer)).ToArray();
                                    if (offers.Count == 0)
                                    {
                                        review.Focus(FocusState.Programmatic);
                                        results.Children.Clear();
                                        AddLine(T("This exact version was dismissed. No matching saved offers remain in this review.",
                                            "Questa versione esatta è stata ignorata. Non restano proposte corrispondenti in questa verifica."));
                                    }
                                    else
                                    {
                                        if (!next.IsLoaded || !next.IsEnabled || !next.Focus(FocusState.Programmatic))
                                            review.Focus(FocusState.Programmatic);
                                        RenderPage(Math.Min(page, (offers.Count - 1) / SavedManagedModelOffers.PageSize));
                                    }
                                }
                                finally
                                {
                                    dismissing = false;
                                    if (Owns()) dismiss.IsEnabled = Current() && !submitted.Contains(exact.Scope.ReviewId);
                                }
                            };
                        }
                    }
                }
                catch (Exception)
                {
                    if (_session.IsCurrent(revision) && review.IsLoaded)
                        AddLine(unavailable);
                }
                finally
                {
                    review.Unloaded -= unloaded;
                }
            });
            _models.Children.Add(review);
            _models.Children.Add(results);

            void AddLine(string text) => results.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        }

        private async Task<string> ConfirmExactModelDismissalAsync(ManagedModelOfferDismissalReview exact,
            WorkflowQueueIdentity reviewedCore, Button source, Func<bool> current, Func<bool> markSubmitted)
        {
            if (!current() || XamlRoot is not { } root) return "unconfirmed";
            var scope = exact.Scope;
            var confirm = new ContentDialog
            {
                Title = T("Dismiss this model update?", "Ignorare questo aggiornamento del modello?"),
                Content = new TextBlock
                {
                    Text = scope.FileName + " · " + scope.Repository + "\n" + scope.ProposedRevision + "\n"
                        + T("Only this exact saved offer will be dismissed. No model or file changes.",
                            "Verrà ignorata solo questa proposta esatta. Nessun modello o file verrà modificato."),
                    TextWrapping = TextWrapping.Wrap
                },
                XamlRoot = root,
                CloseButtonText = T("Cancel", "Annulla"),
                PrimaryButtonText = T("Dismiss this version", "Ignora questa versione"),
                DefaultButton = ContentDialogButton.Close
            };
            bool accepted = false;
            confirm.PrimaryButtonClick += (_, args) =>
            {
                accepted = current();
                if (!accepted) args.Cancel = true;
            };
            using var lifetime = new CancellationTokenSource();
            RoutedEventHandler unloaded = (_, _) =>
            {
                lifetime.Cancel();
                try { confirm.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            };
            source.Unloaded += unloaded;
            try
            {
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return "declined";
                if (!accepted || !current() || lifetime.IsCancellationRequested || !markSubmitted()) return "unconfirmed";
                lifetime.CancelAfter(TimeSpan.FromSeconds(4));
                var reply = await MediaCheckpointsClient.SendReviewedAsync<ManagedModelOfferDismissalReceipt>(reviewedCore,
                    ManagedModelOfferDismissal.DismissRoute, scope, lifetime.Token,
                    maximumResponseBytes: 2048, timeout: TimeSpan.FromSeconds(4),
                    readResponse: (response, ct) => CandidateManualChatReview.ReadWholeReviewedReplyAsync<ManagedModelOfferDismissalReceipt>(
                        response, 2048, "Core did not return an exact model-offer dismissal receipt.", ct));
                return !lifetime.IsCancellationRequested && current() && reply is { State: "dismissed" }
                    && reply.Scope == scope ? "dismissed" : "unconfirmed";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return "unconfirmed"; }
            finally { source.Unloaded -= unloaded; }
        }

        private static string? Backend(string componentId) => componentId switch
        {
            "llama-server-cuda" => "text-cuda",
            "llama-server-vulkan" => "text-vulkan",
            "comfyui" => "media-comfyui",
            _ => null
        };

        private static string Ownership(ComponentOwnership ownership) => ownership switch
        {
            ComponentOwnership.PARUX_MANAGED => "PaRuX managed",
            ComponentOwnership.USER_MANAGED => "User managed",
            ComponentOwnership.SYSTEM_DETECTED => "System detected",
            _ => ownership.ToString()
        };

        private static Border Section(string title, UIElement content)
        {
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72 });
            panel.Children.Add(content);
            return new Border { Padding = new Thickness(16), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = panel };
        }

        private async Task CancelActiveOperationAsync()
        {
            CancellationTokenSource? operation = _operation;
            string? installId = _activeInstallId;
            if (operation is null || _cancelPending == operation) return;
            _cancelPending = operation;
            try
            {
                if (installId != null)
                {
                    if (_activeComfyOffer is { } comfy)
                        await RuntimeManagerClient.Current.CancelReviewedComfyInstallAsync(comfy, installId, CancellationToken.None);
                    else
                        await RuntimeManagerClient.Current.CancelInstallAsync(installId, CancellationToken.None);
                }
                if (_operation != operation) return;
                operation.Cancel();
                _status.Text = T("Cancellation requested.", "Annullamento richiesto.");
            }
            catch (Exception ex)
            {
                if (_operation == operation)
                    _status.Text = T("Cancellation failed: ", "Annullamento non riuscito: ") + ex.Message;
            }
            finally { if (_cancelPending == operation) _cancelPending = null; }
        }

        private static async Task RunButtonBusyAsync(Button button, string busyText, Func<Task> action)
        {
            object? originalContent = button.Content;
            bool wasEnabled = button.IsEnabled;
            button.IsEnabled = false;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
            panel.Children.Add(new TextBlock { Text = busyText, VerticalAlignment = VerticalAlignment.Center });
            button.Content = panel;
            try
            {
                await action();
            }
            finally
            {
                button.Content = originalContent;
                button.IsEnabled = wasEnabled;
            }
        }

        private void SetBusy(bool busy, string? text = null)
        {
            _busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            _cancelButton.Visibility = busy && (_operation != null || _activeInstallId != null)
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (!busy) _busy.IsIndeterminate = true;
            if (!string.IsNullOrWhiteSpace(text)) _status.Text = text;
            UpdateActivityBarVisibility();
        }

        private void UpdateActivityBarVisibility()
        {
            _activityBar.Visibility = _busy.Visibility == Visibility.Visible || !string.IsNullOrWhiteSpace(_status.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private static string FormatBytes(long value)
        {
            double bytes = Math.Max(0, value);
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
            return bytes.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }
    }
}
