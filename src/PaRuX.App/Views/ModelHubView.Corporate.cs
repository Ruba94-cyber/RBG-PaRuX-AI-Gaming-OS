using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    /// <summary>Corporate Lite first-class model actions. The CPU runtime is bundled; users can
    /// add local GGUF models without network, or download verified GGUF models in a separately
    /// IT-approved online session. No game, media or cloud inference services are involved.</summary>
    public sealed partial class ModelHubView
    {
        private int _corporateImportRevision;
        private Action? _retireCorporateFileCheck;
        private void RetireCorporateImportReview()
        {
            _corporateImportRevision++;
            _retireCorporateFileCheck?.Invoke();
        }

        private UIElement BuildCorporateModelCard()
        {
            bool it = StartItalian;
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock
            {
                Text = it ? "Modelli locali · Corporate" : "Local models · Corporate",
                FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = it
                    ? "Corporate usa il motore llama.cpp CPU del pacchetto; non propone installazioni online del runtime. Puoi aggiungere modelli GGUF dal PC e scegliere quale usare per Chat."
                    : "Corporate uses the package's llama.cpp CPU engine; online runtime installation is not offered. Add GGUF models from this PC and choose which one Chat uses.",
                TextWrapping = TextWrapping.Wrap
            });
            var status = new TextBlock
            {
                Text = CorporateMode.ModelDownloadsAllowed
                    ? (it ? "Download dei modelli autorizzati per questa sessione. L'IA resta locale; Gaming, runtime online e aggiornamenti automatici rimangono disabilitati."
                          : "Model downloads are enabled for this session. Inference stays local; Gaming, online runtime installers and automatic updates remain disabled.")
                    : (it ? "Modalità offline: l'importazione dei file locali è disponibile. Per scaricare modelli, usa l'avvio dedicato dopo l'autorizzazione IT."
                          : "Offline mode: local file import is available. To download models, use the dedicated launcher after IT approval."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.82
            };
            AutomationProperties.SetAutomationId(status, "ModelHub_Corporate_ModelNetwork_Status");
            panel.Children.Add(status);

            // Local-only preflight. It checks package files without loading a multi-GB model,
            // starting a backend or hitting the corporate network. This is not a "chat works"
            // green badge: the actual inference + RAG gate is run by the native acceptance suite.
            string idle = it ? "Nessuna verifica dei file offline in questa visita."
                : "Offline files have not been checked in this visit.";
            var readiness = new TextBlock
            {
                Text = idle,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.9
            };
            AutomationProperties.SetAutomationId(readiness, "ModelHub_Corporate_OfflineReadiness_Status");
            panel.Children.Add(readiness);
            var recheck = new Button
            {
                Content = it ? "Ricontrolla componenti offline" : "Recheck offline components",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(recheck, "ModelHub_Corporate_OfflineReadiness_Recheck");
            int visit = 0;
            bool pending = false;
            _retireCorporateFileCheck = () =>
            {
                visit++;
                readiness.Text = idle;
            };
            async Task CheckFilesAsync()
            {
                if (pending || panel.XamlRoot is not { } origin) return;
                int ownedVisit = visit;
                bool Owns() => visit == ownedVisit && CorporateMode.IsActive && IsLoaded && panel.IsLoaded
                    && recheck.IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Start
                    && ReferenceEquals(origin, XamlRoot) && ReferenceEquals(origin, recheck.XamlRoot);
                if (!Owns()) return;
                pending = true;
                recheck.IsEnabled = false;
                readiness.Text = it ? "Verifica locale dei file in corso…" : "Checking offline files…";
                try
                {
                    // Corporate storage selection itself can fail before the inspection starts.
                    string root = PaRuXDataRoot.Path;
                    var observed = await Task.Run(() => CorporateOfflineReadiness.Inspect(root));
                    if (Owns()) readiness.Text = observed.ToStatusText(it);
                }
                catch (Exception ex)
                {
                    if (!Owns()) return;
                    Log.Write("Corporate offline file check: " + ex.GetType().Name);
                    readiness.Text = it ? "Impossibile confermare i file offline. Puoi riprovare."
                        : "Offline files could not be confirmed. You can try again.";
                }
                finally
                {
                    pending = false;
                    recheck.IsEnabled = true;
                }
            }
            panel.Loaded += (_, _) =>
            {
                int loadedVisit = visit;
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (visit == loadedVisit) await CheckFilesAsync();
                });
            };
            recheck.Click += async (_, _) => await CheckFilesAsync();
            panel.Children.Add(recheck);

            var recover = new Button
            {
                Content = it ? "Ripristina il modello Chat del pacchetto…" : "Recover the packaged Chat default…",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(recover, "ModelHub_Corporate_RecoverChat_Button");
            recover.Click += async (_, _) =>
            {
                if (recover.XamlRoot is not { } origin || !recover.IsEnabled) return;
                int revision = ++_corporateImportRevision;
                bool OwnsVisit() => !App.IsShuttingDown && CorporateMode.IsActive && IsLoaded && recover.IsLoaded
                    && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Start
                    && revision == _corporateImportRevision && ReferenceEquals(origin, XamlRoot)
                    && ReferenceEquals(origin, recover.XamlRoot);
                if (!OwnsVisit()) return;
                if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } core)
                {
                    status.Text = it ? "Core locale non disponibile. Riapri PaRuX prima di riprovare."
                        : "The local Core is unavailable. Reopen PaRuX before trying again.";
                    return;
                }
                bool OwnsReview() => OwnsVisit() && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
                recover.IsEnabled = false;
                try
                {
                    var review = await CorporateChatRecoveryClient.ReviewAsync(core, CancellationToken.None);
                    if (!OwnsReview()) return;
                    if (review is null)
                    {
                        status.Text = it
                            ? "Ripristino non disponibile: serve una scelta portable non più disponibile e un modello del pacchetto locale verificabile. La verifica non modifica le impostazioni."
                            : "Recovery is not available: an unavailable portable selection and a verifiable local packaged model are required. The check does not change settings.";
                        return;
                    }
                    var confirm = new ContentDialog
                    {
                        XamlRoot = origin,
                        Title = it ? "Rilasciare la scelta Chat non più disponibile?" : "Release the unavailable Chat selection?",
                        Content = new TextBlock
                        {
                            Text = review.StarterName + "\n\n" + (it
                                ? "La prossima Chat userà le normali impostazioni di avvio del pacchetto locale. Nessun file verrà eliminato, scaricato o avviato ora."
                                : "The next Chat will use the normal local package startup settings. No file is deleted, downloaded or launched now."),
                            TextWrapping = TextWrapping.Wrap
                        },
                        PrimaryButtonText = it ? "Ripristina il predefinito" : "Restore packaged default",
                        CloseButtonText = it ? "Annulla" : "Cancel",
                        DefaultButton = ContentDialogButton.Close
                    };
                    AutomationProperties.SetAutomationId(confirm, "ModelHub_Corporate_RecoverChat_Confirm");
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary || !OwnsReview()) return;
                    bool saved = await CorporateChatRecoveryClient.ApplyAsync(core, review, CancellationToken.None);
                    if (!OwnsReview()) return;
                    status.Text = saved
                        ? (it ? "Predefinito locale ripristinato. Nessun modello è stato avviato." : "Packaged default restored. No model was started.")
                        : RecoveryUnconfirmed();
                }
                catch (Exception)
                {
                    if (OwnsVisit()) status.Text = RecoveryUnconfirmed();
                }
                finally { recover.IsEnabled = true; }

                string RecoveryUnconfirmed() => it
                    ? "Modifica non confermata. Controlla la scelta Chat prima di riprovare."
                    : "The change was not confirmed. Check the Chat selection before trying again.";
            };
            panel.Children.Add(recover);

            var import = new Button
            {
                Content = it ? "Importa file GGUF…" : "Import GGUF file…",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(import, "ModelHub_Corporate_ImportGguf_Button");
            import.Click += async (_, _) =>
            {
                import.IsEnabled = false;
                try { await ImportCorporateGgufAsync(status); }
                finally { import.IsEnabled = true; }
            };
            panel.Children.Add(import);

            var existing = new Button
            {
                Content = it ? "Importa da Ollama / LM Studio…" : "Import from Ollama / LM Studio…",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(existing, "ModelHub_Corporate_ImportExternal_Button");
            existing.Click += async (_, _) =>
            {
                XamlRoot? origin = XamlRoot;
                if (origin is null || !CorporateMode.IsActive || !IsLoaded || !existing.IsLoaded
                    || Visibility != Visibility.Visible || _activeTab != ModelHubTab.Start) return;
                int revision = ++_corporateImportRevision;
                bool IsCurrent() => revision == _corporateImportRevision && ReferenceEquals(origin, XamlRoot)
                    && ReferenceEquals(origin, existing.XamlRoot) && CorporateMode.IsActive && IsLoaded
                    && existing.IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Start;
                if (!IsCurrent()) return;

                existing.IsEnabled = false;
                try
                {
                    await ExternalModelImportPicker.ShowAsync(origin,
                        message => status.Text = message,
                        () => RefreshAllAsync(), IsCurrent);
                }
                catch (Exception ex)
                {
                    if (!IsCurrent()) return;
                    Log.Write("Corporate external model import: " + ex.GetType().Name);
                    status.Text = UserFailureRecoveryMapper.Map(ex,
                        it ? "Importazione non riuscita" : "Import failed").FormatStatusLine();
                }
                finally { existing.IsEnabled = true; }
            };
            panel.Children.Add(existing);

            if (CorporateMode.ModelDownloadsAllowed)
            {
                var download = new Button
                {
                    Content = it ? "Cerca e scarica modelli GGUF" : "Browse and download GGUF models",
                    MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
                };
                AutomationProperties.SetAutomationId(download, "ModelHub_Corporate_BrowseDownloads_Button");
                download.Click += (_, _) => ShowHubTab(ModelHubTab.Text);
                panel.Children.Add(download);
            }

            return Section(it ? "AGGIUNGI O CAMBIA MODELLO" : "ADD OR CHANGE MODELS", panel);
        }

        private async Task ImportCorporateGgufAsync(TextBlock status)
        {
            XamlRoot? origin = XamlRoot;
            if (origin == null || App.MainWin == null || !CorporateMode.IsActive || !IsLoaded
                || Visibility != Visibility.Visible || _activeTab != ModelHubTab.Start) return;
            int revision = ++_corporateImportRevision;
            bool IsCurrent() => revision == _corporateImportRevision && ReferenceEquals(origin, XamlRoot)
                && App.MainWin != null && CorporateMode.IsActive && IsLoaded
                && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Start;
            bool it = StartItalian;
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    ViewMode = PickerViewMode.List
                };
                picker.FileTypeFilter.Add(".gguf");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFile chosen = await picker.PickSingleFileAsync();
                if (chosen == null || !IsCurrent()) return;

                if (CorporateLocalImportEvidence.ObserveSource(chosen.Path) is not { } reviewed)
                    throw new InvalidDataException(it
                        ? "Scegli un modello GGUF di testo completo, già disponibile su un disco locale."
                        : "Choose a complete text GGUF already available on a local drive.");
                string selectedName = reviewed.FileName;
                long selectedBytes = reviewed.SizeBytes;
                string managedDirectory = Path.Combine(PaRuXDataRoot.Path, "models");

                var copy = new TextBox
                {
                    Header = it ? "Numero copia facoltativo (2–999)" : "Optional copy number (2–999)",
                    PlaceholderText = it ? "Vuoto: mantieni il nome originale" : "Blank: keep the original name"
                };
                var destination = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var details = new StackPanel { Spacing = 10 };
                details.Children.Add(new TextBlock
                {
                    Text = (it
                        ? "PaRuX copierà il modello nella propria libreria portatile. Occorrono "
                        : "PaRuX will copy this model into its portable library. It needs ")
                        + Math.Ceiling(selectedBytes / (1024d * 1024)) + " MiB"
                        + (it ? " aggiuntivi. Se il nome è già in uso, scegli un numero copia diverso. Nessun file viene sovrascritto."
                              : " of additional space. If the filename is already in use, choose a different copy number. No files are overwritten."),
                    TextWrapping = TextWrapping.Wrap
                });
                details.Children.Add(copy);
                details.Children.Add(destination);
                var confirm = new ContentDialog
                {
                    XamlRoot = origin,
                    Title = it ? "Importare " + selectedName + "?" : "Import " + selectedName + "?",
                    Content = details,
                    PrimaryButtonText = it ? "Importa e usa per Chat" : "Import and use for Chat",
                    SecondaryButtonText = it ? "Importa soltanto" : "Import only",
                    CloseButtonText = it ? "Annulla" : "Cancel",
                    DefaultButton = ContentDialogButton.Close
                };
                string? reviewedLibraryName = null;
                void ReviewLibraryName()
                {
                    reviewedLibraryName = CorporateLocalImportEvidence.ChooseLibraryName(reviewed, copy.Text);
                    destination.Text = reviewedLibraryName is { } name
                        ? (it ? "Nome nella libreria: " : "Library filename: ") + name
                        : (it ? "Nome copia non valido per questo file. Lascia il numero vuoto o scegli un altro file."
                              : "This file cannot use that copy name. Leave the number blank or choose another file.");
                    confirm.IsPrimaryButtonEnabled = confirm.IsSecondaryButtonEnabled = reviewedLibraryName != null;
                }
                copy.TextChanged += (_, _) => ReviewLibraryName();
                ReviewLibraryName();
                string? acceptedLibraryName = null;
                // Capture exactly the last presented filename when a commit button
                // wins; no later edit or obsolete review can substitute it.
                confirm.PrimaryButtonClick += (_, args) =>
                {
                    if (!IsCurrent() || reviewedLibraryName is null) { args.Cancel = true; return; }
                    acceptedLibraryName = reviewedLibraryName;
                };
                confirm.SecondaryButtonClick += (_, args) =>
                {
                    if (!IsCurrent() || reviewedLibraryName is null) { args.Cancel = true; return; }
                    acceptedLibraryName = reviewedLibraryName;
                };
                ContentDialogResult action = await confirm.ShowAsync();
                if (action is not (ContentDialogResult.Primary or ContentDialogResult.Secondary) || !IsCurrent()
                    || acceptedLibraryName is not { } exactLibraryName) return;
                // This is a cheap point-in-time comparison, not a content hash
                // or a lease held through the Core's independent copy.
                if (CorporateLocalImportEvidence.ObserveSource(reviewed.FullPath) != reviewed)
                {
                    status.Text = it
                        ? "Il file selezionato è cambiato o non è più verificabile. Sceglilo di nuovo prima di importarlo."
                        : "The selected file changed or could not be verified. Select it again before importing.";
                    return;
                }

                status.Text = it ? "Importazione in corso…" : "Importing model…";
                ManagedModelInfo imported = await ModelDownloadClient.Current.ImportManagedModelAsync(
                    new ImportManagedModelRequest { SourcePath = reviewed.FullPath, FileName = exactLibraryName }, CancellationToken.None);
                // An admitted copy may finish after navigation. Do not remove it or
                // send the distinct Chat assignment from a retired review.
                if (!IsCurrent()) return;
                if (CorporateLocalImportEvidence.MatchImport(exactLibraryName, selectedBytes, managedDirectory, imported)
                    is not { } exact)
                {
                    status.Text = it
                        ? "Non è stato possibile confermare l'importazione. Nessuna assegnazione alla Chat è stata richiesta. Controlla la libreria prima di riprovare."
                        : "The import could not be confirmed. No Chat assignment was requested. Check the library before retrying.";
                    return;
                }

                if (action == ContentDialogResult.Primary)
                {
                    var assignment = CorporateLocalImportEvidence.ChatAssignment.Unconfirmed;
                    try
                    {
                        ModelRoleStatus confirmed = await ModelRolesClient.Current.SetRoleAsync("standard", exact.ManagedPath, CancellationToken.None);
                        assignment = CorporateLocalImportEvidence.CheckChatAssignment(exact, confirmed);
                    }
                    catch (Exception ex) { Log.Write("Corporate model role assignment: " + ex.GetType().Name); }
                    if (!IsCurrent()) return;
                    status.Text = CorporateLocalImportEvidence.DescribeAssignment(exact, assignment, it);
                }
                else
                    status.Text = (it ? "Modello importato: " : "Model imported: ") + exact.FileName;
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                Log.Write("Corporate GGUF file import: " + ex.GetType().Name);
                if (!IsCurrent()) return;
                status.Text = UserFailureRecoveryMapper.Map(ex,
                    it ? "Importazione del modello non riuscita" : "Model import failed").FormatStatusLine();
            }
        }
    }
}
