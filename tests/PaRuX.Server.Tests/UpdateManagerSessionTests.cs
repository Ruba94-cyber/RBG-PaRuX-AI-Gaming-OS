using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UpdateManagerSessionTests
{
    [Fact]
    public void StaleReadbackCannotReopenThePreviousCardOrEndTheCurrentCheck()
    {
        var scope = new UpdateManagerSession();
        object old = scope.BeginRefresh()!;
        object current = scope.BeginRefresh()!;
        scope.EndRefresh(old);
        Assert.False(scope.IsCurrent(old));
        Assert.True(scope.IsCurrent(current));
        Assert.Null(scope.BeginAction(old));
        Assert.Null(scope.BeginAction(current));
        scope.EndRefresh(current);
        Assert.NotNull(scope.BeginAction(current));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefreshOrHideDiscardsOutstandingConsentAndDefersNewWorkUntilReleased(bool refresh)
    {
        var scope = new UpdateManagerSession();
        object card = Publish(scope);
        var review = scope.BeginAction(card)!;
        Assert.Null(scope.BeginAction(card));
        if (refresh) Assert.Null(scope.BeginRefresh());
        else scope.Hide();
        Assert.False(scope.AcceptConsent(review));
        Assert.Null(scope.BeginAction(card));
        Assert.Equal(refresh, scope.EndAction(review));
        Assert.NotNull(scope.BeginAction(Publish(scope)));
    }

    [Fact]
    public void ApprovedTransferSurvivesADeferredRefreshButNotViewRetirement()
    {
        var scope = new UpdateManagerSession();
        object card = Publish(scope);
        var transfer = scope.BeginAction(card)!;
        Assert.True(scope.AcceptConsent(transfer));
        Assert.False(scope.AcceptConsent(transfer));
        Assert.Null(scope.BeginRefresh());
        Assert.True(scope.IsCurrent(transfer));
        scope.Hide();
        Assert.False(scope.IsCurrent(transfer));
        Assert.Null(scope.BeginRefresh());
        Assert.True(scope.EndAction(transfer));
        var next = scope.BeginAction(Publish(scope))!;
        Assert.False(scope.EndAction(transfer));
        Assert.False(scope.AcceptConsent(transfer));
        Assert.True(scope.AcceptConsent(next));
    }

    [Fact]
    public void AnMsiCardTakesAPrivateCopyOfExactManifestAndAsset()
    {
        var release = new AppReleaseStatus
        {
            UpdateAvailable = true, SecureInstallerReady = true, SignedEnvelopeJson = "envelope A",
            InstallerAssetApiUrl = "asset A",
            SignedManifest = new()
            {
                Version = "4.12.0", Architecture = "win-x64", SourceCommit = "source A",
                PackageUrl = "package A", PackageSha256 = "digest A", PackageSizeBytes = 123
            }
        };
        var card = ReviewedMsiUpdate.Capture(release)!;
        release.SignedManifest.Version = "4.13.0";
        release.SignedManifest.SourceCommit = "source B";
        release.SignedManifest.PackageUrl = "package B";
        release.SignedManifest.PackageSha256 = "digest B";
        release.SignedManifest.PackageSizeBytes = 456;
        release.SignedEnvelopeJson = "envelope B";
        release.InstallerAssetApiUrl = "asset B";

        var first = card.ToDownloadRequest();
        Assert.Equal("4.12.0", first.SignedManifest!.Version);
        Assert.Equal("source A", first.SignedManifest.SourceCommit);
        Assert.Equal("package A", first.SignedManifest.PackageUrl);
        Assert.Equal("digest A", first.SignedManifest.PackageSha256);
        Assert.Equal(123, first.SignedManifest.PackageSizeBytes);
        Assert.Equal("envelope A", first.SignedEnvelopeJson);
        Assert.Equal("asset A", first.InstallerAssetApiUrl);
        first.SignedManifest.Version = "changed";
        Assert.Equal("4.12.0", card.ToDownloadRequest().SignedManifest!.Version);
    }

    [Theory]
    [InlineData(false, true, true, "valid")]
    [InlineData(true, false, true, "valid")]
    [InlineData(true, true, false, "valid")]
    [InlineData(true, true, true, null)]
    [InlineData(true, true, true, " ")]
    public void MissingApplicationEligibilityDoesNotCreateACard(bool update, bool ready, bool manifest, string? envelope)
    {
        var release = new AppReleaseStatus
        {
            UpdateAvailable = update, SecureInstallerReady = ready, SignedEnvelopeJson = envelope,
            SignedManifest = manifest ? new() : null
        };
        Assert.Null(ReviewedMsiUpdate.Capture(release));
    }

    [Theory]
    [InlineData(true, "verified-release", "Application release information checked.", "Informazioni sul rilascio dell’app controllate.")]
    [InlineData(false, "managed-by-store", "managed by Microsoft Store", "gestiti da Microsoft Store")]
    [InlineData(false, "disabled-corporate-offline", "disabled in Corporate Offline", "disattivati in Corporate Offline")]
    [InlineData(false, "timeout", "Application update availability is unknown.", "La disponibilità di aggiornamenti dell’app non è nota.")]
    [InlineData(false, "forbidden-or-rate-limited", "Application update availability is unknown.", "La disponibilità di aggiornamenti dell’app non è nota.")]
    [InlineData(false, "verified-release", "Application update availability is unknown.", "La disponibilità di aggiornamenti dell’app non è nota.")]
    [InlineData(true, "unknown-state", "Application update availability is unknown.", "La disponibilità di aggiornamenti dell’app non è nota.")]
    public void Refresh_summary_distinguishes_verified_policy_skipped_and_unconfirmed_discovery(
        bool succeeded, string state, string english, string italian)
    {
        var release = new AppReleaseStatus { CheckSucceeded = succeeded, DiscoveryState = state };
        var report = new UpdateManagerRefreshReport(UpdateManagerRefreshReport.ReleaseState(release),
            UpdateSectionReadState.Read, UpdateSectionReadState.Unavailable);
        string en = report.Summary(italian: false);
        string it = report.Summary(italian: true);
        Assert.Contains(english, en);
        Assert.Contains(italian, it);
        Assert.Contains("Runtime inventory read. Model inventory unavailable.", en);
        Assert.Contains("Inventario dei runtime letto. Inventario dei modelli non disponibile.", it);
        Assert.EndsWith("This check did not install anything.", en);
        Assert.EndsWith("Questo controllo non ha installato nulla.", it);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_section_failure_cannot_erase_or_skip_the_independent_sections(int fails)
    {
        var order = new List<string>();
        var report = await UpdateManagerRefreshReport.ReadAsync(() => true, Section("app", 0), Section("runtime", 1), Section("models", 2));
        Assert.NotNull(report);
        Assert.Equal(new[] { "app", "runtime", "models" }, order.Where(s => !s.EndsWith(" unavailable")));
        Assert.Single(order.Where(s => s.EndsWith(" unavailable")));
        var states = new[] { report.Application, report.Components, report.Models };
        Assert.Equal(UpdateSectionReadState.Unavailable, states[fails]);
        Assert.Equal(2, states.Count(s => s == UpdateSectionReadState.Read));

        UpdateManagerRefreshReport.Section Section(string name, int index) => new(() =>
        {
            order.Add(name);
            return index == fails ? Task.FromException<UpdateSectionReadState>(new IOException("fixture"))
                : Task.FromResult(UpdateSectionReadState.Read);
        }, () => order.Add(name + " unavailable"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retired_visit_publishes_neither_late_failure_nor_later_section(bool throws)
    {
        var lease = new UpdateManagerSession();
        object revision = lease.BeginRefresh()!;
        var pending = new TaskCompletionSource<UpdateSectionReadState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notCurrent = new UpdateManagerRefreshReport.Section(
            () => throw new Exception("Retired visit began another section."),
            () => throw new Exception("Retired visit wrote a section message."));
        var report = UpdateManagerRefreshReport.ReadAsync(() => lease.IsCurrent(revision),
            new(() => pending.Task, notCurrent.MarkUnavailable), notCurrent, notCurrent);
        lease.Hide();
        if (throws) pending.SetException(new IOException("fixture"));
        else pending.SetResult(UpdateSectionReadState.Read);
        Assert.Null(await report);
    }

    [Fact]
    public void View_uses_section_report_and_preserves_explicit_installer_action()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "UpdateManagerView.cs"));
        Assert.Contains("UpdateManagerRefreshReport.ReadAsync(", view);
        Assert.Contains("_status.Text = report.Summary(UiText.IsItalian)", view);
        Assert.Contains("state == UpdateSectionReadState.Read && ReviewedMsiUpdate.Capture(release)", view);
        Assert.Contains("install.Click += async (_, _) => await RunReviewedActionAsync(revision, action => InstallAppUpdateAsync(reviewed, action))", view);
        Assert.Contains("|| !_session.AcceptConsent(action)) return;", view);
        Assert.DoesNotContain("Update state refreshed. No update is applied without an explicit action.", view);
    }

    [Theory]
    [InlineData("NotDispatched", "did not contact the installer helper", "non ha contattato l'helper")]
    [InlineData("PreparationCancelled", "cancelled before contacting", "annullata prima di contattare")]
    [InlineData("ApprovalCancelled", "did not start the installer helper", "non ha avviato l'helper")]
    [InlineData("ProtectedHandoffAccepted", "Installation is not yet confirmed", "L'installazione non è ancora confermata")]
    [InlineData("Unconfirmed", "Do not retry", "Non riprovare")]
    [InlineData("100", "Do not retry", "Non riprovare")]
    public void Msi_handoff_captions_report_observation_and_never_claim_final_installation(
        string observation, string english, string italian)
    {
        var outcome = Enum.Parse<MsiHandoffObservation>(observation);
        Assert.Contains(english, MsiHandoffPresentation.Caption(outcome, italian: false));
        Assert.Contains(italian, MsiHandoffPresentation.Caption(outcome, italian: true));
    }

    [Fact]
    public void Installer_observation_is_separate_from_dispatch_and_shutdown()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "UpdateManagerView.cs"));
        int begin = view.IndexOf("private async Task InstallAppUpdateAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task RefreshComponentsAsync(", begin, StringComparison.Ordinal);
        string action = view[begin..end];
        Assert.Contains("ReferenceEquals(XamlRoot, reviewRoot) && _session.IsCurrent(action)", action);
        Assert.Contains("try { started = Process.Start(helperInfo); }", action);
        Assert.Contains("catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)", action);
        Assert.Contains("if (bootstrap.ExitCode != 0)", action);
        Assert.Contains("Report(handoff);\n                global::PaRuX.App.ExitApplication();", action.Replace("\r\n", "\n"));
        Assert.DoesNotContain("ex.Message", action);
        Assert.DoesNotContain("Nothing was installed", action);
    }

    private static object Publish(UpdateManagerSession scope)
    {
        object revision = scope.BeginRefresh()!;
        scope.EndRefresh(revision);
        return revision;
    }
}
