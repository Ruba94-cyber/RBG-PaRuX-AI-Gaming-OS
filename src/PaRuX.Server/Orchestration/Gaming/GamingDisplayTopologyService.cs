using System.Runtime.InteropServices;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Captures the OS-reported desktop monitors on demand. No raw EDID serial numbers (only a one-way hash),
/// display setting writes, driver calls, long-running polling or user tracking.
/// </summary>
public sealed class GamingDisplayTopologyService
{
    private const uint PrimaryMonitor = 1;
    private const int MaxMonitors = 16;
    private const int CurrentSettings = -1;
    internal readonly record struct TopologyRead(IReadOnlyList<GamingDisplayModeDto> Modes, bool Incomplete);
    private readonly Func<TopologyRead> _read;
    private readonly bool _requiresWindows;

    public GamingDisplayTopologyService()
    {
        _read = ReadWindowsTopology;
        _requiresWindows = true;
    }

    // Fixture-only injection lets headless tests exercise the topology consumer without
    // entering the native Windows reader or changing the production platform gate.
    internal GamingDisplayTopologyService(Func<IReadOnlyList<GamingDisplayModeDto>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        _read = () => new(read(), Incomplete: false);
    }

    internal GamingDisplayTopologyService(Func<TopologyRead> read) =>
        _read = read ?? throw new ArgumentNullException(nameof(read));

    public GamingDisplaySnapshotDto Snapshot() => ReadSnapshot(requireUniqueAliases: false);

    internal GamingDisplaySnapshotDto SnapshotForMutation() => ReadSnapshot(requireUniqueAliases: true);

    private GamingDisplaySnapshotDto ReadSnapshot(bool requireUniqueAliases)
    {
        if (_requiresWindows && !OperatingSystem.IsWindows())
            return new(false, "Display topology requires a Windows desktop.", Array.Empty<GamingDisplayModeDto>());
        try
        {
            TopologyRead reading = _read();
            var modes = NormalizeModes(reading.Modes);
            bool incomplete = reading.Incomplete || modes.Length != reading.Modes.Count;
            if (requireUniqueAliases && incomplete)
                return new(false, "Display topology is ambiguous; no setting can be changed.", Array.Empty<GamingDisplayModeDto>());
            if (modes.Length == 0)
                return new(false, "Windows did not expose an active desktop monitor.", Array.Empty<GamingDisplayModeDto>());
            string message = incomplete
                ? "The display inventory is incomplete. Only the available rows are shown."
                : "Current topology with read-only HDR/WCG state where Windows reports it. VRR and pending display changes are not verified.";
            return new(true, message, modes) { InventoryIncomplete = incomplete };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or InvalidOperationException)
        {
            return new(false, "Display topology is temporarily unavailable.", Array.Empty<GamingDisplayModeDto>());
        }
    }

    internal static GamingDisplayModeDto[] NormalizeModes(IEnumerable<GamingDisplayModeDto> readings) =>
        readings.Take(MaxMonitors).Where(ValidMode)
            .GroupBy(x => x.DisplayId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(x => x.Primary).ThenBy(x => x.X).ThenBy(x => x.Y)
            .ToArray();

    internal static bool ValidMode(GamingDisplayModeDto mode) =>
        !string.IsNullOrWhiteSpace(mode.DisplayId) && mode.DisplayId.Length <= 64 &&
        mode.Width is > 0 and <= 32768 && mode.Height is > 0 and <= 32768 &&
        mode.RefreshRateHz is >= 0 and <= 1000 &&
        (mode.StableId is null || ConsoleMonitorIdentity.ValidStableId(mode.StableId));

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    // Windows displays sometimes expose a useful model/vendor description
    // ("Samsung ...") through DISPLAY_DEVICE. Do not read or persist DeviceID,
    // DeviceKey or monitor serial numbers; only DeviceString is returned.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string deviceName, uint deviceIndex,
        ref DisplayDevice displayDevice, uint flags);

    internal static string? SafeFriendlyName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        return trimmed.Length <= 100 && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    private const uint GetDeviceInterfaceName = 1;   // EDD_GET_DEVICE_INTERFACE_NAME

    /// <summary>
    /// Read-only stable identity of the monitor on this output: EDID manufacturer/product plus a one-way hash of its serial, read from the
    /// per-user-readable Windows device registry. The raw serial never leaves this method; only the code, model name and hash do.
    /// Returns an empty identity when Windows or the registry does not expose it.
    /// </summary>
    internal static ConsoleMonitorIdentity.Info ReadMonitorIdentity(string id) =>
        ReadMonitorIdentityFromInterface(ReadMonitorInterfaceName(id));

