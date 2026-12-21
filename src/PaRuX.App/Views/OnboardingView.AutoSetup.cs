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
                    GuidedTextWeightsQuotaRefusedException.English => GuidedTextWeightsQuotaRefusedException.Italian,
                    OnboardingAutoSetupService.DiscoveryEvidenceUnavailableMessage =>
                        "Nessun modello pubblico è idoneo con i metadati attuali. Nessun download tentato. Aggiorna i metadati o scegli un modello nel Model Hub.",
                    OnboardingAutoSetupService.DiscoveryPinUnsupportedMessage =>
                        "Il Core locale non può imporre la corrispondenza dei file dell’editore. Nessun download tentato. Aggiorna il Core o scegli un modello nel Model Hub.",
                    OnboardingAutoSetupService.DiscoveryAdviceChangedMessage =>
                        "I metadati correnti non confermano più i file esaminati. Nessun download richiesto. Aggiorna la scoperta oppure scegli un modello manualmente nel Model Hub.",
                    OnboardingAutoSetupService.DiscoveryPlanChangedMessage =>
                        "La revisione o i file non corrispondono ai metadati dell’editore. Nessun download tentato. Aggiorna i metadati o scegli un modello nel Model Hub.",
                    _ => vm.Detail
                }
                : vm.Detail;
            // Raw error text stays out of the main message; it is one click away for support or curious users.
            AutoSetupTechnicalDetailsText.Text = vm.TechnicalDetails ?? string.Empty;
            AutoSetupDetailsExpander.Visibility = string.IsNullOrWhiteSpace(vm.TechnicalDetails) ? Visibility.Collapsed : Visibility.Visible;
            AutoSetupStartButton.Content = vm.PrimaryLabel;
            AutoSetupStartButton.IsEnabled = vm.PrimaryEnabled && !_setupProfileSwitchBusy && _autoSetupCts == null;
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
            if (snapshot.State.Phase is AutoSetupPhase.Failed or AutoSetupPhase.NoModelFits or AutoSetupPhase.ReviewExistingFiles ||
                snapshot.State.DownloadCancellationPending)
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
            if (_autoSetup.State.DownloadCancellationPending)
            {
                if (!_autoSetup.State.CanCheckDownloadCancellation) return;
                using var check = new CancellationTokenSource();
                _autoSetupCts = check;
                AutoSetupStartButton.IsEnabled = false;
                try { await _autoSetup.RecheckCancelledDownloadsAsync(check.Token); }
                finally
                {
                    _autoSetupCts = null;
                    ApplyAutoSetup(new AutoSetupSnapshot { State = _autoSetup.State });
                }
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
                // An owner instruction to review paused local files is not a
                // reason to restart Core or begin unrelated inventory/role reads.
                if (_autoSetup.State.Phase != AutoSetupPhase.ReviewExistingFiles)
                {
                    await RefreshComponentsAsync();
                    await RefreshFirstModelAdviceAsync();
                    await RefreshModelDownloadsAsync();
                    await RefreshReadyCheckAsync();
                }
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

                // Do not probe a CUDA preference unless Core actually offers
                // installation of that missing, PaRuX-managed component.
                bool nvidia = AutoSetupRuntimeSelection.FindInstallable(text, "llama-server-cuda") != null
                    && (await TryHardwareAsync(ct))?.GpuAdapters.Any(a =>
                        !a.IsSoftware && a.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) == true;
                info.Offer = AutoSetupRuntimeSelection.Offer(text, active, nvidia, PaRuX.Contracts.StoreEditionPolicy.AllowsExecutableDownloads);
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
                async Task RequireCurrentInstallOfferAsync()
                {
                    List<ComponentStatus> components = await RuntimeManagerClient.Current.GetComponentsAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!AutoSetupRuntimeSelection.InstallOfferStillCurrent(components, offer,
                        PaRuX.Contracts.StoreEditionPolicy.AllowsExecutableDownloads))
                        throw new InvalidOperationException("The selected runtime install is no longer available. Review Components before retrying.");
                }

                string backend = ComponentLifecyclePresenter.BackendForComponent(offer.ComponentId)
                    ?? throw new InvalidOperationException("This component has no PaRuX-managed installer.");
                await RequireCurrentInstallOfferAsync().ConfigureAwait(false);
                List<RuntimeBuildOption> builds = await RuntimeManagerClient.Current.GetAvailableBuildsAsync(backend, ct);
                RuntimeBuildOption build = builds.FirstOrDefault(b => b.Recommended) ?? builds.FirstOrDefault()
                    ?? throw new InvalidOperationException("No compatible Windows build is currently published for " + offer.Title + ".");
                await RequireCurrentInstallOfferAsync().ConfigureAwait(false);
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
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                RuntimeManagerHardwareStatus? hardware;
                try { hardware = await TryHardwareAsync(deadline.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return AutoSetupFit.Unknown;
                }
                ct.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) return AutoSetupFit.Unknown;
                return ModelHardwareFitEstimator.EstimateForOnboarding(totalBytes, hardware) switch
                {
                    ModelFitVerdict.Fits => AutoSetupFit.Fits,
                    ModelFitVerdict.Tight => AutoSetupFit.Tight,
                    ModelFitVerdict.Big => AutoSetupFit.TooBig,
                    _ => AutoSetupFit.Unknown
                };
            }

            private (WorkflowQueueIdentity Peer, ModelDownloadPlan Plan)? _reviewedTextWeights;

            public async Task<ModelDownloadPlan> GetPlanAsync(string repoId, ModelQuantChoice choice, CancellationToken ct, bool textWeightsOnly)
            {
                _reviewedTextWeights = null;
                if (!textWeightsOnly)
                    return await ModelDownloadClient.Current.GetDownloadPlanAsync(repoId,
                        string.IsNullOrWhiteSpace(choice.Quantization) || choice.Quantization == "unknown" ? null : choice.Quantization,
                        choice.SetName, choice.Directory, choice.PartCount, ct).ConfigureAwait(false);

                WorkflowQueueIdentity peer = PaRuXServerController.TryReadReviewedCoreIdentity()
                    ?? throw new OnboardingDownloadCoreChangedException();
                var plan = await ModelDownloadClient.Current.ReviewGuidedTextWeightsAsync(peer, repoId, choice, ct).ConfigureAwait(false);
                _reviewedTextWeights = (peer, plan);
                return plan;
            }

            private WorkflowQueueIdentity RequireTextWeightsReview(ModelDownloadPlan plan)
            {
                if (_reviewedTextWeights is not { } reviewed || !ReferenceEquals(plan, reviewed.Plan)
                    || plan is not { TextWeightsOnly: true, Projector: null, SupportsExpectedPublisherFiles: true }
                    || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewed.Peer)
                    throw new OnboardingDownloadCoreChangedException();
                return reviewed.Peer;
            }

            public AutoSetupDownloadOwner? AdmittedDownloadOwner { get; private set; }

            private static AutoSetupDownloadOwner OwnerOf(WorkflowQueueIdentity peer) =>
                new(peer.ProcessId, peer.ProcessStartUtcTicks, peer.BootstrapUtcTicks);

            public Task<IReadOnlyList<string>?> ReviewLicenceAndStartAsync(
                ModelDownloadPlan plan, ModelQuantChoice choice, IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles,
                Func<Func<CancellationToken, Task<FirstModelAdvice>>?, Task> ensureAdmissionAsync, CancellationToken ct) =>
                _view.OnUiAsync<IReadOnlyList<string>?>(async () =>
                {
                    if (_view.XamlRoot == null) throw new InvalidOperationException("The setup window is not visible.");
                    if (expectedPublisherFiles is not null) RequireTextWeightsReview(plan);
                    ModelRepoDetails? details = null;
                    bool retrieved = expectedPublisherFiles is not null;
                    if (retrieved)
                        details = new ModelRepoDetails { RepoId = plan.RepoId, Revision = plan.Revision, License = plan.TextWeightsPublisherDeclaredLicense };
                    else
                    {
                        try
                        {
                            details = await ModelDownloadClient.Current.GetDetailsAsync(plan.RepoId, ct);
                            retrieved = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.Write("Auto setup licence metadata lookup failed for " + plan.RepoId + ": " + ex.Message);
                        }
                    }

                    if (ModelRevisionIdentity.IsValid(details?.Revision)
                        && !string.Equals(ModelRevisionIdentity.Normalize(details!.Revision), plan.Revision, StringComparison.Ordinal))
                        throw new InvalidOperationException("The repository changed while the download plan was prepared. Try again.");

                    ModelLicenseConsentPolicy.Decision decision = ModelLicenseConsentPolicy.Evaluate(details?.License, retrieved);
                    AdmittedDownloadOwner = null;
                    List<string> ids = new();
                    if (expectedPublisherFiles is not null) RequireTextWeightsReview(plan);
                    bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                        _view.XamlRoot, plan.RepoId, plan.Parts.OrderBy(p => p.Index).First().FileName,
                        decision, plan.Revision,
                        async (_, evidence) =>
                        {
                            ct.ThrowIfCancellationRequested();
                            WorkflowQueueIdentity? peer = expectedPublisherFiles is not null
                                ? RequireTextWeightsReview(plan) : null;
                            await ensureAdmissionAsync(expectedPublisherFiles is not null && peer is { } reviewedPeer
                                ? token => ModelDownloadClient.Current.ReadReviewedOnboardingAdviceAsync(reviewedPeer, token)
                                : null);
                            ct.ThrowIfCancellationRequested();
                            if (expectedPublisherFiles is null)
                                peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                            var request = new ModelDownloadPlanRequest
                            {
                                RepoId = plan.RepoId,
                                Quantization = choice.Quantization,
                                SetName = choice.SetName,
                                Directory = choice.Directory,
                                PartCount = choice.PartCount,
                                Revision = plan.Revision,
                                ExpectedPublisherFiles = expectedPublisherFiles?.ToList(),
                                LicenseEvidence = evidence
                            };
                            ModelDownloadClient client = ModelDownloadClient.Current;
                            IReadOnlyList<ModelDownloadStatus> started;
                            try
                            {
                                started = expectedPublisherFiles is not null
                                    ? await client.StartReviewedTextWeightsPlanAsync(RequireTextWeightsReview(plan), request, ct)
                                    : peer is null ? await client.StartDownloadPlanAsync(request, ct)
                                        : await client.StartReviewedOnboardingPlanAsync(peer, request, ct);
                            }
                            catch (GuidedTextWeightsQuotaRefusedException)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (_reviewedTextWeights is not { } current || !ReferenceEquals(current.Plan, plan)
                                    || current.Peer != peer || PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                                    throw new System.IO.InvalidDataException("The guided quota result no longer matches this review.");
                                throw;
                            }
                            AdmittedDownloadOwner = peer is null ? null : OwnerOf(peer);
                            ids.AddRange(started.Select(s => s.Id));
                        }, guidedTextWeights: expectedPublisherFiles);
                    return queued ? ids : null;
                });

            public async Task<IReadOnlyList<ModelDownloadStatus>> ListDownloadsAsync(CancellationToken ct) =>
                await ModelDownloadClient.Current.ListDownloadsAsync(ct);

            private static WorkflowQueueIdentity RequireDownloadPeer(AutoSetupDownloadOwner owner, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                WorkflowQueueIdentity? peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                if (peer is null || OwnerOf(peer) != owner)
                    throw new OnboardingDownloadCoreChangedException();
                return peer;
            }

            public async Task<IReadOnlyList<ModelDownloadStatus>> ListReviewedDownloadsAsync(
                AutoSetupDownloadOwner owner, CancellationToken ct) =>
                await ModelDownloadClient.Current.ReadReviewedOnboardingDownloadsAsync(RequireDownloadPeer(owner, ct), ct)
                    .ConfigureAwait(false);

            public async Task<ChatRoutingPreferenceDto?> ReadReviewedChatPreferenceAsync(
                AutoSetupDownloadOwner owner, CancellationToken ct) =>
                await ModelDownloadClient.Current.ReadReviewedOnboardingChatPreferenceAsync(RequireDownloadPeer(owner, ct), ct)
                    .ConfigureAwait(false);

            public Task<RoleAutoAssignResponse> AutoAssignReviewedRolesAsync(AutoSetupDownloadOwner owner, CancellationToken ct) =>
                ModelDownloadClient.Current.AssignReviewedOnboardingRolesAsync(RequireDownloadPeer(owner, ct), ct);

            public async Task<IReadOnlyList<string>> SettleDownloadsAsync(AutoSetupDownloadOwner owner,
                IReadOnlyList<string> ids, bool requestStop, CancellationToken ct)
            {
                WorkflowQueueIdentity? peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                if (peer is null || OwnerOf(peer) != owner) return Array.Empty<string>();
                var exact = OnboardingDownloadCancellationEvidence.ExactIds(ids);
                if (exact.Count == 0) return Array.Empty<string>();

                ModelDownloadClient client = ModelDownloadClient.Current;
                if (requestStop)
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stop.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        await Parallel.ForEachAsync(exact, new ParallelOptions
                        {
                            MaxDegreeOfParallelism = 4,
                            CancellationToken = stop.Token
                        }, async (id, token) =>
                        {
                            try { await client.RequestReviewedOnboardingStopAsync(peer, id, token).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { /* Unconfirmed. Continue with other receipts. */ }
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }

                using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                read.CancelAfter(TimeSpan.FromSeconds(4));
                var rows = await client.ReadReviewedOnboardingDownloadsAsync(peer, read.Token).ConfigureAwait(false);
                return OnboardingDownloadCancellationEvidence.TerminalIds(exact, rows);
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
                try { return await RuntimeManagerClient.Current.GetStatusAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Write("Auto setup hardware read failed: " + ex.Message);
                }

                return null;
            }
        }
    }
}
