using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PaRuX.Server.Orchestration.Gaming;

internal sealed record PowerPlanInfo(string Id, string Name);

/// <summary>Seam over the Windows power-scheme API (no process is launched). Only existing schemes are ever selected; none is created or edited.</summary>
internal interface IPowerPlanApi
{
    string? GetActive();
    IReadOnlyList<PowerPlanInfo> List();
    bool SetActive(string id);
}

/// <summary>The restore point of an owner-requested power plan switch: what was active before, and what PaRuX selected.</summary>
internal sealed record PowerProfileJournalEntry(string PreviousPlanId, string AppliedPlanId, DateTime AppliedUtc);

internal sealed record PowerProfileStatus(bool Applied, string? PreviousPlanId, string? AppliedPlanId, string? ActivePlanId,
    bool RestorePending, bool RestorePointReadable, string Message, IReadOnlyList<PowerPlanInfo> Available);

internal enum PowerProfileOutcome { Ok, Refused, Failed }

internal sealed record PowerProfileResult(PowerProfileOutcome Outcome, string Message);

/// <summary>
/// Opt-in "Console power plan": select an EXISTING Windows power plan while Console/Playnite is in use and put the previous one
/// back afterwards. A write-ahead journal makes the restore survive a crash; the restore never overrides a plan the owner chose in
/// the meantime. Nothing is created, edited or deleted in Windows; no process is launched (powrprof API only); every apply needs
/// an explicit consent flag from the caller.
/// </summary>
internal sealed class PowerProfileService
{
    /// <summary>Windows "Balanced": the only fallback used when the plan active before no longer exists.</summary>
    internal const string BalancedPlanId = "381b4222-f694-41f0-9685-ff5bb260df2e";
    internal const long MaxJournalBytes = 4096;
    private enum RestorePointState { Absent, Readable, Malformed, Unavailable }

    private readonly IPowerPlanApi _api;
    private readonly string _journalPath;
    private readonly object _gate = new();

    public PowerProfileService(IPowerPlanApi api, string journalPath) { _api = api; _journalPath = journalPath; }

    public static bool TryNormalizeId(string? id, out string normalized)
    {
        normalized = string.Empty;
        if (id is null || id.Length != 36 || !Guid.TryParseExact(id, "D", out Guid g)) return false;
        normalized = g.ToString("D");
        return true;
    }

    public PowerProfileStatus Status()
    {
        lock (_gate)
        {
            PowerProfileJournalEntry? entry = ReadRestorePoint(out RestorePointState state);
            string? active = TryNormalizeId(Safe(_api.GetActive), out string observed) ? observed : null;
            IReadOnlyList<PowerPlanInfo> plans = SafeList();
            bool applied = entry is not null && active == entry.AppliedPlanId;
            bool readable = state is RestorePointState.Absent or RestorePointState.Readable;
            string message = !readable ? "The power plan restore point could not be read. No restore was attempted."
                : entry is null ? "No PaRuX power plan restore point is recorded."
                : applied ? "The Console power plan is active; its restore point is recorded."
                : active is null ? "The active power plan is unknown. The restore point is kept."
                : "A different power plan is active. The restore point is kept until reviewed.";
            return new PowerProfileStatus(applied, entry?.PreviousPlanId, entry?.AppliedPlanId,
                active, state != RestorePointState.Absent, readable, message, plans);
        }
    }

