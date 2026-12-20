using System;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    // One UI-thread-owned visit/action lease. No background work or installation authority.
    internal sealed class UpdateManagerSession
    {
        private object? _viewRevision;
        private bool _refreshing;
        private bool _refreshDeferred;
        private ActionLease? _action;

        internal sealed class ActionLease(object viewRevision)
        {
            internal object ViewRevision { get; } = viewRevision;
            internal bool ConsentAccepted { get; set; }
        }

        internal object? BeginRefresh()
        {
            if (_action is not null)
            {
                _refreshDeferred = true;
                // A new check invalidates an outstanding review, not a transfer already approved.
                if (!_action.ConsentAccepted) _viewRevision = null;
                return null;
            }

            _refreshing = true;
            return _viewRevision = new object();
        }

        internal bool IsCurrent(object revision) => ReferenceEquals(_viewRevision, revision);

        internal void EndRefresh(object revision)
        {
            if (IsCurrent(revision)) _refreshing = false;
        }

        internal ActionLease? BeginAction(object revision)
        {
            if (_refreshing || _action is not null || !IsCurrent(revision)) return null;
            return _action = new ActionLease(revision);
        }

        internal bool IsCurrent(ActionLease action) =>
            ReferenceEquals(_action, action) && IsCurrent(action.ViewRevision);

        internal bool AcceptConsent(ActionLease action)
        {
            if (!IsCurrent(action) || action.ConsentAccepted) return false;
            action.ConsentAccepted = true;
            return true;
        }

        internal bool EndAction(ActionLease action)
        {
            if (!ReferenceEquals(_action, action)) return false;
            _action = null;
            bool refresh = _refreshDeferred;
            _refreshDeferred = false;
            return refresh;
        }

        internal void Hide()
        {
            _viewRevision = null;
            _refreshing = false;
            _refreshDeferred = false;
        }
    }

    internal enum UpdateSectionReadState { Read, Unavailable, StoreManaged, CorporateOffline }

    /// <summary>What was observed on this refresh; never a download or installation receipt.</summary>
    internal sealed record UpdateManagerRefreshReport(
        UpdateSectionReadState Application, UpdateSectionReadState Components, UpdateSectionReadState Models)
    {
        internal readonly record struct Section(
            Func<Task<UpdateSectionReadState>> Read, Action MarkUnavailable);

        internal static UpdateSectionReadState ReleaseState(AppReleaseStatus release) =>
            (release.CheckSucceeded, release.DiscoveryState) switch
            {
                (true, "verified-release") => UpdateSectionReadState.Read,
                (false, "managed-by-store") => UpdateSectionReadState.StoreManaged,
                (false, "disabled-corporate-offline") => UpdateSectionReadState.CorporateOffline,
                _ => UpdateSectionReadState.Unavailable
            };

        internal static async Task<UpdateManagerRefreshReport?> ReadAsync(
            Func<bool> ownsView, Section app, Section components, Section models)
        {
            if (!ownsView()) return null;
            var appState = await ReadSectionAsync(app);
            if (!ownsView()) return null;
            var componentsState = await ReadSectionAsync(components);
            if (!ownsView()) return null;
            var modelsState = await ReadSectionAsync(models);
            return ownsView() ? new(appState, componentsState, modelsState) : null;

            async Task<UpdateSectionReadState> ReadSectionAsync(Section section)
            {
                try { return await section.Read(); }
                catch (Exception)
                {
                    if (ownsView()) section.MarkUnavailable();
                    return UpdateSectionReadState.Unavailable;
                }
            }
        }

        internal string Summary(bool italian)
        {
            string T(string en, string it) => italian ? it : en;
            string application = Application switch
            {
                UpdateSectionReadState.Read => T("Application release information checked.", "Informazioni sul rilascio dell’app controllate."),
                UpdateSectionReadState.StoreManaged => T("Application updates are managed by Microsoft Store.", "Gli aggiornamenti dell’app sono gestiti da Microsoft Store."),
                UpdateSectionReadState.CorporateOffline => T("Application updates are disabled in Corporate Offline.", "Gli aggiornamenti dell’app sono disattivati in Corporate Offline."),
                _ => T("Application update availability is unknown.", "La disponibilità di aggiornamenti dell’app non è nota.")
            };
            string components = Components == UpdateSectionReadState.Read
                ? T("Runtime inventory read.", "Inventario dei runtime letto.")
                : T("Runtime inventory unavailable.", "Inventario dei runtime non disponibile.");
            string models = Models == UpdateSectionReadState.Read
                ? T("Model inventory read.", "Inventario dei modelli letto.")
                : T("Model inventory unavailable.", "Inventario dei modelli non disponibile.");
            return application + " " + components + " " + models + " "
                + T("This check did not install anything.", "Questo controllo non ha installato nulla.");
        }
    }

    // Deep snapshot of the exact signed package and download source reviewed on this card.
    // The existing client/helper still verify all trust, edition, package and handoff requirements.
    internal sealed record ReviewedMsiUpdate(
        int SchemaVersion, string Version, string Architecture, string SourceCommit, string PackageUrl,
        string PackageSha256, long PackageSizeBytes, DateTime IssuedUtc, string? ReleaseNotesUrl,
        string EnvelopeJson, string? InstallerAssetApiUrl)
    {
        internal static ReviewedMsiUpdate? Capture(AppReleaseStatus release)
        {
            if (!release.UpdateAvailable || !release.SecureInstallerReady
                || release.SignedManifest is not { } m || string.IsNullOrWhiteSpace(release.SignedEnvelopeJson))
                return null;
            return new(m.SchemaVersion, m.Version, m.Architecture, m.SourceCommit, m.PackageUrl,
                m.PackageSha256, m.PackageSizeBytes, m.IssuedUtc, m.ReleaseNotesUrl,
                release.SignedEnvelopeJson, release.InstallerAssetApiUrl);
        }

        internal AppReleaseStatus ToDownloadRequest() => new()
        {
            UpdateAvailable = true,
            SecureInstallerReady = true,
            SignedEnvelopeJson = EnvelopeJson,
            InstallerAssetApiUrl = InstallerAssetApiUrl,
            SignedManifest = new()
            {
                SchemaVersion = SchemaVersion,
                Version = Version,
                Architecture = Architecture,
                SourceCommit = SourceCommit,
                PackageUrl = PackageUrl,
                PackageSha256 = PackageSha256,
                PackageSizeBytes = PackageSizeBytes,
                IssuedUtc = IssuedUtc,
                ReleaseNotesUrl = ReleaseNotesUrl
            }
        };
    }

    internal enum MsiHandoffObservation
    {
        NotDispatched,
        PreparationCancelled,
        ApprovalCancelled,
        Unconfirmed,
        ProtectedHandoffAccepted
    }

    // A bootstrap observation is not a Windows Installer completion receipt.
    internal static class MsiHandoffPresentation
    {
        internal static string Caption(MsiHandoffObservation observation, bool italian)
        {
            string T(string en, string it) => italian ? it : en;
            return observation switch
            {
                MsiHandoffObservation.PreparationCancelled => T(
                    "Update preparation was cancelled before contacting the installer helper.",
                    "Preparazione dell'aggiornamento annullata prima di contattare l'helper di installazione."),
                MsiHandoffObservation.ApprovalCancelled => T(
                    "Administrator approval was cancelled. This request did not start the installer helper.",
                    "Approvazione dell'amministratore annullata. Questa richiesta non ha avviato l'helper di installazione."),
                MsiHandoffObservation.ProtectedHandoffAccepted => T(
                    "The protected updater accepted the handoff. PaRuX will request to close. Installation is not yet confirmed.",
                    "L'updater protetto ha accettato il passaggio. PaRuX richiederà la chiusura. L'installazione non è ancora confermata."),
                MsiHandoffObservation.NotDispatched => T(
                    "Update preparation did not finish. This request did not contact the installer helper.",
                    "La preparazione dell'aggiornamento non è terminata. Questa richiesta non ha contattato l'helper di installazione."),
                _ => T(
                    "The installer helper outcome could not be confirmed. Do not retry until you have checked whether this update is already in progress or applied.",
                    "Impossibile confermare l'esito dell'helper di installazione. Non riprovare prima di verificare se l'aggiornamento sia già in corso o applicato.")
            };
        }
    }
}