    internal static string? ReadMonitorInterfaceName(string id)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
            return EnumDisplayDevices(id, 0, ref device, GetDeviceInterfaceName) ? device.DeviceId : null;
        }
        catch (Exception ex) when (IsMonitorIdentityFailure(ex)) { return null; }
    }

    internal static ConsoleMonitorIdentity.Info ReadMonitorIdentityFromInterface(string? interfaceName)
    {
        if (!OperatingSystem.IsWindows()) return new(null, null, null);
        try
        {
            (string? code, string? instance) = ConsoleMonitorIdentity.ParseInterfaceName(interfaceName);
            if (code is null || instance is null) return new(null, null, null);
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + code + @"\" + instance + @"\Device Parameters", writable: false);
            ConsoleMonitorIdentity.Info info = ConsoleMonitorIdentity.FromEdid(key?.GetValue("EDID") as byte[], instance);
            return info.StableId is not null ? info : ConsoleMonitorIdentity.FromInstancePath(code, instance);
        }
        catch (Exception ex) when (IsMonitorIdentityFailure(ex)) { return new(null, null, null); }
    }

    private static bool IsMonitorIdentityFailure(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException or UnauthorizedAccessException
            or IOException or ArgumentException;

    private static string? ReadFriendlyName(string id)
    {
        try
        {
            var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
            return EnumDisplayDevices(id, 0, ref device, 0)
                ? SafeFriendlyName(device.DeviceString) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // DEVMODEW: the 16-byte display union is expanded as position X/Y,
    // orientation and fixed output. Query only frequency; never change modes.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel;
        public uint PixelsWidth;
        public uint PixelsHeight;
        public uint DisplayFlags;
        public uint Frequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayMonitors", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string deviceName, int mode, ref DevMode settings);

    private static TopologyRead ReadWindowsTopology()
    {
        var result = new List<GamingDisplayModeDto>();
        bool missedMonitor = false;
        bool completed = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr handle, IntPtr hdc, ref Rect bounds, IntPtr context) =>
            {
                // Keep one extra observation so the strict mutation snapshot can
                // detect a truncated inventory. The read-only view keeps its old cap.
                if (result.Count > MaxMonitors) return false;
                var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(handle, ref info) || string.IsNullOrEmpty(info.Device))
                {
                    missedMonitor = true;
                    return true;
                }

                // MONITORINFOEX coordinates can be DPI-logical. Prefer the OS
                // current DEVMODE pixel resolution for a 4K/TV-capable display.
                int width = info.Monitor.Right - info.Monitor.Left;
                int height = info.Monitor.Bottom - info.Monitor.Top;
                var settings = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
                int left = info.Monitor.Left, top = info.Monitor.Top;
                int hz = 0; // 0 means Windows did not report a reliable rate.
                if (EnumDisplaySettings(info.Device, CurrentSettings, ref settings))
                {
                    if (settings.PixelsWidth is > 0 and <= 32768 &&
                        settings.PixelsHeight is > 0 and <= 32768)
                    {
                        width = (int)settings.PixelsWidth;
                        height = (int)settings.PixelsHeight;
                        // DEVMODE position is in physical pixels like the size above; MONITORINFO may be DPI-virtualized.
                        if ((settings.Fields & 0x20) != 0) { left = settings.PositionX; top = settings.PositionY; }
                    }
                    if (settings.Frequency is >= 2 and <= 1000)
                        hz = (int)settings.Frequency;
                }

                GamingHdrDisplayProbe.ColorState color =
                    GamingHdrDisplayProbe.Read(info.Device);
                ConsoleMonitorIdentity.Info identity = ReadMonitorIdentity(info.Device);
                result.Add(new GamingDisplayModeDto(info.Device, (info.Flags & PrimaryMonitor) != 0,
                    left, top, width, height, hz)
                {
                    // The EDID model name is usually clearer than Windows' generic "Generic PnP Monitor".
                    FriendlyName = SafeFriendlyName(identity.ModelName) ?? ReadFriendlyName(info.Device),
                    MonitorCode = identity.Code,
                    StableId = identity.StableId,
                    HdrSupported = color.HdrSupported,
                    HdrEnabled = color.HdrEnabled,
                    ColorMode = color.ColorMode
                });
                return true;
            }, IntPtr.Zero);
        return new(result, Incomplete: !completed || missedMonitor);
    }
}
