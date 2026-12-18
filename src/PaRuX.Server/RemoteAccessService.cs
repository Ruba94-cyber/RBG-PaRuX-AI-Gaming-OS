using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Owns PaRuX's opt-in LAN boundary. It never selects a wildcard address,
/// opens the firewall, configures a router, or contacts a cloud service.
/// </summary>
public sealed class RemoteAccessService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, PairingSession> _pairings = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, SourceLimiter> _failedPairingBySource = new();
    private readonly List<DateTime> _failedPairingAttempts = new();
    private readonly LockoutState _globalLockout = new();
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string, bool> _isAssignedPrivateAddress;
    private readonly Func<string> _certificateFingerprint;
    private const int PairingFailuresPerSource = 10;
    private const int PairingFailuresGlobal = 200;
    private const int MaxTrackedSources = 1024;

    // Lockout backoff after a limiter trips: 1, 2, 4, 8 minutes, then capped at 15 so a LAN host can never lock pairing out for good.
    private static readonly TimeSpan LockoutBase = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LockoutCap = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LockoutMemory = TimeSpan.FromMinutes(30);

    /// <summary>Paired-token lifetime defaults, used when remote-access.json does not set DeviceTokenIdleDays / DeviceTokenMaxDays.</summary>
    internal const int DefaultDeviceTokenIdleDays = 90;
    internal const int DefaultDeviceTokenMaxDays = 365;
    internal const int MaxConfigurableTokenDays = 3650;
    // LastSeenUtc is the sliding-expiry clock. It is flushed to disk at most this often so authenticated requests do not write.
    internal static readonly TimeSpan LastSeenFlushInterval = TimeSpan.FromMinutes(15);
    private DateTime _lastSeenPersistedUtc = DateTime.MinValue;
    private bool _lastSeenFlushQueued;
    private Task _lastSeenFlush = Task.CompletedTask;
    private readonly string _configurationPath;
    private RemoteAccessDocument _document;
    // Process-local review fence, not a credential. A new Core or successful
    // registry replacement (including backup restore) invalidates prior reviews.
    private string _pairingReviewRevision = Guid.NewGuid().ToString("N");

    // Set when remote-access.json exists but cannot be read, parsed or completed, or is missing while its backup exists. The
    // registry then admits no device and refuses to write or export, so a revoked device cannot return from a stale copy.
    private string? _unreadableReason;

    public RemoteAccessService() : this(ConfigurationPath) { }

    /// <summary>Test-only entry point (see BackupServiceTests) so backup/restore round-trip tests
    /// can point the paired-device document at an isolated temp file instead of the real
    /// ConfigurationPath - production code always goes through the parameterless constructor
    /// above (the DI singleton registered in Program.cs). The LAN certificate itself
    /// (CertificatePath) is deliberately NOT threaded the same way - it's always real/machine-
    /// specific and untouched by backup/restore.</summary>
    public RemoteAccessService(string configurationPath) : this(configurationPath, () => DateTime.UtcNow) { }

    internal RemoteAccessService(string configurationPath, Func<DateTime> utcNow)
        : this(configurationPath, utcNow, IsPrivateAssignedAddress, GetStoredCertificateFingerprint) { }

    /// <summary>Test seam: the address check and certificate fingerprint depend on this machine's adapters and LAN certificate.</summary>
    internal RemoteAccessService(string configurationPath, Func<DateTime> utcNow,
        Func<string, bool> isAssignedPrivateAddress, Func<string> certificateFingerprint)
    {
        _configurationPath = configurationPath;
        _utcNow = utcNow;
        _isAssignedPrivateAddress = isAssignedPrivateAddress;
        _certificateFingerprint = certificateFingerprint;
        _document = LoadDocument(configurationPath, out _unreadableReason);
        _lastSeenPersistedUtc = utcNow();
    }

    public bool Enabled { get { lock (_gate) return _document.Enabled; } }

    public static string ConfigurationPath => Path.Combine(ServerState.StateDirectory, "remote-access.json");
    public static string CertificatePath => Path.Combine(ServerState.StateDirectory, "lan-certificate.pfx");

    public static RemoteAccessConfiguration LoadConfiguration()
    {
        RemoteAccessDocument document = LoadDocument(ConfigurationPath, out _);
        if (document.Enabled && (!IsPrivateAssignedAddress(document.Address) || !CanBind(document.Address, document.Port)))
        {
            document.Enabled = false;
            SaveDocument(document, ConfigurationPath);
        }
        return new RemoteAccessConfiguration(document.Enabled, document.Address, document.Port);
    }

    private static bool CanBind(string address, int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ExclusiveAddressUse = true
            };
            socket.Bind(new IPEndPoint(IPAddress.Parse(address), port));
            return true;
        }
        catch { return false; }
    }

    public static X509Certificate2 GetOrCreateCertificate()
    {
        Directory.CreateDirectory(ServerState.StateDirectory);
        if (File.Exists(CertificatePath))
            return X509CertificateLoader.LoadPkcs12FromFile(CertificatePath, (string?)null,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=PaRuX Local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("parux.local");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (IPAddress address in GetPrivateIpv4Addresses()) san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        File.WriteAllBytes(CertificatePath, generated.Export(X509ContentType.Pfx));
        return X509CertificateLoader.LoadPkcs12FromFile(CertificatePath, (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    // Capture only the fields needed to calculate effective role counts; do not probe
    // the network or certificate, refresh device activity, or write the registry.
    internal IReadOnlyList<(string Id, bool Expired)>? CapturePairedDeviceRoles(int maximumDevices)
    {
        lock (_gate)
        {
            if (_unreadableReason is not null || _document.Devices.Count > maximumDevices) return null;
            DateTime now = _utcNow();
            return _document.Devices.Select(device => (device.Id, IsExpired(device, now))).ToArray();
        }
    }

    public RemoteAccessStatus GetStatus(bool restartRequired = false)
    {
        lock (_gate)
        {
            string endpoint = _document.Enabled && _isAssignedPrivateAddress(_document.Address)
                ? $"https://{_document.Address}:{_document.Port}"
                : string.Empty;
            return new RemoteAccessStatus
            {
                Enabled = _document.Enabled,
                Address = _document.Address,
                Port = _document.Port,
                Endpoint = endpoint,
                CertificateFingerprint = _certificateFingerprint(),
                RestartRequired = restartRequired,
                NetworkCategory = NetworkCategoryProbe.Describe(NetworkCategoryProbe.GetConnectedCategory()),
                Devices = _document.Devices.Select(d => ToInfo(d, IsExpired(d, _utcNow()))).OrderBy(d => d.Name).ToList()
            };
        }
    }

    public RemoteAccessStatus SaveConfiguration(RemoteAccessConfigRequest request)
    {
        string address = request.Address?.Trim() ?? string.Empty;
        if (request.Port is < 1024 or > 65535)
            throw new InvalidDataException("Choose a LAN port between 1024 and 65535.");
        if (request.Enabled && !_isAssignedPrivateAddress(address))
            throw new InvalidDataException("Choose a private IPv4 address currently assigned to this PC.");

        lock (_gate)
        {
            RequireReadableRegistry();
            bool changed = _document.Enabled != request.Enabled
                || !string.Equals(_document.Address, address, StringComparison.Ordinal)
                || _document.Port != request.Port;
            RemoteAccessDocument next = CloneLive();
            bool certificateChanges = request.Enabled
                && !string.Equals(_document.CertificateAddress, address, StringComparison.Ordinal);
            if (certificateChanges)
            {
                next.CertificateAddress = address;
                next.Devices.Clear();
            }
            if (changed) _pairings.Clear();
            next.Enabled = request.Enabled;
            if (!string.IsNullOrWhiteSpace(address)) next.Address = address;
            next.Port = request.Port;
            Persist(next);
            // The certificate follows the registry: it is removed only once the new registry is on disk, so a failed write
            // leaves the old address and its certificate together, exactly as they were.
            if (certificateChanges && File.Exists(CertificatePath)) File.Delete(CertificatePath);
            return GetStatus(changed);
        }
    }

    public PairingStartResponse StartPairing() => StartPairing(null);

    /// <summary>
    /// <paramref name="tunnelEndpoint"/> is the public https address of the opt-in Internet tunnel while it is online. With it,
    /// pairing is possible without LAN access (the QR then carries only the tunnel address).
    /// </summary>
    public PairingStartResponse StartPairing(string? tunnelEndpoint)
    {
        lock (_gate)
        {
            bool lanUsable = _document.Enabled && _isAssignedPrivateAddress(_document.Address);
            if (!lanUsable && string.IsNullOrEmpty(tunnelEndpoint))
                throw new InvalidOperationException("Enable LAN access on a private network interface first, or turn the Internet tunnel on.");

            // Do not create an undisclosed pairing code or reset backoff if the return address cannot be prepared.
            string fingerprint = lanUsable ? _certificateFingerprint() : string.Empty;
            // Only the desktop owner reaches this method. Starting a new pairing is the owner's recovery from a lockout that a
            // LAN host provoked, so it clears the global backoff (per-source lockouts stay). The new code is still guarded by the
            // per-source and global failure budgets.
            _globalLockout.Reset();
            _failedPairingAttempts.Clear();
            DateTime expires = _utcNow().AddMinutes(5);
            string code;
            do code = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            while (_pairings.ContainsKey(code));
            _pairings[code] = new PairingSession(expires);
            RemoveExpiredPairings();
            return new PairingStartResponse
            {
                Code = code,
                ExpiresUtc = expires,
                Endpoint = lanUsable ? $"https://{_document.Address}:{_document.Port}" : string.Empty,
                CertificateFingerprint = fingerprint,
                TunnelEndpoint = tunnelEndpoint ?? string.Empty
            };
        }
    }

    public PairingCompleteResponse CompletePairing(PairingCompleteRequest request) => CompletePairing(request, IPAddress.Loopback);

    public PairingCompleteResponse CompletePairing(PairingCompleteRequest request, IPAddress? remoteAddress)
    {
        string code = request.Code?.Trim() ?? string.Empty;
        string name = request.DeviceName?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 80) throw new InvalidDataException("Device name must be 1 to 80 characters.");

        lock (_gate)
        {
            DateTime now = _utcNow();
            IPAddress source = remoteAddress is null ? IPAddress.None
                : remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress;
            RemoveExpiredPairings();
            DateTime cutoff = now.AddMinutes(-1);
            _failedPairingAttempts.RemoveAll(t => t <= cutoff);
            foreach (IPAddress key in _failedPairingBySource.Keys.ToArray())
            {
                SourceLimiter bucket = _failedPairingBySource[key];
                bucket.Failures.RemoveAll(t => t <= cutoff);
                if (bucket.Failures.Count == 0 && bucket.Lockout.IsIdle(now)) _failedPairingBySource.Remove(key);
            }

            // A locked-out caller is turned away before its code is looked at, so a locked attempt can neither redeem a code nor
            // extend the lockout it is already serving.
            if (_globalLockout.IsLocked(now))
                throw TooMany(_globalLockout.LockedUntil - now);
            if (_failedPairingBySource.TryGetValue(source, out SourceLimiter? limiter) && limiter.Lockout.IsLocked(now))
                throw TooMany(limiter.Lockout.LockedUntil - now);
            if (_failedPairingAttempts.Count >= PairingFailuresGlobal)
                throw TooMany(_globalLockout.Trip(now));
            if (limiter is not null && limiter.Failures.Count >= PairingFailuresPerSource)
                throw TooMany(limiter.Lockout.Trip(now));

            if (!_pairings.Remove(code, out PairingSession? pairing) || pairing.ExpiresUtc <= now)
            {
                if (limiter is null)
                {
                    if (_failedPairingBySource.Count >= MaxTrackedSources) EvictIdleSources(now);
                    // Still full of locked sources: account the failure to the global budget only, which bounds memory.
                    if (_failedPairingBySource.Count < MaxTrackedSources)
                        _failedPairingBySource.Add(source, limiter = new SourceLimiter());
                }
                limiter?.Failures.Add(now);
                _failedPairingAttempts.Add(now);
                throw new UnauthorizedAccessException("The pairing code is invalid or expired.");
            }
            if (limiter is not null)
            {
                limiter.Failures.Clear();
                if (limiter.Lockout.IsIdle(now)) _failedPairingBySource.Remove(source);
            }

            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var device = new PairedDevice
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                TokenHash = HashToken(token),
                CreatedUtc = now,
                LastSeenUtc = now
            };
            // Expired devices are kept, not pruned: a clock that jumped forward would otherwise erase every device irreversibly.
            // They cannot authenticate while expired, are flagged in the status, and the person can revoke them.
            List<PairedDevice> devices = new(_document.Devices) { device };
            try
            {
                // Reading the certificate can fail independently of the registry. Prepare the complete response
                // first, or a durable device would exist whose one-time token was never returned.
                var response = new PairingCompleteResponse
                {
                    DeviceId = device.Id,
                    DeviceToken = token,
                    Endpoint = $"https://{_document.Address}:{_document.Port}",
                    CertificateFingerprint = _certificateFingerprint()
                };
                PersistDevices(devices);
                return response;
            }
            catch
            {
                // The device was not recorded, so the code that would have recorded it is not spent: the person retries with it.
                _pairings[code] = pairing;
                throw;
            }
        }
    }

    /// <summary>
    /// Tunnel pairing, step one: spends a live pairing code without issuing a device. The code is single use, so a request that
    /// presents it either becomes a pending approval (the PC owner decides) or is wasted; failures are counted by the tunnel's own
    /// limiter, never by the LAN per-source buckets (every tunnel request arrives from loopback, so a source address proves nothing).
    /// </summary>
    internal bool TryConsumePairingCode(string? code)
    {
        lock (_gate)
        {
            RemoveExpiredPairings();
            string key = code?.Trim() ?? string.Empty;
            if (!_pairings.Remove(key, out PairingSession? pairing)) return false;
            return pairing.ExpiresUtc > _utcNow();
        }
    }

    /// <summary>Tunnel pairing, step two (after the owner approved on the PC): records the device and returns its one-time token.</summary>
    internal PairingCompleteResponse IssueDevice(string deviceName, string? tunnelEndpoint)
    {
        string name = deviceName?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 80) throw new InvalidDataException("Device name must be 1 to 80 characters.");
        lock (_gate)
        {
            RequireReadableRegistry();
            DateTime now = _utcNow();
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var device = new PairedDevice
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                TokenHash = HashToken(token),
                CreatedUtc = now,
                LastSeenUtc = now
            };
            bool lanUsable = _document.Enabled && _isAssignedPrivateAddress(_document.Address);
            var response = new PairingCompleteResponse
            {
                DeviceId = device.Id,
                DeviceToken = token,
                Endpoint = lanUsable ? $"https://{_document.Address}:{_document.Port}" : string.Empty,
                CertificateFingerprint = lanUsable ? _certificateFingerprint() : string.Empty,
                TunnelEndpoint = tunnelEndpoint ?? string.Empty
            };
            PersistDevices(new List<PairedDevice>(_document.Devices) { device });
            return response;
        }
    }

    private static PairingLockedException TooMany(TimeSpan remaining)
    {
        int seconds = (int)Math.Ceiling(Math.Max(1, remaining.TotalSeconds));
        string wait = seconds >= 120 ? $"{(int)Math.Ceiling(seconds / 60.0)} minutes" : seconds >= 60 ? "one minute" : $"{seconds} seconds";
        return new PairingLockedException($"Too many failed pairing attempts. Wait {wait} and try again.", TimeSpan.FromSeconds(seconds));
    }

    private void EvictIdleSources(DateTime now)
    {
        foreach (IPAddress key in _failedPairingBySource.Where(p => p.Value.Lockout.IsIdle(now)).Select(p => p.Key).ToList())
            _failedPairingBySource.Remove(key);
    }

    public bool TryValidateDeviceToken(string token, out string deviceId) =>
        TryValidateDeviceToken(token, out deviceId, out _);

    /// <summary>
    /// Checks a device token. A token that lapsed (idle too long, or older than the absolute lifetime) is rejected exactly like an
    /// unknown one on the wire, so the Android client's 401 handling is unchanged: the person pairs again with a new code.
    /// <paramref name="expired"/> only tells the server which 401 message to send.
    /// </summary>
    public bool TryValidateDeviceToken(string token, out string deviceId, out bool expired)
    {
        deviceId = string.Empty;
        expired = false;
        if (string.IsNullOrWhiteSpace(token)) return false;
        string hash = HashToken(token.Trim());
        lock (_gate)
        {
            // An unreadable registry admits nothing: its contents are unknown, so no device can be shown to be paired.
            if (_unreadableReason is not null) return false;
            PairedDevice? device = _document.Devices.FirstOrDefault(d =>
                CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(d.TokenHash), Encoding.UTF8.GetBytes(hash)));
            if (device is null) return false;
            DateTime now = _utcNow();
            if (IsExpired(device, now))
            {
                expired = true;
                return false;
            }
            deviceId = device.Id;
            device.LastSeenUtc = now;
            QueueLastSeenFlush(now);
            return true;
        }
    }

    /// <summary>
    /// Sliding idle expiry plus an absolute cap. A device is expired when it has not been seen for the idle lifetime, or when
    /// the token is older than the maximum lifetime however active it is. An unset creation time fails closed.
    /// </summary>
    private bool IsExpired(PairedDevice device, DateTime now)
    {
        if (device.CreatedUtc == default) return true;
        TimeSpan idle = TimeSpan.FromDays(EffectiveIdleDays());
        TimeSpan max = TimeSpan.FromDays(EffectiveMaxDays());
        DateTime lastActive = device.LastSeenUtc is { } seen && seen > device.CreatedUtc ? seen : device.CreatedUtc;
        return now - device.CreatedUtc >= max || now - lastActive >= idle;
    }

    private int EffectiveMaxDays() =>
        _document.DeviceTokenMaxDays is > 0 and var d ? Math.Min(d, MaxConfigurableTokenDays) : DefaultDeviceTokenMaxDays;

    // The idle lifetime never exceeds the absolute one, whatever the file says.
    private int EffectiveIdleDays() =>
        Math.Min(_document.DeviceTokenIdleDays is > 0 and var d ? Math.Min(d, MaxConfigurableTokenDays) : DefaultDeviceTokenIdleDays,
            EffectiveMaxDays());

    /// <summary>
    /// LastSeenUtc is the sliding clock but not a security decision, so it is written off the request path and at most once per
    /// <see cref="LastSeenFlushInterval"/>. The background write takes the same lock and saves the live registry, never a stale
    /// snapshot, so it cannot bring back a device revoked in the meantime. A crash loses at most one interval of LastSeenUtc,
    /// which is negligible against a lifetime counted in days.
    /// </summary>
    private void QueueLastSeenFlush(DateTime now)
    {
        if (_lastSeenFlushQueued || now - _lastSeenPersistedUtc < LastSeenFlushInterval) return;
        _lastSeenFlushQueued = true;
        // Advanced before the write, so a failing disk (full, locked by a scanner) is retried once per interval, not per request.
        _lastSeenPersistedUtc = now;
        _lastSeenFlush = Task.Run(() =>
        {
            lock (_gate)
            {
                _lastSeenFlushQueued = false;
                LastSeenFlushAttempts++;
                if (_unreadableReason is not null) return;
                try { SaveDocument(_document, _configurationPath); }
                catch (Exception) { /* LastSeenUtc is a convenience; the next interval tries again. */ }
            }
        });
    }

    /// <summary>Test hook: how many background LastSeenUtc writes were attempted.</summary>
    internal int LastSeenFlushAttempts { get; private set; }

    /// <summary>Test hook: completes when the queued LastSeenUtc write, if any, has finished.</summary>
    internal Task WaitForLastSeenFlushAsync() { lock (_gate) return _lastSeenFlush; }

    internal CorporateExpiredPairingInventory? CaptureExpiredPairingInventory()
    {
        lock (_gate)
        {
            if (!CanReviewPairingRegistry()) return null;
            var now = _utcNow();
            CorporateExpiredPairing[] rows = _document.Devices.Where(device => IsExpired(device, now))
                .Select(device => new CorporateExpiredPairing(device.Id, device.Name, device.CreatedUtc))
                .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(device => device.CreatedUtc)
                .ThenBy(device => device.Id, StringComparer.Ordinal).ToArray();
            if (rows.Any(row => !CorporateExpiredPairingInventory.IsReviewableName(row.Name) ||
                row.CreatedUtc == default || row.CreatedUtc.Kind != DateTimeKind.Utc))
                return null;
            return new(_pairingReviewRevision, rows);
        }
    }

    internal CorporateExpiredPairingRemovalReceipt? RemoveReviewedExpiredPairing(
        CorporateExpiredPairingRemovalRequest review)
    {
        lock (_gate)
        {
            if (!string.Equals(review.Revision, _pairingReviewRevision, StringComparison.Ordinal) ||
                !CorporateExpiredPairingInventory.IsCanonicalIdentifier(review.Id) ||
                !CanReviewPairingRegistry())
                return null;

            PairedDevice? selected = _document.Devices.SingleOrDefault(device => device.Id == review.Id);
            if (selected == null || !CorporateExpiredPairingInventory.IsReviewableName(selected.Name) ||
                selected.CreatedUtc == default || selected.CreatedUtc.Kind != DateTimeKind.Utc ||
                !IsExpired(selected, _utcNow()))
                return null;

            PersistDevices(_document.Devices.Where(device => device.Id != review.Id).ToList());
            // PersistDevices publishes the exact registry only after a successful write.
            // Read back that live registry under the same lock, never the prior snapshot.
            return _document.Devices.Any(device => device.Id == review.Id)
                ? null : new(review.Revision, review.Id);
        }
    }

    internal sealed record ReviewedDeviceObservation(string RegistryRevision, bool Expired);

    internal ReviewedDeviceObservation? ObserveReviewedDevice(CorporateDeviceAccessReview review)
    {
        if (!review.IsValid()) return null;
        lock (_gate)
        {
            if (!CanReviewPairingRegistry()) return null;
            PairedDevice? selected = _document.Devices.SingleOrDefault(row => row.Id == review.PairingId);
            if (selected == null || selected.CreatedUtc.Kind != DateTimeKind.Utc ||
                selected.CreatedUtc != review.CreatedUtc) return null;
            return new(_pairingReviewRevision, IsExpired(selected, _utcNow()));
        }
    }

    internal sealed record RoleReviewPairings(string Revision, IReadOnlySet<string> DeviceIds);

    internal RoleReviewPairings? CaptureRoleReviewPairings()
    {
        lock (_gate)
        {
            if (!CanReviewPairingRegistry()) return null;
            return new(_pairingReviewRevision, _document.Devices.Select(row => row.Id).ToHashSet(StringComparer.Ordinal));
        }
    }

    internal bool IsRoleReviewPairingRevisionCurrent(string revision)
    {
        lock (_gate) return string.Equals(_pairingReviewRevision, revision, StringComparison.Ordinal)
            && CanReviewPairingRegistry();
    }

    internal enum UnpairedRoleMembership { Unpaired, Changed, Unavailable }

    // The role store may hold its own gate. This gate never calls into the
    // role store except to publish its already-staged file and live list.
    // No admission detach, callbacks, or audit are allowed in publish.
    internal UnpairedRoleMembership ConfirmUnpairedRoleRule(string revision, string id, Action publish)
    {
        lock (_gate)
        {
            if (!CanReviewPairingRegistry()) return UnpairedRoleMembership.Unavailable;
            if (_pairingReviewRevision != revision || _document.Devices.Any(row => row.Id == id))
                return UnpairedRoleMembership.Changed;
            publish();
            return UnpairedRoleMembership.Unpaired;
        }
    }

    // Role gate precedes pairing gate; publish only the already-staged role file.
    // No callbacks, in-flight detachment or audit run under the pairing gate.
    internal bool ConfirmActiveRolePairing(CorporateDeviceAccessReview review, string? revision, Action publish)
    {
        lock (_gate)
        {
            if (!review.IsValid() || revision != _pairingReviewRevision || !CanReviewPairingRegistry()) return false;
            PairedDevice? selected = _document.Devices.SingleOrDefault(row => row.Id == review.PairingId);
            if (selected is null || selected.CreatedUtc.Kind != DateTimeKind.Utc ||
                selected.CreatedUtc != review.CreatedUtc || IsExpired(selected, _utcNow())) return false;
            publish();
            return true;
        }
    }

    private bool CanReviewPairingRegistry()
    {
        if (_unreadableReason is not null || _document.Devices.Count > CorporateExpiredPairingInventory.MaxPairings)
            return false;
        var unique = new HashSet<string>(StringComparer.Ordinal);
        return _document.Devices.All(device =>
            CorporateExpiredPairingInventory.IsCanonicalIdentifier(device.Id) && unique.Add(device.Id));
    }

    /// <summary>
    /// Removes a paired device. The removal is written before it takes effect: if the write fails the device stays paired
    /// and the caller hears about it, so a retry still works, and a restart cannot bring back a device reported as removed.
    /// </summary>
    public bool Revoke(string id)
    {
        lock (_gate)
        {
            RequireReadableRegistry();
            List<PairedDevice> remaining = _document.Devices.Where(d => d.Id != id).ToList();
            if (remaining.Count == _document.Devices.Count) return false;
            PersistDevices(remaining);
            return true;
        }
    }

    /// <summary>Removes every paired device, persisting the empty list before it takes effect (see <see cref="Revoke"/>).</summary>
    public int RevokeAll()
    {
        lock (_gate)
        {
            RequireReadableRegistry();
            int count = _document.Devices.Count;
            if (count > 0) PersistDevices(new List<PairedDevice>());
            return count;
        }
    }

    public bool IsDevicePaired(string id)
    {
        lock (_gate)
        {
            DateTime now = _utcNow();
            return _document.Devices.Any(d => d.Id == id && !IsExpired(d, now));
        }
    }

    /// <summary>Live snapshot of paired devices for backup. Each device's TokenHash is a one-way
    /// SHA256 hash of the real pairing token - the raw token itself is returned to the user exactly
    /// once at pairing completion (see CompletePairing) and is never persisted anywhere, so
    /// exporting/reimporting the hash is safe. Returns null if no device has ever paired, matching
    /// every other backup-config method's "don't fabricate an empty entry" convention.</summary>
    internal List<PairedDevice>? ExportDevicesForBackup()
    {
        lock (_gate)
        {
            // An unreadable registry may hold devices that this export would otherwise leave out of the backup without a word.
            RequireReadableRegistry();
            if (_document.Devices.Count == 0) return null;
            return _document.Devices.Select(d => new PairedDevice
            {
                Id = d.Id, Name = d.Name, TokenHash = d.TokenHash, CreatedUtc = d.CreatedUtc, LastSeenUtc = d.LastSeenUtc
            }).ToList();
        }
    }

    /// <summary>Restores the paired-device list from a backup onto the live singleton document
    /// (not just the file), so an already-running server immediately accepts/rejects the restored
    /// device set without a restart, and persists the same content to disk.</summary>
    internal void ImportDevicesForBackup(List<PairedDevice> devices)
    {
        lock (_gate)
        {
            PersistDevices(new List<PairedDevice>(devices));
        }
    }

    /// <summary>Live snapshot of the user's own Enabled/Port choice for backup - Address is
    /// deliberately NOT included: it's machine/network-specific, and LoadConfiguration's own
    /// startup revalidation already self-heals an Enabled flag that doesn't match a real private
    /// address bound on this machine, exactly the same safety net that already protects a
    /// remote-access.json hand-copied between two machines today. Returns null if this file has
    /// never been created (LAN access was never touched), matching every other backup-config
    /// method's "don't fabricate an entry" convention.</summary>
    internal RemoteAccessSettingsBackup? ExportSettingsForBackup()
    {
        lock (_gate)
        {
            // An unreadable registry has no settings to record. Writing the in-memory defaults would restore LAN as off, so refuse.
            RequireReadableRegistry();
            if (!File.Exists(_configurationPath)) return null;
            return new RemoteAccessSettingsBackup { Enabled = _document.Enabled, Port = _document.Port };
        }
    }

    /// <summary>Restores the Enabled/Port choice from a backup onto the live singleton document
    /// (not just the file). Deliberately does not re-run SaveConfiguration's own address
    /// validation here - Address itself is never touched by restore, so the existing value (this
    /// machine's own, never the backed-up machine's) is what LoadConfiguration will validate
    /// against on the next server start, same as today's behavior for a hand-copied config
    /// file.</summary>
    internal void ImportSettingsForBackup(RemoteAccessSettingsBackup settings)
    {
        lock (_gate)
        {
            RemoteAccessDocument next = CloneLive();
            next.Enabled = settings.Enabled;
            next.Port = settings.Port;
            Persist(next);
        }
    }

    internal sealed class RemoteAccessSettingsBackup
    {
        public bool Enabled { get; set; }
        public int Port { get; set; }
    }

    public static bool IsPrivateAssignedAddress(string? value)
    {
        if (!IPAddress.TryParse(value, out IPAddress? address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !IsPrivateAddress(address)) return false;
        return GetPrivateIpv4Addresses().Contains(address);
    }

    public static IReadOnlyList<IPAddress> GetPrivateIpv4Addresses() =>
        DiscoverPrivateIpv4Addresses(() => NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address));

    internal static IReadOnlyList<IPAddress> DiscoverPrivateIpv4Addresses(Func<IEnumerable<IPAddress>> discover)
    {
        try
        {
            return discover()
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivateAddress(a))
                .Distinct()
                .OrderBy(a => a.ToString())
                .ToList();
        }
        catch (Exception exception) when (exception is NetworkInformationException or
            UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // A restricted host cannot prove a private LAN address is assigned. Keep local-only
            // operations usable, but do not advertise or admit a LAN bind from partial discovery.
            return Array.Empty<IPAddress>();
        }
    }

    public static bool IsPrivateAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static string GetCertificateFingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));

    private static string GetStoredCertificateFingerprint()
    {
        using X509Certificate2 certificate = GetOrCreateCertificate();
        return GetCertificateFingerprint(certificate);
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static PairedDeviceInfo ToInfo(PairedDevice d, bool expired) => new()
    {
        Id = d.Id,
        Name = d.Name,
        CreatedUtc = d.CreatedUtc,
        LastSeenUtc = d.LastSeenUtc,
        Expired = expired
    };

    private void RemoveExpiredPairings()
    {
        foreach (string code in _pairings.Where(p => p.Value.ExpiresUtc <= _utcNow()).Select(p => p.Key).ToList())
            _pairings.Remove(code);
    }

    /// <summary>
    /// A missing registry is an empty one. A registry that exists but cannot be read or parsed is not: it may hold every
    /// paired device. The backup beside it is not used in its place, because that backup is the state from before the last
    /// save and can predate a revocation. The caller is told, LAN access stays closed, and nothing is written over the file.
    /// </summary>
    private static RemoteAccessDocument LoadDocument(string configurationPath, out string? unreadableReason)
    {
        unreadableReason = null;
        if (!File.Exists(configurationPath))
        {
            // A registry that vanished while its backup survived was lost, not never created. The backup is not restored by itself,
            // because it can predate a revocation, so the person decides which state is the right one.
            if (File.Exists(configurationPath + ".bak"))
                unreadableReason = "The paired-device registry (remote-access.json) is missing, but its backup (remote-access.json.bak) "
                    + "still exists, so LAN access stays closed and PaRuX will not change it. Restore the registry from the backup by "
                    + "hand, or remove the stale .bak if the paired devices should stay gone, then restart PaRuX.";
            return new RemoteAccessDocument();
        }

        try
        {
            RemoteAccessDocument? document = JsonSerializer.Deserialize<RemoteAccessDocument>(
                File.ReadAllText(configurationPath), JsonOptions);
            if (document is null) unreadableReason = Unreadable("the file holds no registry");
            else if (document.Devices is null || !document.Devices.TrueForAll(IsCompleteDevice))
                unreadableReason = Unreadable("the device list is missing or incomplete");
            else return document;
        }
        catch (Exception exception)
        {
            unreadableReason = Unreadable(exception.Message);
        }
        return new RemoteAccessDocument();
    }

    /// <summary>
    /// Writes through a temporary file. The previous registry is kept beside the new one as the .bak, for a person to
    /// recover from by hand; it is never restored automatically (see <see cref="LoadDocument"/>).
    /// </summary>
    private static void SaveDocument(RemoteAccessDocument document, string configurationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(configurationPath)!);
        string temporary = configurationPath + ".tmp";
        try
        {
            // The new content is forced to disk before it can replace the registry, so a crash or power loss leaves either the
            // complete old file or the complete new one, never a truncated or empty registry.
            byte[] bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(document, JsonOptions));
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(configurationPath))
                File.Replace(temporary, configurationPath, configurationPath + ".bak", true);
            else
                File.Move(temporary, configurationPath);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Makes a complete registry the live state only after it is on disk, so memory and disk never disagree about a pairing
    /// or a revocation: a failed write leaves the previous registry in force and the error reaches the caller.
    /// </summary>
    private void Persist(RemoteAccessDocument next)
    {
        RequireReadableRegistry();
        string nextRevision = Guid.NewGuid().ToString("N");
        SaveDocument(next, _configurationPath);
        _document = next;
        _pairingReviewRevision = nextRevision;
        _lastSeenPersistedUtc = _utcNow();
    }

    private void PersistDevices(List<PairedDevice> devices)
    {
        RemoteAccessDocument next = CloneLive();
        next.Devices = devices;
        Persist(next);
    }

    private RemoteAccessDocument CloneLive() => new()
    {
        Enabled = _document.Enabled,
        Address = _document.Address,
        Port = _document.Port,
        CertificateAddress = _document.CertificateAddress,
        DeviceTokenIdleDays = _document.DeviceTokenIdleDays,
        DeviceTokenMaxDays = _document.DeviceTokenMaxDays,
        Devices = new List<PairedDevice>(_document.Devices)
    };

    private void RequireReadableRegistry()
    {
        if (_unreadableReason is not null) throw new InvalidDataException(_unreadableReason);
    }

    private static string Unreadable(string detail) =>
        "The paired-device registry (remote-access.json) exists but could not be read, so LAN access stays closed and "
        + "PaRuX will not change it: " + detail + ". Repair or remove the file, then restart PaRuX.";

    // A device with a missing identifier or token hash cannot be matched, and would fault on the first LAN request that reaches it.
    private static bool IsCompleteDevice(PairedDevice? device) =>
        device is not null && device.Id is not null && device.Name is not null && device.TokenHash is not null;

    /// <summary>A pairing attempt turned away by a lockout. Still an UnauthorizedAccessException; the endpoint maps it to 429.</summary>
    public sealed class PairingLockedException : UnauthorizedAccessException
    {
        public PairingLockedException(string message, TimeSpan retryAfter) : base(message) => RetryAfter = retryAfter;
        public TimeSpan RetryAfter { get; }
    }

    public sealed record RemoteAccessConfiguration(bool Enabled, string Address, int Port);
    private sealed record PairingSession(DateTime ExpiresUtc);

    private sealed class RemoteAccessDocument
    {
        public bool Enabled { get; set; }
        public string Address { get; set; } = string.Empty;
        public int Port { get; set; } = 51124;
        public string CertificateAddress { get; set; } = string.Empty;
        // Paired-token lifetime in days; 0 (or absent) means the built-in default. Idle is sliding, max is absolute from pairing.
        public int DeviceTokenIdleDays { get; set; }
        public int DeviceTokenMaxDays { get; set; }
        public List<PairedDevice> Devices { get; set; } = new();
    }

    /// <summary>One source's recent failures and its escalating lockout.</summary>
    private sealed class SourceLimiter
    {
        public List<DateTime> Failures { get; } = new();
        public LockoutState Lockout { get; } = new();
    }

    /// <summary>
    /// Bounded exponential lockout: each trip inside the memory window doubles the wait up to <see cref="LockoutCap"/>; after a quiet
    /// <see cref="LockoutMemory"/> the next trip starts again from the base wait.
    /// </summary>
    private sealed class LockoutState
    {
        private int _level;
        private DateTime _lastTrip = DateTime.MinValue;
        public DateTime LockedUntil { get; private set; } = DateTime.MinValue;

        public bool IsLocked(DateTime now) => now < LockedUntil;
        public bool IsIdle(DateTime now) => !IsLocked(now) && (_lastTrip == DateTime.MinValue || now - _lastTrip >= LockoutMemory);

        public TimeSpan Trip(DateTime now)
        {
            if (_lastTrip != DateTime.MinValue && now - _lastTrip >= LockoutMemory) _level = 0;
            double minutes = Math.Min(LockoutBase.TotalMinutes * Math.Pow(2, _level), LockoutCap.TotalMinutes);
            TimeSpan wait = TimeSpan.FromMinutes(minutes);
            if (_level < 16) _level++;
            _lastTrip = now;
            LockedUntil = now + wait;
            return wait;
        }

        public void Reset()
        {
            _level = 0;
            _lastTrip = DateTime.MinValue;
            LockedUntil = DateTime.MinValue;
        }
    }

    internal sealed class PairedDevice
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string TokenHash { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; }
        public DateTime? LastSeenUtc { get; set; }
    }
}
