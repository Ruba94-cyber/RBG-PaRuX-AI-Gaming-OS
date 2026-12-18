using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Restricts already-authenticated device/browser principals. Never replaces authentication
/// or any desktop-owner, paired-device, browser, Corporate or tunnel boundary.</summary>
public sealed class PrincipalRoleStore
{
    internal const int MaximumEntries = 500;
    internal const string StaleRole = "The role changed. Review the refreshed role before trying again.";
    internal const string WebHandlePrefix = "web:sha256:";
    private const long MaxFileBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(true, true);
    // Test UTF-32 before UTF-16: the little-endian preambles share their first bytes.
    private static readonly Encoding[] RecognizedPreambles =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true), StrictUtf8
    ];
    private readonly string _path;
    private readonly bool _corporate;
    private readonly InFlightRequestRegistry _inFlight;
    private readonly Action<string, string, string> _recordAudit;
    private readonly object _gate = new();
    private readonly object _auditGate = new();
    private readonly Queue<RoleAuditTransition> _pendingRoleAudit = new();
    // A replacement row gets a new in-memory revision, including role ABA. Unchanged rows
    // retain theirs; no additional durable row or identifier is created.
    private readonly ConditionalWeakTable<PrincipalRoleEntry, RoleRevision> _roleRevisions = new();

    private sealed record RoleRevision(string Value);
    private sealed record RoleAuditTransition(string Key, string Before, string After, bool InitiallyReady, bool IsBlockPin = false)
    {
        internal bool Ready { get; set; } = InitiallyReady;
    }
    private List<PrincipalRoleEntry> _items = new();
    private bool _healthy = true;

    public PrincipalRoleStore() : this(Path.Combine(ServerState.StateDirectory, "principal-roles.json"), CorporateMode.IsActive) { }
    public PrincipalRoleStore(string path) : this(path, false) { }

    internal PrincipalRoleStore(string path, bool corporate, InFlightRequestRegistry? inFlight = null,
        Action<string, string, string>? recordAudit = null)
    {
        _path = Path.GetFullPath(path);
        _corporate = corporate;
        _inFlight = inFlight ?? InFlightRequestRegistry.Shared;
        _recordAudit = recordAudit ?? AuditLogService.TryRecord;
        try
        {
            // File.Exists swallows access failures. Read attributes explicitly so
            // an inaccessible policy can never be mistaken for an absent one.
            FileAttributes attributes;
            try { attributes = File.GetAttributes(_path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                new FileInfo(_path).Length > MaxFileBytes)
                throw new InvalidDataException("Invalid role policy file.");
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length <= 0 || length > MaxFileBytes) throw new InvalidDataException("Invalid role policy file length.");
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Role policy changed while it was read.");
            // Keep the accepted BOM encodings without turning malformed
            // bytes into U+FFFD inside an identity or policy field.
            using JsonDocument doc = JsonDocument.Parse(DecodePolicyText(bytes));
            if (doc.RootElement.ValueKind != JsonValueKind.Array
                || doc.RootElement.GetArrayLength() > MaximumEntries)
                throw new InvalidDataException("Invalid role policy rows.");
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid role policy entry.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty field in item.EnumerateObject())
                {
                    if (!names.Add(field.Name))
                        throw new InvalidDataException("Duplicate role policy property.");
                    if (field.Name.Equals(nameof(PrincipalRoleEntry.PrincipalId), StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals(nameof(PrincipalRoleEntry.Role), StringComparison.OrdinalIgnoreCase))
                    {
                        if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is null)
                            throw new InvalidDataException("Invalid role policy text field.");
                    }
                }
                // No data migration or omitted field can imply a grant.
                // PrincipalRoleEntry's wire default is not a policy decision.
                if (!names.Contains(nameof(PrincipalRoleEntry.PrincipalId))
                    || !names.Contains(nameof(PrincipalRoleEntry.Role)))
                    throw new InvalidDataException("Missing explicit role policy fields.");
            }
            var items = doc.RootElement.Deserialize<List<PrincipalRoleEntry>>(JsonOptions);
            if (items == null || items.Count > MaximumEntries ||
                items.Any(e => e == null || !ValidPrincipal(e.PrincipalId) || !PrincipalRoles.IsValid(e.Role)))
                throw new InvalidDataException("Invalid role policy entries.");
            // Legacy policy files remain readable, but the owner list and
            // every subsequent write use a non-authentication handle.
            foreach (PrincipalRoleEntry item in items)
                item.PrincipalId = PolicyKey(item.PrincipalId);
            if (items.Select(e => e.PrincipalId).Distinct(StringComparer.Ordinal).Count() != items.Count)
                throw new InvalidDataException("Duplicate role policy entries after normalizing browser handles.");
            _items = items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or DecoderFallbackException or InvalidOperationException)
        {
            _healthy = false; // never silently upgrade a previously restricted principal
        }
    }

    private static string DecodePolicyText(ReadOnlySpan<byte> bytes)
    {
        foreach (Encoding encoding in RecognizedPreambles)
            if (bytes.StartsWith(encoding.Preamble))
                return encoding.GetString(bytes[encoding.Preamble.Length..]);
        return StrictUtf8.GetString(bytes);
    }

    public static bool ValidPrincipal(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 120 && !id.Any(char.IsControl)
        && (id.StartsWith("device:", StringComparison.Ordinal) || id.StartsWith("web:", StringComparison.Ordinal))
        && id.IndexOf(':') < id.Length - 1;

    internal static bool IsWebPolicyHandle(string principal) =>
        principal.Length == WebHandlePrefix.Length + 64
        && principal.StartsWith(WebHandlePrefix, StringComparison.Ordinal)
        && principal.AsSpan(WebHandlePrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string PolicyKey(string principal)
    {
        if (!principal.StartsWith("web:", StringComparison.Ordinal) || IsWebPolicyHandle(principal)) return principal;
        // The entire typed principal is hashed, matching the existing audit
        // fingerprint. Browser authentication itself is not changed.
        return WebHandlePrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(principal)));
    }

    private string DefaultRole => _corporate ? PrincipalRoles.Blocked : PrincipalRoles.Operator;

    public PrincipalRolePolicyStatus PolicyStatus()
    {
        lock (_gate) return new(_corporate, _healthy, _healthy ? DefaultRole : PrincipalRoles.Blocked);
    }

    internal PrincipalRolePolicyStatus PolicyStatusForPairedDevices(RemoteAccessService remote)
    {
        if (!_corporate) return PolicyStatus();
        // Do not take the remote inventory lock inside the role store lock.
        var devices = remote.CapturePairedDeviceRoles(MaximumEntries);
        lock (_gate)
        {
            var status = new PrincipalRolePolicyStatus(_corporate, _healthy, _healthy ? DefaultRole : PrincipalRoles.Blocked);
            if (devices is null || devices.Any(device => !ValidPrincipal("device:" + device.Id))
                || devices.Select(device => device.Id).Distinct(StringComparer.Ordinal).Count() != devices.Count)
                return status;

            // Match the exact captured registry IDs to the current policy under
            // this lock. Count only device entries, never browser handles.
            var deviceRules = _healthy ? _items.Where(row => row.PrincipalId.StartsWith("device:", StringComparison.Ordinal))
                .ToDictionary(row => row.PrincipalId, row => row.Role, StringComparer.Ordinal) : null;
            int operators = 0, viewers = 0, blocked = 0, expired = 0;
            int explicitBlocks = 0, defaultBlocks = 0, expiredWithRule = 0, matchingRules = 0;
            foreach (var device in devices)
            {
                string? rule = null;
                if (deviceRules?.TryGetValue("device:" + device.Id, out rule) == true) matchingRules++;
                if (device.Expired)
                {
                    expired++;
                    if (rule is not null) expiredWithRule++;
                    continue;
                }

                switch (rule ?? PrincipalRoles.Blocked)
                {
                    case PrincipalRoles.Operator: operators++; break;
                    case PrincipalRoles.Viewer: viewers++; break;
                    default:
                        blocked++;
                        if (rule is null) defaultBlocks++; else explicitBlocks++;
                        break;
                }
            }

            return status with
            {
                PairedDeviceRoles = new(operators, viewers, blocked, expired),
                PairedDevicePolicy = deviceRules is null ? null
                    : new(explicitBlocks, defaultBlocks, expiredWithRule, deviceRules.Count - matchingRules)
            };
        }
    }

    internal CorporateDeviceAccessExplanation? ReviewCorporateDeviceAccess(
        RemoteAccessService remote, CorporateDeviceAccessReview review)
    {
        if (!_corporate || remote.ObserveReviewedDevice(review) is not { } before) return null;
        string principal = "device:" + review.PairingId;
        CorporateDevicePolicyDecision decision;
        string? revision = null;
        lock (_gate)
        {
            if (!_healthy) decision = CorporateDevicePolicyDecision.UnreadablePolicy;
            else
            {
                var current = _items.FirstOrDefault(row => row.PrincipalId == principal);
                decision = CorporateDecision(current);
                if (current is not null) revision = RevisionOf(current);
            }
        }
        // Do not nest store locks. The same recorded expiry and registry
        // revision must bracket the policy read; neither is a live connection.
        if (decision == CorporateDevicePolicyDecision.Unknown || remote.ObserveReviewedDevice(review) != before)
            return null;
        return new(review.ReviewId, before.Expired, decision) { RoleRevision = revision, PairingRevision = before.RegistryRevision };
    }

    private static CorporateDevicePolicyDecision CorporateDecision(PrincipalRoleEntry? current) => current?.Role switch
    {
        null => CorporateDevicePolicyDecision.DefaultBlock,
        PrincipalRoles.Blocked => CorporateDevicePolicyDecision.ExplicitBlock,
        PrincipalRoles.Viewer => CorporateDevicePolicyDecision.ExplicitViewer,
        PrincipalRoles.Operator => CorporateDevicePolicyDecision.ExplicitOperator,
        _ => CorporateDevicePolicyDecision.Unknown
    };

    internal CorporateUnpairedDeviceRules? ReviewUnpairedDeviceRules(RemoteAccessService remote) =>
        ReviewUnpairedDeviceRules(remote.CaptureRoleReviewPairings, remote.IsRoleReviewPairingRevisionCurrent);

    internal CorporateUnpairedDeviceRules? ReviewUnpairedDeviceRules(
        Func<RemoteAccessService.RoleReviewPairings?> capture, Func<string, bool> remainsCurrent)
    {
        if (!_corporate || capture() is not { } before) return null;
        CorporateUnpairedDeviceRules report;
        lock (_gate)
        {
            if (!_healthy) return null;
            var operators = new RuleReviewGroup();
            var viewers = new RuleReviewGroup();
            var blocked = new RuleReviewGroup();
            DateTime now = DateTime.UtcNow;
            foreach (PrincipalRoleEntry entry in _items)
            {
                if (!entry.PrincipalId.StartsWith("device:", StringComparison.Ordinal)
                    || before.DeviceIds.Contains(entry.PrincipalId["device:".Length..])) continue;

                RuleReviewGroup? group = entry.Role switch
                {
                    PrincipalRoles.Operator => operators,
                    PrincipalRoles.Viewer => viewers,
                    PrincipalRoles.Blocked => blocked,
                    _ => null
                };
                if (group is null) return null;
                group.Count++;
                if (entry.GrantedUtc != default && entry.GrantedUtc.Kind == DateTimeKind.Utc && entry.GrantedUtc <= now)
                {
                    group.ConfirmedDates++;
                    if (group.Earliest is null || entry.GrantedUtc < group.Earliest)
                        group.Earliest = entry.GrantedUtc;
                }
            }
            report = new(operators.Build(), viewers.Build(), blocked.Build());
        }
        // Same generation must bracket the policy read; do not nest store locks
        // or turn an unknown inventory into a claim of absence.
        return remainsCurrent(before.Revision) ? report : null;
    }

    private sealed class RuleReviewGroup
    {
        internal int Count;
        internal int ConfirmedDates;
        internal DateTime? Earliest;

        internal CorporateUnpairedRuleGroup Build() => new(Count, ConfirmedDates, Earliest);
    }

    internal CorporateUnpairedGrantOffers? CaptureUnpairedGrantOffers(RemoteAccessService remote)
    {
        if (!_corporate || remote.CaptureRoleReviewPairings() is not { } before) return null;
        CorporateUnpairedGrantOffer[] offers;
        lock (_gate)
        {
            if (!_healthy) return null;
            var captured = new List<CorporateUnpairedGrantOffer>();
            DateTime now = DateTime.UtcNow;
            foreach (PrincipalRoleEntry row in _items)
            {
                if (!CorporateUnpairedGrantOffer.IsRevocableGrant(row.Role)
                    || !TryCanonicalDeviceId(row.PrincipalId, out string id) || before.DeviceIds.Contains(id))
                    continue;
                string fingerprint = CorporateAuditMiddleware.Actor(row.PrincipalId)["device:".Length..];
                DateTime? recorded = row.GrantedUtc != default && row.GrantedUtc.Kind == DateTimeKind.Utc
                    && row.GrantedUtc <= now ? row.GrantedUtc : null;
                captured.Add(new(fingerprint, RevisionOf(row), row.Role, recorded));
            }
            offers = captured.OrderBy(row => row.Fingerprint, StringComparer.Ordinal).ToArray();
        }
        var snapshot = new CorporateUnpairedGrantOffers(before.Revision, offers);
        return remote.IsRoleReviewPairingRevisionCurrent(before.Revision) && snapshot.IsValid() ? snapshot : null;
    }

    private static bool TryCanonicalDeviceId(string principal, out string id)
    {
        id = principal.StartsWith("device:", StringComparison.Ordinal) ? principal["device:".Length..] : string.Empty;
        return CorporateExpiredPairingInventory.IsCanonicalIdentifier(id);
    }

    internal enum UnpairedGrantBlockOutcome { Blocked, Stale, Unavailable }

    internal UnpairedGrantBlockOutcome BlockReviewedUnpairedGrant(
        RemoteAccessService remote, CorporateUnpairedGrantBlockRequest review)
    {
        if (!_corporate || !review.IsValid()) return UnpairedGrantBlockOutcome.Unavailable;
        if (!remote.IsRoleReviewPairingRevisionCurrent(review.RegistryRevision)) return UnpairedGrantBlockOutcome.Stale;
        InFlightRequestRegistry.DeferredRevocation? revocation;
        lock (_gate)
        {
            if (!_healthy) return UnpairedGrantBlockOutcome.Unavailable;
            int index = _items.FindIndex(row => CorporateUnpairedGrantOffer.IsRevocableGrant(row.Role)
                && _roleRevisions.TryGetValue(row, out RoleRevision? version) && version.Value == review.RuleRevision);
            if (index < 0) return UnpairedGrantBlockOutcome.Stale;
            PrincipalRoleEntry admitted = _items[index];
            if (admitted.Role != review.ExpectedRole || !TryCanonicalDeviceId(admitted.PrincipalId, out string id))
                return UnpairedGrantBlockOutcome.Stale;

            // Lock order is role then pairing only while publishing the
            // staged policy. No pairing path takes the role gate in reverse.
            var membership = RemoteAccessService.UnpairedRoleMembership.Unavailable;
            string key = admitted.PrincipalId;
            var next = _items.ToList();
            next[index] = new() { PrincipalId = key, Role = PrincipalRoles.Blocked, GrantedUtc = DateTime.UtcNow };
            if (!Persist(next, publishWithMembership: publish =>
                (membership = remote.ConfirmUnpairedRoleRule(review.RegistryRevision, id, publish))
                    == RemoteAccessService.UnpairedRoleMembership.Unpaired))
                return membership == RemoteAccessService.UnpairedRoleMembership.Changed
                    ? UnpairedGrantBlockOutcome.Stale : UnpairedGrantBlockOutcome.Unavailable;

            // The pairing gate has been released. Reserve withdrawal under the
            // role gate so a later regrant cannot join the older admissions.
            _pendingRoleAudit.Enqueue(new(key, admitted.Role, PrincipalRoles.Blocked, InitiallyReady: true));
            revocation = _inFlight.Detach("principal-role:" + key);
        }
        revocation?.Dispatch();
        FlushRoleAuditInCommitOrder();
        return UnpairedGrantBlockOutcome.Blocked;
    }

    private string RoleOfLocked(string principalId)
    {
        if (!_healthy || !ValidPrincipal(principalId)) return PrincipalRoles.Blocked;
        string key = PolicyKey(principalId);
        return _items.FirstOrDefault(e => e.PrincipalId == key)?.Role ?? DefaultRole;
    }

    public string RoleOf(string principalId)
    {
        lock (_gate) return RoleOfLocked(principalId);
    }

    public IReadOnlyList<PrincipalRoleEntry> List()
    {
        lock (_gate) return _items.Select(e => new PrincipalRoleEntry { PrincipalId = e.PrincipalId, Role = e.Role, GrantedUtc = e.GrantedUtc }).ToList();
    }

    /// <summary>Only the default role is omitted. Corporate grants must be explicit, including Operator.
    /// A damaged policy is preserved for owner/IT recovery rather than overwritten.</summary>
    public string? Set(string principalId, string role) => SetCore(principalId, role, desktopAuthorized: false);

    // Called only after the authenticated desktop-loopback owner predicate passes.
    internal string? SetAsDesktopOwner(string principalId, string role, string? expectedCurrentRole = null) =>
        SetCore(principalId, role, desktopAuthorized: true, expectedCurrentRole: expectedCurrentRole);

    internal string? SetReviewedCorporateDeviceRole(RemoteAccessService remote, SetReviewedCorporateDeviceRoleRequest request)
    {
        if (!_corporate || !request.IsValid()) return "Invalid reviewed Corporate device role.";
        return SetCore("device:" + request.Pairing.PairingId, request.Role, desktopAuthorized: true,
            reviewed: request, remote: remote);
    }

    private string? SetCore(string principalId, string role, bool desktopAuthorized, string? expectedCurrentRole = null,
        SetReviewedCorporateDeviceRoleRequest? reviewed = null, RemoteAccessService? remote = null)
    {
        if (!ValidPrincipal(principalId)) return "Roles apply to a paired device or browser session.";
        if (!PrincipalRoles.IsValid(role)) return "Role must be operator, viewer or blocked.";
        if (expectedCurrentRole is not null && !PrincipalRoles.IsValid(expectedCurrentRole))
            return "Expected role must be operator, viewer or blocked.";
        string key = PolicyKey(principalId);
        string previous;
        InFlightRequestRegistry.DeferredRevocation? revocation = null;
        lock (_gate)
        {
            if (!_healthy) return "Role policy is unreadable. Restore a valid policy file and restart Core before changing roles.";
            previous = RoleOfLocked(key);
            if (expectedCurrentRole is not null && expectedCurrentRole != previous) return StaleRole;
            if (reviewed is not null)
            {
                var current = _items.FirstOrDefault(row => row.PrincipalId == key);
                if (CorporateDecision(current) != reviewed.ExpectedDecision ||
                    (current is null ? null : RevisionOf(current)) != reviewed.ExpectedRevision)
                    return StaleRole;
            }
            bool effectiveRoleChanged = previous != role;
            bool explicitOwnerBlock = desktopAuthorized && role == PrincipalRoles.Blocked
                && !_items.Any(item => item.PrincipalId == key);
            if (!effectiveRoleChanged && !explicitOwnerBlock) return reviewed is null ? null : StaleRole;
            var next = _items.Where(e => e.PrincipalId != key).ToList();
            // Always retain an explicit blocked role, including in Corporate,
            // so that moving the data root to Standard cannot remove a denial.
            if (role != DefaultRole || role == PrincipalRoles.Blocked)
            {
                if (next.Count >= MaximumEntries) return "At most " + MaximumEntries + " role entries.";
                next.Add(new PrincipalRoleEntry { PrincipalId = key, Role = role, GrantedUtc = DateTime.UtcNow });
            }
            bool pairingChanged = false;
            if (!Persist(next, publishWithMembership: reviewed is null ? null : publish =>
            {
                bool exact = remote!.ConfirmActiveRolePairing(reviewed.Pairing, reviewed.PairingRevision, publish);
                pairingChanged = !exact;
                return exact;
            }))
                return pairingChanged ? StaleRole : "The role could not be saved.";
            if (desktopAuthorized && effectiveRoleChanged)
                _pendingRoleAudit.Enqueue(new(key, previous, role, InitiallyReady: true));
            else if (_corporate && explicitOwnerBlock)
                // A durable rule was added, but the effective role did not change.
                _pendingRoleAudit.Enqueue(new(key, previous, role, InitiallyReady: true, IsBlockPin: true));
            // Snapshot the requests admitted by the old policy before a new
            // authorization can enter. A regrant is not part of this snapshot.
            if (Rank(role) < Rank(previous))
                revocation = _inFlight.Detach("principal-role:" + key);
        }

        // Never hold either admission lock while executing request callbacks.
        revocation?.Dispatch();
        if (desktopAuthorized) FlushRoleAuditInCommitOrder();
        return null;
    }

    internal sealed record BrowserRestrictionOffer(string EffectiveRole, string? Revision);
    internal bool IsCorporatePolicy => _corporate;
    internal enum BrowserRestriction { Restricted, Disallowed, InvalidTransition, Stale, NotLive, Unavailable }

    internal Dictionary<string, BrowserRestrictionOffer>? CaptureBrowserRestrictionOffers(IEnumerable<string> sessionIds)
    {
        if (!_corporate) return null;
        lock (_gate)
        {
            var offers = new Dictionary<string, BrowserRestrictionOffer>(StringComparer.Ordinal);
            foreach (string sessionId in sessionIds)
            {
                string key = PolicyKey("web:" + sessionId);
                PrincipalRoleEntry? entry = _healthy ? _items.FirstOrDefault(e => e.PrincipalId == key) : null;
                string role = entry?.Role ?? PrincipalRoles.Blocked;
                offers.Add(sessionId, new(role, entry is not null && Rank(role) > 0 ? RevisionOf(entry) : null));
            }
            return offers;
        }
    }

    private string RevisionOf(PrincipalRoleEntry entry) => _roleRevisions.GetValue(entry,
        static _ => new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)))).Value;

    /// <summary>
    /// Called only while WebAccessService owns membership for this exact live browser. The liveness
    /// check must only inspect that retained membership; completion must run after releasing it.
    /// No grant, implicit-row override or policy row growth is possible through this path.
    /// </summary>
    internal BrowserRestriction PrepareBrowserRestriction(string sessionId, string expected, string revision,
        string target, Func<bool> isLive, out Action? complete)
    {
        complete = null;
        if (!_corporate) return BrowserRestriction.Disallowed;
        if (!PrincipalRoles.IsValid(expected) || !PrincipalRoles.IsValid(target) || Rank(target) >= Rank(expected))
            return BrowserRestriction.InvalidTransition;

        string key = PolicyKey("web:" + sessionId);
        lock (_gate)
        {
            if (!_healthy) return BrowserRestriction.Unavailable;
            int index = _items.FindIndex(e => e.PrincipalId == key);
            if (index < 0 || _items[index].Role != expected || RevisionOf(_items[index]) != revision)
                return BrowserRestriction.Stale;
            if (!isLive()) return BrowserRestriction.NotLive;

            // Do not mutate the retained row or enqueue effects until the durable replacement succeeds.
            var next = _items.ToList();
            next[index] = new PrincipalRoleEntry { PrincipalId = key, Role = target, GrantedUtc = DateTime.UtcNow };
            bool notLive = false;
            if (!Persist(next, beforeReplace: CheckLiveBeforeReplace))
                return notLive ? BrowserRestriction.NotLive : BrowserRestriction.Unavailable;

            var transition = new RoleAuditTransition(key, expected, target, InitiallyReady: false);
            _pendingRoleAudit.Enqueue(transition);
            var revocation = _inFlight.Detach("principal-role:" + key);
            complete = () =>
            {
                // Older or newer callers may flush this in commit order, but only after its
                // membership gate is released. Reserve/detach itself does not invoke callbacks.
                lock (_gate) transition.Ready = true;
                revocation?.Dispatch();
                FlushRoleAuditInCommitOrder();
            };
            return BrowserRestriction.Restricted;

            bool CheckLiveBeforeReplace()
            {
                notLive = !isLive();
                return !notLive;
            }
        }
    }

    private void FlushRoleAuditInCommitOrder()
    {
        // The policy gate is not held while writing. A later caller may flush
        // an earlier committed transition whose cancellation is still pending.
        lock (_auditGate)
        {
            while (true)
            {
                RoleAuditTransition transition;
                lock (_gate)
                {
                    if (!_pendingRoleAudit.TryPeek(out RoleAuditTransition? head) || !head.Ready) return;
                    transition = _pendingRoleAudit.Dequeue();
                }
                string target = "target=" + CorporateAuditMiddleware.Actor(transition.Key);
                if (transition.IsBlockPin)
                    AuditLogService.RecordCompletedOperation(_recordAudit, "role.block.pin", "desktop", target);
                else
                    AuditLogService.RecordCompletedOperation(_recordAudit, "role.set", "desktop", target
                        + " from=" + transition.Before + " to=" + transition.After);
            }
        }
    }

    private static int Rank(string role) => role switch { PrincipalRoles.Operator => 2, PrincipalRoles.Viewer => 1, _ => 0 };

    public static bool Allows(string role, string method, string path)
    {
        if (role == PrincipalRoles.Operator) return true;
        bool readOnly = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        return role == PrincipalRoles.Viewer && readOnly;
    }

    // Corporate Viewer is deliberately narrower than the ordinary shared-data
    // viewer. GET routes may initiate work or expose shared private documents.
    internal static bool AllowsCorporate(string role, string method, string path)
    {
        if (role == PrincipalRoles.Operator) return true; // existing allowlists still apply
        if (role != PrincipalRoles.Viewer || !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method))) return false;
        string normalized = path.TrimEnd('/');
        return normalized.Equals("/api/v1/health", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("/api/v1/web/session", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("/api/v1/runtime/status", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("/api/v2/mobile/runtime", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly object CorporateViewerAdmission = new();

    // A response may narrow itself using the role observed under this request's
    // lease. Do not re-read a mutable role or trust a caller-supplied marker.
    internal static bool IsAdmittedCorporateViewer(HttpContext context) =>
        context.Items.ContainsKey(CorporateViewerAdmission);

    public static async Task EnforceAsync(HttpContext context, PrincipalRoleStore store, RequestDelegate next)
    {
        if (context.Items["PaRuXOwner"] is not string who ||
            !(who.StartsWith("device:", StringComparison.Ordinal) || who.StartsWith("web:", StringComparison.Ordinal)))
        {
            await next(context);
            return;
        }

        // Sign-out does not grant authority and must remain usable for a blocked browser.
        if (who.StartsWith("web:", StringComparison.Ordinal) && HttpMethods.IsDelete(context.Request.Method) &&
            string.Equals(context.Request.Path.Value, "/api/v1/web/session", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        string key = PolicyKey(who);
        using var lease = store.BeginRoleRequest(key, context.RequestAborted, out string role);
        bool allowed = store._corporate
            ? AllowsCorporate(role, context.Request.Method, context.Request.Path.Value ?? string.Empty)
            : Allows(role, context.Request.Method, context.Request.Path.Value ?? string.Empty);
        if (!allowed || lease.Token.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "This principal's access policy does not allow this request.", code = "principal_role_denied" });
            return;
        }
        CancellationToken original = context.RequestAborted;
        context.RequestAborted = lease.Token;
        bool markViewer = store._corporate && role == PrincipalRoles.Viewer;
        if (markViewer) context.Items[CorporateViewerAdmission] = true;
        try { await next(context); }
        finally
        {
            if (markViewer) context.Items.Remove(CorporateViewerAdmission);
            context.RequestAborted = original;
        }
    }

    private InFlightRequestLease BeginRoleRequest(string key, CancellationToken cancellationToken, out string role)
    {
        lock (_gate)
        {
            role = RoleOfLocked(key);
            return _inFlight.Begin("principal-role:" + key, cancellationToken);
        }
    }

    private bool Persist(List<PrincipalRoleEntry> next, Func<bool>? beforeReplace = null,
        Func<Action, bool>? publishWithMembership = null)
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0) return false;
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
            if (data.Length > MaxFileBytes) return false;
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (!PaRuX.Server.Knowledge.LocalFileProtection.RestrictToCurrentUser(temp)) return false;
            // Stage and secure the replacement first; recheck live session admission at the
            // last decision point before publication. No policy state has changed on refusal.
            if (beforeReplace is not null && !beforeReplace()) return false;
            void Publish()
            {
                File.Move(temp, _path, overwrite: true);
                _items = next;
            }
            if (publishWithMembership is not null) return publishWithMembership(Publish);
            Publish();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
