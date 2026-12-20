using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Explicitly releases only an unavailable portable Chat pin. No probe, review or apply starts inference.</summary>
internal sealed class CorporateChatRecovery(
    Func<bool> isCorporate, Func<string> roleFile, Func<string> modelsDirectory,
    Func<CorporateCpuBundleObservation> observeCpu, Action<string, Dictionary<string, string>> saveRoles,
    TimeProvider? clock = null)
{
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private const int MaximumRoleBytes = 64 * 1024;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _reviewGate = new();
    private Pending? _pending;

    private sealed record FileEvidence(string Path, long Size, long CreatedUtc, long WrittenUtc);
    // Keep the original file stamp and choice private; a path or portable binding never travels to Desktop.
    private sealed record Evidence(string RoleFile, FileEvidence RoleStamp, string RolesSha256, string SavedPin,
        FileEvidence Starter, CorporateCpuBundleObservation Cpu);
    private sealed record Observation(Evidence Evidence, Dictionary<string, string> Roles);
    private sealed record Pending(Guid Id, long Issued, Evidence Evidence);

    internal CorporateChatRecoveryReview? Review(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_reviewGate)
        {
            _pending = null;
            if (Observe(ct) is not { Evidence: { } state }) return null;
            Guid id = Guid.NewGuid();
            _pending = new Pending(id, _clock.GetTimestamp(), state);
            return new(id, Path.GetFileName(state.Starter.Path), state.Starter.Size);
        }
    }

    internal CorporateChatRecoveryReceipt? Apply(Guid reviewId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Pending pending;
        lock (_reviewGate)
        {
            if (reviewId == Guid.Empty || _pending is not { } exact || exact.Id != reviewId) return null;
            _pending = null; // No replay or automatic second attempt, including a busy refusal.
            pending = exact;
        }
        try
        {
            if (!isCorporate() || Expired(pending) || !IsOrdinaryRoleFile(pending.Evidence.RoleFile)) return null;
            using var write = ManualSelectionGate.AcquireWrite(Path.GetDirectoryName(pending.Evidence.RoleFile), ct);
            if (Observe(ct) is not { } current || current.Evidence != pending.Evidence
                || Expired(pending) || !current.Roles.Remove("standard")) return null;
            ct.ThrowIfCancellationRequested();
            // The origin tag is deliberately untouched: it is bound to the old value
            // and cannot opt an absent (or future differently bound) choice into AUTO.
            saveRoles(current.Evidence.RoleFile, current.Roles);
            // Do not turn a writer return into a receipt unless the durable
            // role store can be read back with only the intended change.
            if (ReadRoleFile(current.Evidence.RoleFile) is not { Roles: { } stored }
                || stored.Count != current.Roles.Count
                || current.Roles.Any(row => !stored.TryGetValue(row.Key, out string? value) || value != row.Value))
                return null;
            return new(pending.Id, Path.GetFileName(current.Evidence.Starter.Path), current.Evidence.Starter.Size);
        }
        catch (Exception ex) when (ex is ManualSelectionGateBusyException or IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or JsonException)
        { return null; }
    }

    private bool Expired(Pending pending)
    {
        TimeSpan elapsed = _clock.GetElapsedTime(pending.Issued, _clock.GetTimestamp());
        return elapsed < TimeSpan.Zero || elapsed >= ReviewLifetime;
    }

    private Observation? Observe(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!isCorporate()) return null;
        try
        {
            string rolesPath = roleFile();
            string models = modelsDirectory();
            if (ReadRoleFile(rolesPath) is not { } roleState
                || !roleState.Roles.TryGetValue("standard", out string? pin)
                || !CorporatePortableRolePin.IsConfirmedUnavailable(models, pin)) return null;
            FileEvidence rolesStamp = roleState.Stamp;

            // Disable unpinned legacy enumeration: only the package's named,
            // locally materialized starter can authorize this recovery.
            string? Starter() => CorporateOfflineReadiness.ObserveChatModelCandidate(models, enumerateLegacy: _ => []).Candidate;
            if (Starter() is not { } starter || !CorporateModelImportPolicy.IsMaterializedLocalSource(starter)) return null;
            FileEvidence starterStamp = ObserveFile(starter);
            CorporateCpuBundleObservation cpu = observeCpu();
            if (cpu.State != CorporateCpuBundleState.Present || cpu.Directory is null
                || Starter() != starter || ObserveFile(starter) != starterStamp
                || !CorporatePortableRolePin.IsConfirmedUnavailable(models, pin)
                || ObserveFile(rolesPath) != rolesStamp) return null;

            ct.ThrowIfCancellationRequested();
            return new(new Evidence(rolesPath, rolesStamp, roleState.Hash, pin, starterStamp, cpu), roleState.Roles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or JsonException)
        { return null; }
    }

    private static (FileEvidence Stamp, string Hash, Dictionary<string, string> Roles)? ReadRoleFile(string path)
    {
        if (!IsOrdinaryRoleFile(path)) return null;
        FileEvidence stamp = ObserveFile(path);
        if (stamp.Size is <= 0 or > MaximumRoleBytes) return null;
        byte[] raw = new byte[(int)stamp.Size];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length != stamp.Size) return null;
            stream.ReadExactly(raw);
            if (stream.ReadByte() != -1) return null;
        }
        if (ObserveFile(path) != stamp || ReadRoles(raw) is not { } roles) return null;
        return (stamp, Convert.ToHexStringLower(SHA256.HashData(raw)), roles);
    }

    private static bool IsOrdinaryRoleFile(string path) => CorporateModelImportPolicy.IsMaterializedLocalSource(path);

    private static FileEvidence ObserveFile(string path)
    {
        var file = new FileInfo(path);
        return new(path, file.Length, file.CreationTimeUtc.Ticks, file.LastWriteTimeUtc.Ticks);
    }

    private static Dictionary<string, string>? ReadRoles(byte[] raw)
    {
        ReadOnlyMemory<byte> bytes = raw;
        if (raw.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble))
            bytes = bytes[System.Text.Encoding.UTF8.Preamble.Length..];
        using var document = JsonDocument.Parse(bytes,
            new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in document.RootElement.EnumerateObject())
        {
            if (!names.Add(row.Name) || row.Value.ValueKind != JsonValueKind.String
                || row.Value.GetString() is not { } value) return null;
            roles.Add(row.Name, value);
        }
        return roles;
    }
}
