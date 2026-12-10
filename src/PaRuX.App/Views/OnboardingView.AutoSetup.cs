using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// "Set up automatically": the single primary action of first run. The orchestration lives in
    /// <see cref="OnboardingAutoSetupService"/> (pure, tested); this file only renders its state and
    /// adapts the existing clients, licence prompt and chat verification to <see cref="IAutoSetupHost"/>.
    /// </summary>
    public sealed partial class OnboardingView
    {
        private OnboardingAutoSetupService? _autoSetup;
        private CancellationTokenSource? _autoSetupCts;

        /// <summary>Last observed "a chat model exists" answer from the readiness check; null = unknown.</summary>
        private bool? _lastChatModelEvidence;

        /// <summary>A saved Ready must not outlive the model it verified: withdraw it when readiness evidence
        /// shows no chat model is installed. Unknown evidence never invalidates.</summary>
        private void ReconcileAutoSetupWithModelEvidence(bool? chatModelAvailable)
        {
            _lastChatModelEvidence = chatModelAvailable;
            if (chatModelAvailable == null || _autoSetup == null || _autoSetupCts != null) return;
            if (_autoSetup.InvalidateStaleReady(chatModelAvailable.Value))
                ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
        }

        private async Task InitializeAutoSetupAsync()
        {
            if (_autoSetup != null || AutoSetupHeadlineText == null) return;

            IAutoSetupStateStore store = new FileAutoSetupStateStore(
                Path.Combine(AppPaths.PaRuXRoot, "onboarding-autosetup.json"));
#if DEBUG
            // UI-test fixtures must neither read nor write the real user's run state.
            if (Environment.GetEnvironmentVariable("PARUX_UI_TEST_FIRST_MODEL_STORAGE") != null)
                store = new InMemoryAutoSetupStateStore();
#endif
            _autoSetup = new OnboardingAutoSetupService(new AutoSetupHost(this), store);
            _autoSetup.Changed += snapshot => _dispatcher.TryEnqueue(() => ApplyAutoSetup(snapshot));
            ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
            // The first readiness refresh may have finished before this service existed.
            ReconcileAutoSetupWithModelEvidence(_lastChatModelEvidence);

            // A previous process stopped mid-run (restart, crash, sleep): carry on from the saved step.
            if (_autoSetup.IsResumable) await RunAutoSetupAsync();
        }

        private void ApplyAutoSetup(AutoSetupSnapshot snapshot)
        {
            if (AutoSetupHeadlineText == null) return;
            bool italian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
            AutoSetupViewModel vm = OnboardingAutoSetupPresenter.Present(snapshot.State, italian);
            AutoSetupHeadlineText.Text = vm.Headline;
            AutoSetupDetailText.Text = italian && snapshot.State.Phase == AutoSetupPhase.NoModelFits
                ? snapshot.State.Message switch
                {
                    OnboardingAutoSetupService.DiscoveryEvidenceUnavailableMessage =>
                        "Nessun modello pubblico è idoneo con i metadati attuali. Nessun download tentato. Aggiorna i metadati o scegli un modello nel Model Hub.",
                    OnboardingAutoSetupService.DiscoveryPinUnsupportedMessage =>
                        "Il Core locale non può imporre la corrispondenza dei file dell’editore. Nessun download tentato. Aggiorna il Core o scegli un modello nel Model Hub.",
                    OnboardingAutoSetupService.DiscoveryPlanChangedMessage =>
                        "La revisione o i file non corrispondono ai metadati dell’editore. Nessun download tentato. Aggiorna i metadati o scegli un modello nel Model Hub.",
                    _ => vm.Detail
                }
                : vm.Detail;
            // Raw error text stays out of the main message; it is one click away for support or curious users.
            AutoSetupTechnicalDetailsText.Text = vm.TechnicalDetails ?? string.Empty;
            AutoSetupDetailsExpander.Visibility = string.IsNullOrWhiteSpace(vm.TechnicalDetails) ? Visibility.Collapsed : Visibility.Visible;
            AutoSetupStartButton.Content = vm.PrimaryLabel;
            AutoSetupStartButton.IsEnabled = vm.PrimaryEnabled && !_setupProfileSwitchBusy;
            AutoSetupStartButton.Visibility = vm.ShowRetry ? Visibility.Collapsed : Visibility.Visible;
            AutoSetupCancelButton.Visibility = vm.ShowCancel ? Visibility.Visible : Visibility.Collapsed;
            AutoSetupRetryButton.Visibility = vm.ShowRetry ? Visibility.Visible : Visibility.Collapsed;
            AutoSetupSkipButton.Visibility = vm.ShowSkip ? Visibility.Visible : Visibility.Collapsed;

            // A restored in-progress setup is busy even before its CTS is recreated.
            bool running = vm.ShowCancel;
            SetupProfileChoice.IsEnabled = !running && !_setupProfileSwitchBusy;
            GetStartedButton.IsEnabled = !running && !_setupProfileSwitchBusy
                && !_componentsBusy && _verifyLocalChatCts == null;
            // When guidance cannot complete, surface the recovery path without requiring
            // users to discover a second technical workspace or a hidden settings option.
            if (snapshot.State.Phase is AutoSetupPhase.Failed or AutoSetupPhase.NoModelFits)
                ManualSetupExpander.IsExpanded = true;

            AutoSetupProgress.Visibility = vm.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            AutoSetupProgressText.Visibility = vm.ShowProgress && snapshot.Progress != null
                ? Visibility.Visible : Visibility.Collapsed;
            if (snapshot.Progress is { } progress)
            {
                AutoSetupProgress.IsIndeterminate = progress.IsIndeterminate;
                if (progress.Fraction.HasValue) AutoSetupProgress.Value = progress.Fraction.Value;
                AutoSetupProgressText.Text = progress.FullText;
            }
            else
            {
                AutoSetupProgress.IsIndeterminate = vm.ShowProgress;
            }
        }

        private async void AutoSetupStart_Click(object sender, RoutedEventArgs e)
        {
            if (_autoSetup == null || _autoSetupCts != null) return;
            if (_autoSetup.State.Phase == AutoSetupPhase.Ready)
            {
                // Setup is verified: the card's button now takes the user into Chat instead of offering to redo it.
                GetStarted_Click(sender, e);
                return;
            }
            _autoSetup.Start();
            await RunAutoSetupAsync();
        }

        private async void AutoSetupRetry_Click(object sender, RoutedEventArgs e)
        {
            if (_autoSetup == null || _autoSetupCts != null) return;
            if (!_autoSetup.TryPrepareRetry())
            {
                ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
                return;
            }

            await RunAutoSetupAsync();
        }

        private void AutoSetupCancel_Click(object sender, RoutedEventArgs e) => _autoSetupCts?.Cancel();

        private void AutoSetupSkip_Click(object sender, RoutedEventArgs e)
        {
            if (_autoSetup == null || _autoSetupCts != null) return;
            _autoSetup.Skip();
            ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
        }

        private async Task RunAutoSetupAsync()
        {
            if (_autoSetup == null || _autoSetupCts != null) return;
            var cts = new CancellationTokenSource();
            _autoSetupCts = cts;
            try
            {
                await _autoSetup.RunAsync(cts.Token);
            }
            catch (Exception ex)
            {
                Log.Write("Onboarding automatic setup crashed: " + ex);
            }
            finally
            {
                _autoSetupCts = null;
                cts.Dispose();
                ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
                // Reflect whatever the run changed: components, roles, downloads and readiness.
                await RefreshComponentsAsync();
                await RefreshFirstModelAdviceAsync();
                await RefreshModelDownloadsAsync();
                await RefreshReadyCheckAsync();
            }
        }

        private Task<T> OnUiAsync<T>(Func<Task<T>> work)
        {
            if (_dispatcher.HasThreadAccess) return work();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dispatcher.TryEnqueue(async () =>
                {
                    try { completion.SetResult(await work()); }
                    catch (Exception ex) { completion.SetException(ex); }
                }))
                completion.SetException(new InvalidOperationException(UiText.Pick("The setup window is no longer available.", "La finestra di configurazione non è più disponibile.")));
            return completion.Task;
        }

        private sealed class AutoSetupHost : IAutoSetupHost
        {
            private readonly OnboardingView _view;
            private RuntimeManagerHardwareStatus? _hardware;
            public AutoSetupHost(OnboardingView view) => _view = view;

            private FirstModelAdvice? _lastAdvice;

            public async Task<FirstModelAdvice> GetAdviceAsync(CancellationToken ct)
            {
                FirstModelAdvice advice = await ModelDownloadClient.Current.GetAdviceForThisPcAsync(ct);
                _lastAdvice = advice;
                return advice;
            }

            public async Task<ChatRoutingPreferenceDto?> ReadChatPreferenceAsync(CancellationToken ct) =>
                await ModelRoutingClient.Current.GetChatPreferenceAsync(ct).ConfigureAwait(false);

            public async Task<AutoSetupRuntimeInfo> GetTextRuntimeAsync(CancellationToken ct)
            {
                List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(ct);
                var text = components
                    .Where(c => c.Id is "llama-server-vulkan" or "llama-server-cuda" or "llama-server-cpu").ToList();
                // A runtime the user manages always wins: it is reported as-is and never changed.
                ComponentStatus? active = AutoSetupRuntimeSelection.Select(text);
                var info = new AutoSetupRuntimeInfo
                {
                    Detected = active != null,
                    ComponentId = active?.Id,
                    Ownership = active?.Ownership.ToString() ?? string.Empty,
                    Version = active?.Version
                };
                if (info.IsUserManaged) return info;
                // Microsoft Store edition: never offer to download a runtime; the bundled baseline engine is used.
                if (!PaRuX.Contracts.StoreEditionPolicy.AllowsExecutableDownloads) return info;

                ComponentStatus? cuda = text.FirstOrDefault(c => c.Id == "llama-server-cuda");
                bool nvidia = (await TryHardwareAsync(ct))?.GpuAdapters.Any(a =>
                    !a.IsSoftware && a.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) == true;

                if (active == null && nvidia && cuda is { Skipped: false })
                {
                    // An NVIDIA GPU runs the CUDA build; Vulkan would pick whichever adapter enumerates first.
                    info.Offer = new AutoSetupRuntimeOffer
                    {
                        ComponentId = "llama-server-cuda",
                        Title = cuda.DisplayName,
                        Reason = "An NVIDIA GPU was found. PaRuX will install the CUDA runtime that matches it.",
                        Required = true
                    };
                    return info;
                }

                if (active == null)
                {
                    ComponentStatus? baseline = text.FirstOrDefault(c => c.Id == "llama-server-vulkan");
                    info.Offer = new AutoSetupRuntimeOffer
                    {
                        ComponentId = "llama-server-vulkan",
                        Title = baseline?.DisplayName ?? T("llama.cpp Vulkan runtime", "Runtime llama.cpp Vulkan"),
                        Reason = "No text runtime was found. PaRuX can install its Vulkan runtime.",
                        Required = true
                    };
                    return info;
                }

                // Optional accelerator: only for an NVIDIA GPU with no CUDA runtime yet and never
                // when the user skipped it. It is offered, not installed, until the user confirms.
                if (cuda is { Detected: false, Skipped: false } && nvidia)
                {
                    info.Offer = new AutoSetupRuntimeOffer
                    {
                        ComponentId = "llama-server-cuda",
                        Title = cuda.DisplayName,
                        Reason = UiText.Pick("An NVIDIA GPU was found. The CUDA build is usually faster than the bundled Vulkan one. ", "È stata trovata una GPU NVIDIA. La versione CUDA di solito è più veloce di quella Vulkan inclusa. ")
                            + UiText.Pick("Your current runtime keeps working if you decline.", "Se rifiuti, il motore attuale continua a funzionare.")
                    };
                }

                return info;
            }

            public Task<bool> ConfirmRuntimeInstallAsync(AutoSetupRuntimeOffer offer, CancellationToken ct) =>
                _view.OnUiAsync(async () =>
                {
                    if (_view.XamlRoot == null) return false;
                    var dialog = new ContentDialog
                    {
                        XamlRoot = _view.XamlRoot,
                        Title = T("Install ", "Installa ") + offer.Title + "?",
                        Content = offer.Reason + T("\n\nPaRuX will manage this install. Software you installed yourself is never changed.", "\n\nPaRuX gestirà questa installazione. Il software che hai installato tu non viene mai modificato."),
                        PrimaryButtonText = T("Install with PaRuX", "Installa con PaRuX"),
                        CloseButtonText = offer.Required ? T("Cancel", "Annulla") : T("Keep current runtime", "Mantieni il runtime attuale"),
                        DefaultButton = ContentDialogButton.Primary
                    };
                    return await dialog.ShowAsync() == ContentDialogResult.Primary;
                });

            public async Task InstallRuntimeAsync(
                AutoSetupRuntimeOffer offer, IProgress<InstallProgressPresentation> progress, CancellationToken ct)
            {
                string backend = ComponentLifecyclePresenter.BackendForComponent(offer.ComponentId)
                    ?? throw new InvalidOperationException("This component has no PaRuX-managed installer.");
                List<RuntimeBuildOption> builds = await RuntimeManagerClient.Current.GetAvailableBuildsAsync(backend, ct);
                RuntimeBuildOption build = builds.FirstOrDefault(b => b.Recommended) ?? builds.FirstOrDefault()
                    ?? throw new InvalidOperationException("No compatible Windows build is currently published for " + offer.Title + ".");
                RuntimeInstallStatus started = await RuntimeManagerClient.Current.StartInstallAsync(backend, build.Tag, build.Variant, ct);
                RuntimeInstallStatus final = await RuntimeManagerClient.Current.WaitForInstallAsync(
                    started.Id, status => progress.Report(InstallProgressPresenter.Present(status, offer.Title)), ct);
                if (final.Stage != "completed")
                    throw new InvalidOperationException(final.Error ?? ("Install ended with state " + final.Stage + "."));
                try { await RuntimeManagerClient.Current.UnskipAsync(offer.ComponentId, CancellationToken.None); }
                catch { /* the install is complete; a stale skip flag is cosmetic */ }
            }

            public bool HasBundledStandardPortableStarter() => OnboardingView.HasBundledStandardPortableStarter(_lastAdvice);

            public async Task<IReadOnlyList<ModelQuantChoice>> GetQuantChoicesAsync(string repoId, CancellationToken ct)
            {
                List<ModelSearchResult> results = await ModelDownloadClient.Current.SearchAsync(repoId, 8, ct);
                ModelSearchResult? repo = results.FirstOrDefault(r =>
                    string.Equals(r.RepoId, repoId, StringComparison.OrdinalIgnoreCase));
                if (repo == null || repo.QuantChoices.Count == 0)
                    return Array.Empty<ModelQuantChoice>();
                // Search results carry no file sizes (Hugging Face never returns them from the list
                // endpoint), so every choice is unsized. Fill them from the repository details, which is
                // what the Model Hub does; without this the setup discards every choice and never picks a model.
                if (repo.QuantChoices.Any(choice => choice.SizeBytes <= 0))
                {
                    ModelRepoDetails details = await ModelDownloadClient.Current.GetDetailsAsync(repoId, ct);
                    ModelQuantSizeResolver.Fill(repo.QuantChoices, details.Files);
                }
                return repo.QuantChoices;
            }

            public async Task<AutoSetupFit> EstimateFitAsync(long totalBytes, CancellationToken ct)
            {
                ModelHardwareFitEstimate fit = ModelHardwareFitEstimator.Estimate(totalBytes, await TryHardwareAsync(ct));
                return fit.Verdict switch
                {
                    ModelFitVerdict.Fits => AutoSetupFit.Fits,
                    ModelFitVerdict.Tight => AutoSetupFit.Tight,
                    ModelFitVerdict.Big => AutoSetupFit.TooBig,
                    _ => AutoSetupFit.Unknown
                };
            }

            public Task<ModelDownloadPlan> GetPlanAsync(string repoId, ModelQuantChoice choice, CancellationToken ct) =>
                ModelDownloadClient.Current.GetDownloadPlanAsync(repoId,
                    string.IsNullOrWhiteSpace(choice.Quantization) || choice.Quantization == "unknown" ? null : choice.Quantization,
                    choice.SetName, choice.Directory, choice.PartCount, ct);

            public Task<IReadOnlyList<string>?> ReviewLicenceAndStartAsync(
                ModelDownloadPlan plan, ModelQuantChoice choice, IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles,
                Action ensureAdmission, CancellationToken ct) =>
                _view.OnUiAsync<IReadOnlyList<string>?>(async () =>
                {
                    if (_view.XamlRoot == null) throw new InvalidOperationException("The setup window is not visible.");
                    ModelRepoDetails? details = null;
                    bool retrieved = false;
                    try
                    {
                        details = await ModelDownloadClient.Current.GetDetailsAsync(plan.RepoId, ct);
                        retrieved = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Write("Auto setup licence metadata lookup failed for " + plan.RepoId + ": " + ex.Message);
                    }

                    if (ModelRevisionIdentity.IsValid(details?.Revision)
                        && !string.Equals(ModelRevisionIdentity.Normalize(details!.Revision), plan.Revision, StringComparison.Ordinal))
                        throw new InvalidOperationException("The repository changed while the download plan was prepared. Try again.");

                    ModelLicenseConsentPolicy.Decision decision = ModelLicenseConsentPolicy.Evaluate(details?.License, retrieved);
                    List<string> ids = new();
                    bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                        _view.XamlRoot, plan.RepoId, plan.Parts.OrderBy(p => p.Index).First().FileName,
                        decision, plan.Revision,
                        async (_, evidence) =>
                        {
                            ct.ThrowIfCancellationRequested();
                            ensureAdmission();
                            List<ModelDownloadStatus> started = await ModelDownloadClient.Current.StartDownloadPlanAsync(
                                new ModelDownloadPlanRequest
                                {
                                    RepoId = plan.RepoId,
                                    Quantization = choice.Quantization,
                                    SetName = choice.SetName,
                                    Directory = choice.Directory,
                                    PartCount = choice.PartCount,
                                    Revision = plan.Revision,
                                    ExpectedPublisherFiles = expectedPublisherFiles?.ToList(),
                                    LicenseEvidence = evidence
                                }, ct);
                            ids.AddRange(started.Select(s => s.Id));
                        });
                    return queued ? ids : null;
                });

            public async Task<IReadOnlyList<ModelDownloadStatus>> ListDownloadsAsync(CancellationToken ct) =>
                await ModelDownloadClient.Current.ListDownloadsAsync(ct);

            public async Task CancelDownloadsAsync(IReadOnlyList<string> ids)
            {
                foreach (string id in ids)
                    await ModelDownloadClient.Current.CancelDownloadAsync(id, CancellationToken.None);
            }

            public Task<RoleAutoAssignResponse> AutoAssignRolesAsync(CancellationToken ct) =>
                ModelDownloadClient.Current.AutoAssignRolesAsync(ct);

            public Task<string?> VerifyChatAsync(CancellationToken ct) =>
                _view.OnUiAsync(async () =>
                {
                    using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    operation.CancelAfter(TimeSpan.FromMinutes(3));
                    _view._verifyLocalChatCts = operation;
                    try
                    {
                        return await _view.VerifyChatCoreAsync(operation.Token,
                            text => _view.VerifyLocalChatStatusText.Text = text);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return UiText.Pick("Verification timed out. Check the runtime and retry.", "La verifica è scaduta. Controlla il motore e riprova.");
                    }
                    finally
                    {
                        if (ReferenceEquals(_view._verifyLocalChatCts, operation)) _view._verifyLocalChatCts = null;
                    }
                });

            private async Task<RuntimeManagerHardwareStatus?> TryHardwareAsync(CancellationToken ct)
            {
                if (_hardware != null) return _hardware;
                try { _hardware = await RuntimeManagerClient.Current.GetStatusAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Write("Auto setup hardware read failed: " + ex.Message);
                }

                return _hardware;
            }
        }
    }
}
