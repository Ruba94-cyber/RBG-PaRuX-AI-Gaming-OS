using System.Runtime.InteropServices;

namespace PaRuX.Server.Orchestration.Gaming;

// Mutation is intentionally isolated from Read()/topology and the game readiness
// policy. Only the consented, journaled streaming controller calls this setter.
internal static partial class GamingHdrDisplayProbe
{
    private const uint SetHdrState = 16;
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

    internal static bool NativeHdrSetterLayoutValid() => NativeX64LayoutValid() &&
        Marshal.SizeOf<HdrStateRequest>() == 24 &&
        Marshal.OffsetOf<HdrStateRequest>(nameof(HdrStateRequest.Value)).ToInt32() == 20;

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

    internal static bool TrySetTransactionalHdr(string displayId, string expected, string requested)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !NativeHdrSetterLayoutValid() ||
            expected is not ("on" or "off") || requested is not ("on" or "off"))
            return false;
        try
        {
            var target = FindTarget(displayId);
            if (target is null || ReadHdrToken(target.Value) != expected) return false;
            if (expected == requested) return true;
            // Bind the write to the same adapter/target just read, and refuse
            // if Windows changed the GDI-to-CCD mapping in the interim.
            if (FindTarget(displayId) is not { } latest || !SameTarget(target.Value, latest))
                return false;
            var request = new HdrStateRequest
            {
                Header = new DeviceInfoHeader
                {
                    Type = SetHdrState, Size = (uint)Marshal.SizeOf<HdrStateRequest>(),
                    Adapter = latest.Adapter, Id = latest.Id
                },
                Value = requested == "on" ? 1u : 0u
            };
            if (DisplayConfigSetDeviceInfo(ref request) != 0) return false;
            // HDR state can settle asynchronously. Bounded readback, not a
            // successful return code alone, is required before reporting success.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (FindTarget(displayId) is not { } current || !SameTarget(latest, current)) return false;
                if (ReadHdrToken(current) == requested) return true;
                Thread.Sleep(100);
            }
            return false;
        }
        catch (Exception ex) when (IsNativeFailure(ex)) { return false; }
    }

    private static bool SameTarget((Luid Adapter, uint Id) a, (Luid Adapter, uint Id) b) =>
        a.Id == b.Id && a.Adapter.LowPart == b.Adapter.LowPart && a.Adapter.HighPart == b.Adapter.HighPart;

    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
    private static extern int DisplayConfigSetDeviceInfo(ref HdrStateRequest request);
}