    public PowerProfileResult Apply(string? planId, bool consent)
    {
        if (!consent) return new(PowerProfileOutcome.Refused, "Changing the Windows power plan needs your explicit consent.");
        if (!TryNormalizeId(planId, out string wanted))
            return new(PowerProfileOutcome.Refused, "planId must be a power plan GUID.");
        lock (_gate)
        {
            PowerProfileJournalEntry? existing = ReadRestorePoint(out RestorePointState state);
            if (state is RestorePointState.Malformed or RestorePointState.Unavailable)
                return new(PowerProfileOutcome.Failed, "The existing power plan restore point could not be read; review it before applying another plan.");
            if (existing is not null)
            {
                if (existing.AppliedPlanId != wanted)
                    return new(PowerProfileOutcome.Refused, "Restore the previous power plan first.");
                if (!TryNormalizeId(Safe(_api.GetActive), out string current))
                    return new(PowerProfileOutcome.Failed, "The recorded Console power plan could not be verified; the restore point is kept.");
                return current == wanted
                    ? new(PowerProfileOutcome.Ok, "That power plan is already active for Console.")
                    : new(PowerProfileOutcome.Refused, "The recorded Console power plan is no longer active. Resolve its restore point first.");
            }
            if (!SafeList().Any(p => p.Id == wanted))
                return new(PowerProfileOutcome.Refused, "That power plan does not exist on this PC; PaRuX never creates plans.");
            if (!TryNormalizeId(Safe(_api.GetActive), out string previous))
                return new(PowerProfileOutcome.Failed, "The current power plan could not be read; nothing was changed.");
            if (previous == wanted) return new(PowerProfileOutcome.Ok, "That power plan is already the active one; nothing was changed.");
            try { Save(new PowerProfileJournalEntry(previous, wanted, DateTime.UtcNow)); }
            catch (InvalidOperationException ex) { return new(PowerProfileOutcome.Failed, ex.Message); }

            bool set = SafeBool(() => _api.SetActive(wanted));
            if (!TryNormalizeId(Safe(_api.GetActive), out string observed))
                return new(PowerProfileOutcome.Failed, "The active power plan could not be verified after the request; the restore point is kept.");
            if (observed == wanted)
                return set
                    ? new(PowerProfileOutcome.Ok, "Console power plan active.")
                    : new(PowerProfileOutcome.Failed, "The Console power plan is active, but Windows did not confirm the change; the restore point is kept.");

            // We cannot identify who chose a different active plan. Never issue
            // a compensating write over that observation.
            Delete();
            return observed == previous
                ? new(PowerProfileOutcome.Failed, "The Console power plan did not take effect; the previous plan is still active.")
                : new(PowerProfileOutcome.Failed, "A different power plan is active; PaRuX left it alone.");
        }
    }

    /// <summary>Restores the previous plan. A plan the owner selected meanwhile is left alone. Safe to call when nothing is applied.</summary>
    public PowerProfileResult Restore()
    {
        lock (_gate)
        {
            PowerProfileJournalEntry? entry = ReadRestorePoint(out RestorePointState state);
            if (entry is null)
            {
                if (state == RestorePointState.Absent) return new(PowerProfileOutcome.Ok, "Nothing to restore.");
                // A malformed snapshot does not confer authority to move the
                // pathname: it could now refer to a replacement receipt.
                return new(PowerProfileOutcome.Failed, "The power plan restore point could not be read and was left in place for review. No power plan was changed.");
            }
            if (!TryNormalizeId(Safe(_api.GetActive), out string active))
                return new(PowerProfileOutcome.Failed, "The active power plan could not be verified; nothing was changed and the restore point is kept.");
            if (active != entry.AppliedPlanId) return LeaveObservedPlanAlone();

            var plans = TryReadCompleteList();
            if (plans is null)
                return new(PowerProfileOutcome.Failed, "Existing power plans could not be verified; nothing was changed and the restore point is kept.");
            string? target = plans.Any(p => p.Id == entry.PreviousPlanId) ? entry.PreviousPlanId
                : plans.Any(p => p.Id == BalancedPlanId) ? BalancedPlanId
                : null;
            if (target is null)
                return new(PowerProfileOutcome.Failed, "Neither the previous nor the Balanced power plan is available; nothing was changed and the restore point is kept.");
            // Scheme listing can take time. Reconfirm ownership immediately before
            // the write; Windows does not provide an atomic compare-and-set here.
            if (!TryNormalizeId(Safe(_api.GetActive), out active))
                return new(PowerProfileOutcome.Failed, "The active power plan could not be verified; nothing was changed and the restore point is kept.");
            if (active != entry.AppliedPlanId) return LeaveObservedPlanAlone();

            if (!SafeBool(() => _api.SetActive(target)) ||
                !TryNormalizeId(Safe(_api.GetActive), out string observed) || observed != target)
                return new(PowerProfileOutcome.Failed, "Restoration could not be confirmed; the power plan restore point is kept.");
            Delete();
            return new(PowerProfileOutcome.Ok, "Previous power plan restored.");

            PowerProfileResult LeaveObservedPlanAlone()
            {
                Delete();
                return new(PowerProfileOutcome.Ok, "The power plan was changed meanwhile; it was left as you set it.");
            }
        }
    }

