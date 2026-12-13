using System;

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
}
