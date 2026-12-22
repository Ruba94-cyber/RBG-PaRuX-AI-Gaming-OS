using System.Runtime.InteropServices;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

// Mutation is intentionally isolated from Read()/topology and the game readiness
// policy. Only the consented, journaled streaming controller calls this setter.
internal static partial class GamingHdrDisplayProbe
{
    private const uint SetHdrState = 16;
    private const uint GetTargetName = 2;
    private const uint HdrSupported = 1u << 4;
    private const uint HdrUserEnabled = 1u << 5;
    private const uint WcgUserEnabled = 1u << 7;
    private const uint LimitedByPolicy = 1u << 3;

    // Windows SDK 26100: DISPLAYCONFIG_SET_HDR_STATE, 20-byte header +
    // UINT32 bitfield (enableHdr at bit 0). No legacy Advanced Color setter.
    [StructLayout(LayoutKind.Sequential)]
    private struct HdrStateRequest
    {
        public DeviceInfoHeader Header;
        public uint Value;
    }

    // DISPLAYCONFIG_TARGET_DEVICE_NAME: read the interface belonging to the
    // selected CCD target itself, never a friendly name or adapter ordinal.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public DeviceInfoHeader Header;
        public uint Flags, OutputTechnology;
        public ushort EdidManufacturer, EdidProduct;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath;
    }

    internal static bool NativeHdrSetterLayoutValid() => NativeX64LayoutValid() &&
        Marshal.SizeOf<HdrStateRequest>() == 24 &&
        Marshal.OffsetOf<HdrStateRequest>(nameof(HdrStateRequest.Value)).ToInt32() == 20 &&
        Marshal.SizeOf<TargetName>() == 420 &&
        Marshal.OffsetOf<TargetName>(nameof(TargetName.MonitorDevicePath)).ToInt32() == 164;

    // Only a reversible SDR <-> HDR transition is admitted. Never modify WCG
    // user preference, policy-limited states, or inconsistent driver reports.
    internal static string? TransactionalHdrToken(uint flags, int mode)
    {
        if ((flags & HdrSupported) == 0 || (flags & (WcgUserEnabled | LimitedByPolicy)) != 0)
            return null;
        bool enabled = (flags & HdrUserEnabled) != 0;
        return (mode, enabled) switch
        {
            (0, false) => "off",
            (2, true) => "on",
            _ => null
        };
    }

    private static string? ReadHdrToken((Luid Adapter, uint Id) target)
    {
        var info = new ColorInfo2
        {
            Header = new DeviceInfoHeader
            {
                Type = GetAdvancedColorInfo2, Size = (uint)Marshal.SizeOf<ColorInfo2>(),
                Adapter = target.Adapter, Id = target.Id
            },
            ActiveColorMode = -1
        };
        return DisplayConfigGetColorInfo2(ref info) == 0
            ? TransactionalHdrToken(info.Flags, info.ActiveColorMode) : null;
    }

    internal static string? ReadTransactionalHdr(string displayId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !NativeHdrSetterLayoutValid())
            return null;
        try
        {
            var target = FindTarget(displayId);
            return target is null ? null : ReadHdrToken(target.Value);
        }
        catch (Exception ex) when (IsNativeFailure(ex)) { return null; }
    }

    internal static bool TrySetTransactionalHdr(string displayId, string stableId, string expected, string requested)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !NativeHdrSetterLayoutValid() ||
            !ConsoleMonitorIdentity.ValidStableId(stableId)) return false;
        try
        {
            return TryChangeHdrOnSameTarget(expected, requested, () => FindBoundTarget(displayId, stableId),
                SameTarget, ReadHdrToken, WriteHdrToken, () => Thread.Sleep(100));
        }
        catch (Exception ex) when (IsNativeFailure(ex)) { return false; }
    }

    // The GDI alias is not an immutable target. Confirm the CCD target's own
    // interface still belongs to the exact journal monitor before using it.
    private static (Luid Adapter, uint Id)? FindBoundTarget(string displayId, string stableId)
    {
        if (FindTarget(displayId, requireCompleteSources: true) is not { } target) return null;
        var name = new TargetName
        {
            Header = new DeviceInfoHeader
            {
                Type = GetTargetName, Size = (uint)Marshal.SizeOf<TargetName>(),
                Adapter = target.Adapter, Id = target.Id
            },
            FriendlyName = string.Empty,
            MonitorDevicePath = string.Empty
        };
        if (DisplayConfigGetTargetName(ref name) != 0) return null;
        string? aliasPath = GamingDisplayTopologyService.ReadMonitorInterfaceName(displayId);
        return MatchesJournalMonitor(stableId, aliasPath, name.MonitorDevicePath,
            path => GamingDisplayTopologyService.ReadMonitorIdentityFromInterface(path).StableId) ? target : null;
    }

    internal static bool MatchesJournalMonitor(string stableId, string? aliasPath, string? targetPath,
        Func<string, string?> identifyMonitor)
    {
        if (!ConsoleMonitorIdentity.ValidStableId(stableId) ||
            aliasPath is not { Length: > 0 and < 127 } || !aliasPath.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase) ||
            ConsoleMonitorIdentity.ParseInterfaceName(aliasPath) is not (not null, not null) ||
            string.IsNullOrWhiteSpace(targetPath) ||
            !string.Equals(aliasPath, targetPath, StringComparison.OrdinalIgnoreCase)) return false;
        // Keep the existing identity derivation on the GDI interface spelling;
        // drivers can report identical interfaces with different casing.
        return string.Equals(identifyMonitor(aliasPath), stableId, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryChangeHdrOnSameTarget<T>(string expected, string requested,
        Func<T?> resolve, Func<T, T, bool> sameTarget, Func<T, string?> read,
        Func<T, string, bool> write, Action pause) where T : struct
    {
        if (expected is not ("on" or "off") || requested is not ("on" or "off") ||
            resolve() is not { } original || read(original) != expected)
            return false;
        if (expected == requested) return resolve() is { } noOp && sameTarget(original, noOp);

        if (resolve() is not { } beforeWrite || !sameTarget(original, beforeWrite) ||
            read(beforeWrite) != expected || resolve() is not { } exact || !sameTarget(beforeWrite, exact) ||
            read(exact) != expected || !write(exact, requested)) return false;

        // Driver state may settle asynchronously. Never poll or reinterpret a
        // replacement target, and do not claim a readback after it disappears.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (resolve() is not { } current || !sameTarget(exact, current)) return false;
            if (read(current) == requested)
                return resolve() is { } afterRead && sameTarget(current, afterRead);
            pause();
        }
        return false;
    }

    private static bool WriteHdrToken((Luid Adapter, uint Id) target, string requested)
    {
        var request = new HdrStateRequest
        {
            Header = new DeviceInfoHeader
            {
                Type = SetHdrState, Size = (uint)Marshal.SizeOf<HdrStateRequest>(),
                Adapter = target.Adapter, Id = target.Id
            },
            Value = requested == "on" ? 1u : 0u
        };
        return DisplayConfigSetDeviceInfo(ref request) == 0;
    }

    private static bool SameTarget((Luid Adapter, uint Id) a, (Luid Adapter, uint Id) b) =>
        a.Id == b.Id && a.Adapter.LowPart == b.Adapter.LowPart && a.Adapter.HighPart == b.Adapter.HighPart;

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetTargetName(ref TargetName name);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
    private static extern int DisplayConfigSetDeviceInfo(ref HdrStateRequest request);
}