    /// <summary>Restore a valid interrupted session at startup, leaving malformed evidence in place for review.</summary>
    public PowerProfileResult RecoverAfterCrash() => Restore();

    private static string? Safe(Func<string?> f)
    {
        try { return f(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static bool SafeBool(Func<bool> f)
    {
        try { return f(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    private IReadOnlyList<PowerPlanInfo>? TryReadCompleteList()
    {
        try { return _api.List(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private IReadOnlyList<PowerPlanInfo> SafeList() => TryReadCompleteList() ?? Array.Empty<PowerPlanInfo>();

    private PowerProfileJournalEntry? ReadRestorePoint(out RestorePointState state)
    {
        try
        {
            using var source = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[MaxJournalBytes + 1];
            int length = source.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > MaxJournalBytes) throw new JsonException("journal too large");
            using var bytes = new MemoryStream(buffer, 0, length, writable: false);
            using var reader = new StreamReader(bytes, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var entry = JsonSerializer.Deserialize<PowerProfileJournalEntry>(reader.ReadToEnd()) ?? throw new JsonException("null");
            if (!TryNormalizeId(entry.PreviousPlanId, out string previous) || !TryNormalizeId(entry.AppliedPlanId, out string applied))
                throw new JsonException("bad id");
            state = RestorePointState.Readable;
            return entry with { PreviousPlanId = previous, AppliedPlanId = applied };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            state = RestorePointState.Absent;
            return null;
        }
        catch (JsonException)
        {
            state = RestorePointState.Malformed;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state = RestorePointState.Unavailable;
            return null;
        }
    }

    private void Save(PowerProfileJournalEntry entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
            string temp = _journalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry));
            File.Move(temp, _journalPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The power plan restore point could not be saved; nothing was changed.");
        }
    }

    private void Delete()
    {
        try { File.Delete(_journalPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>powrprof.dll implementation. Reads and selects schemes only.</summary>
internal sealed class WindowsPowerPlanApi : IPowerPlanApi
{
    private const uint AccessScheme = 16;
    private const uint NoMoreItems = 259;
    private const uint MaximumPlans = 64;

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr userRoot, out IntPtr activePolicyGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr userRoot, ref Guid schemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerEnumerate(IntPtr root, IntPtr schemeGuid, IntPtr subGroup, uint flags, uint index, IntPtr buffer, ref uint size);
    [DllImport("powrprof.dll")] private static extern uint PowerReadFriendlyName(IntPtr root, ref Guid schemeGuid, IntPtr subGroup, IntPtr setting, IntPtr buffer, ref uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr handle);

    public string? GetActive()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStructure<Guid>(ptr).ToString("D"); }
        finally { LocalFree(ptr); }
    }

    public IReadOnlyList<PowerPlanInfo> List()
    {
        var plans = new List<PowerPlanInfo>();
        if (!OperatingSystem.IsWindows()) return plans;
        // Permit an explicit end-of-list probe at the cap. Having read 64
        // plans, without seeing the end, cannot prove a scheme was deleted.
        for (uint index = 0; ; index++)
        {
            uint size = (uint)Marshal.SizeOf<Guid>();
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                if (rc == NoMoreItems) return plans;
                if (rc != 0) throw new Win32Exception(unchecked((int)rc));
                if (index == MaximumPlans || size != (uint)Marshal.SizeOf<Guid>())
                    throw new InvalidOperationException("Existing power plans could not be read completely.");
                Guid id = Marshal.PtrToStructure<Guid>(buffer);
                plans.Add(new PowerPlanInfo(id.ToString("D"), FriendlyName(id)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static string FriendlyName(Guid id)
    {
        uint size = 0;
        PowerReadFriendlyName(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size < 2 || size > 4096) return id.ToString("D");
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PowerReadFriendlyName(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0) return id.ToString("D");
            string? name = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrWhiteSpace(name) ? id.ToString("D") : name.Length > 80 ? name[..80] : name;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public bool SetActive(string id)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParseExact(id, "D", out Guid g)) return false;
        return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
    }
}
