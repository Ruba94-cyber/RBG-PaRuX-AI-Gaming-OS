using System.Runtime.InteropServices;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The driverless virtual pad end to end: the real native shim DLL (built by scripts/build-xinput-shim.ps1) is loaded into this
/// process and asked for pad state while PaRuX's shared-memory backend publishes it. No game, no driver, no second process.
/// The test uses the shim's own section name, so it stands down when a real PaRuX already owns that section.
/// </summary>
[Collection("XInputShimSection")]
public sealed class XInputShimTests
{
    private const uint Success = 0, NotConnected = 1167, Empty = 4306;

    [StructLayout(LayoutKind.Sequential)] private struct XState { public uint Packet; public ushort Buttons; public byte Lt, Rt; public short Lx, Ly, Rx, Ry; }
    [StructLayout(LayoutKind.Sequential)] private struct XVib { public ushort Left, Right; }
    [StructLayout(LayoutKind.Sequential)] private struct XCaps { public byte Type, SubType; public ushort Flags; public XState Pad; public XVib Vib; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GetStateFn(uint index, ref XState state);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint SetStateFn(uint index, ref XVib vib);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GetCapsFn(uint index, uint flags, ref XCaps caps);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GetKeystrokeFn(uint index, uint reserved, IntPtr key);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr GetProcAddress(IntPtr module, IntPtr name);
    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private static string? ShimPath()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, "artifacts", "xinput-shim", "x64", "parux_xinput.dll");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static bool SectionOwnedElsewhere(string section = XInputSectionLayout.SectionName)
    {
        try { using var existing = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(section); return true; }
        catch (FileNotFoundException) { return false; }
        // Failure to inspect is not evidence that an existing section is unused.
        catch (UnauthorizedAccessException) { return true; }
        catch (IOException) { return true; }
    }

    [Fact]
    public void The_layout_matches_the_native_structs_byte_for_byte()
    {
        Assert.Equal(16 + 4 * 28, XInputSectionLayout.TotalSize);
        byte[] section = new byte[XInputSectionLayout.TotalSize];
        XInputSectionLayout.WriteHeader(section, 1234, 0b0101);
        Assert.Equal(0x31495850u, BitConverter.ToUInt32(section, 0));
        Assert.Equal(1u, BitConverter.ToUInt32(section, 4));
        Assert.Equal(1234u, BitConverter.ToUInt32(section, 8));
        Assert.Equal(5u, BitConverter.ToUInt32(section, 12));

        XInputSectionLayout.WriteSlot(section, 2, 9, true, new Xbox360Report(0x1010, 200, 100, -5, 6, 32767, -32768));
        int o = XInputSectionLayout.SlotOffset(2);
        Assert.Equal(9u, BitConverter.ToUInt32(section, o));
        Assert.Equal(1u, BitConverter.ToUInt32(section, o + 4));
        Assert.Equal((ushort)0x1010, BitConverter.ToUInt16(section, o + 8));
        Assert.Equal(200, section[o + 10]);
        Assert.Equal(100, section[o + 11]);
        Assert.Equal((short)-5, BitConverter.ToInt16(section, o + 12));
        Assert.Equal((short)-32768, BitConverter.ToInt16(section, o + 18));
    }

    [WindowsFact("Requires Windows named shared-memory registration for the XInput backend.")]
    public void Slots_are_handed_out_once_and_come_back_when_a_pad_is_disposed()
    {
        string section = "Local\\PaRuX-XInput-Test-" + Guid.NewGuid().ToString("N");
        var backend = new SharedMemoryXInputBackend(section);
        var pads = new List<IVirtualXboxPad>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                IVirtualXboxPad? pad = backend.TryCreatePad(out string? error);
                Assert.True(pad is not null, error);
                pads.Add(pad);
            }
            Assert.Null(backend.TryCreatePad(out string? full));
            Assert.Contains("in use", full);

            pads[1].Dispose();
            IVirtualXboxPad? again = backend.TryCreatePad(out _);
            Assert.NotNull(again);
            pads.Add(again);
        }
        finally { foreach (IVirtualXboxPad pad in pads) pad.Dispose(); }
        Assert.False(SectionOwnedElsewhere(section), "the section is released when the last pad goes");
    }

    [NoXInputBackendFact]
    public void The_backend_reports_no_pad_creation_on_unsupported_hosts()
    {
        var backend = new SharedMemoryXInputBackend();
        Assert.Null(backend.TryCreatePad(out string? error));
        Assert.Contains("Windows only", error);
    }

    private sealed class NoXInputBackendFactAttribute : FactAttribute
    {
        public NoXInputBackendFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "This checks rejection where the Windows backend is unsupported.";
        }
    }

    private const string ShimPrerequisite = "x64 Windows PaRuX XInput shim artifact and, for shared-state cases, an unused section";

    private sealed class ShimDllFactAttribute : FactAttribute
    {
        public ShimDllFactAttribute(bool sharedState = true)
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Requires the native Windows XInput shim.";
                return;
            }
            Skip = OptionalPrerequisite.SkipReasonWhenAbsent(
                RuntimeInformation.ProcessArchitecture == Architecture.X64 && ShimPath() is not null && (!sharedState || !SectionOwnedElsewhere()),
                ShimPrerequisite, OptionalPrerequisite.IsRequired());
        }
    }

    // A loaded shim keeps the shared section mapped; without unloading it, the next shared-state test sees the section as owned.
    private static void ReleaseShim(IntPtr module) => System.Runtime.InteropServices.NativeLibrary.Free(module);

    private static string RequireShim(bool sharedState = true)
    {
        string? dll = ShimPath();
        OptionalPrerequisite.AssertAvailable(
            RuntimeInformation.ProcessArchitecture == Architecture.X64 && dll is not null && (!sharedState || !SectionOwnedElsewhere()),
            ShimPrerequisite);
        return dll ?? throw new InvalidOperationException("XInput shim is not available.");
    }

    [ShimDllFact]
    public void The_real_shim_serves_the_published_pad_and_forwards_to_windows_otherwise()
    {
        string dll = RequireShim();
        IntPtr module = LoadLibraryW(dll);
        Assert.NotEqual(IntPtr.Zero, module);
        var getState = Marshal.GetDelegateForFunctionPointer<GetStateFn>(GetProcAddress(module, "XInputGetState"));
        var getStateEx = Marshal.GetDelegateForFunctionPointer<GetStateFn>(GetProcAddress(module, (IntPtr)100));
        var setState = Marshal.GetDelegateForFunctionPointer<SetStateFn>(GetProcAddress(module, "XInputSetState"));
        var getCaps = Marshal.GetDelegateForFunctionPointer<GetCapsFn>(GetProcAddress(module, "XInputGetCapabilities"));
        var getKey = Marshal.GetDelegateForFunctionPointer<GetKeystrokeFn>(GetProcAddress(module, "XInputGetKeystroke"));

        // PaRuX is not running: the shim must behave like Windows' own XInput (a pad if one is XInput, else "not connected").
        var idle = new XState();
        uint passThrough = getState(0, ref idle);
        Assert.True(passThrough is Success or NotConnected, "pass-through answered " + passThrough);

        var backend = new SharedMemoryXInputBackend();
        IVirtualXboxPad pad = backend.TryCreatePad(out _)!;
        try
        {
            Assert.True(pad.Submit(new Xbox360Report(Xbox360Report.A | Xbox360Report.DpadUp, 255, 17, -1000, 2000, 32767, -32768)));
            var state = new XState();
            Assert.Equal(Success, getState(0, ref state));
            Assert.Equal((ushort)(Xbox360Report.A | Xbox360Report.DpadUp), state.Buttons);
            Assert.Equal(255, state.Lt);
            Assert.Equal(17, state.Rt);
            Assert.Equal((short)-1000, state.Lx);
            Assert.Equal((short)2000, state.Ly);
            Assert.Equal(short.MaxValue, state.Rx);
            Assert.Equal(short.MinValue, state.Ry);
            uint packetBefore = state.Packet;

            // Same state again: the packet number must not move (games use it to skip unchanged reads); a new state moves it.
            pad.Submit(new Xbox360Report(Xbox360Report.A | Xbox360Report.DpadUp, 255, 17, -1000, 2000, 32767, -32768));
            getState(0, ref state);
            Assert.Equal(packetBefore, state.Packet);
            pad.Submit(new Xbox360Report(Xbox360Report.B, 0, 0, 0, 0, 0, 0));
            getState(0, ref state);
            Assert.True(state.Packet > packetBefore);

            // The Ex entry point (ordinal 100) serves the same pad; capabilities say "gamepad"; keystrokes are empty.
            var ex = new XState();
            Assert.Equal(Success, getStateEx(0, ref ex));
            Assert.Equal(Xbox360Report.B, ex.Buttons);
            var caps = new XCaps();
            Assert.Equal(Success, getCaps(0, 0, ref caps));
            Assert.Equal(1, caps.Type);
            Assert.Equal(1, caps.SubType);
            Assert.Equal(Empty, getKey(0, 0, IntPtr.Zero));

            // A game's rumble request lands in the section for PaRuX to forward.
            var vib = new XVib { Left = 40000, Right = 12345 };
            Assert.Equal(Success, setState(0, ref vib));
            Assert.Equal(((ushort)40000, (ushort)12345), SharedMemoryXInputBackend.ReadRumble(0));   // what the bridge forwards to the physical pad
            Assert.Equal(((ushort)0, (ushort)0), SharedMemoryXInputBackend.ReadRumble(3));            // an unused slot has none

            // A slot PaRuX does not serve still goes to Windows.
            var other = new XState();
            Assert.True(getState(1, ref other) is Success or NotConnected);
        }
        finally { pad.Dispose(); }

        // After the pad is gone the shim is a plain pass-through again.
        var after = new XState();
        Assert.True(getState(0, ref after) is Success or NotConnected);
        Assert.NotEqual(0xFFFFFFFFu, after.Packet);
        ReleaseShim(module);
    }

    [ShimDllFact]
    public void A_per_game_controller_profile_changes_what_the_game_reads_through_the_real_shim()
    {
        string dll = RequireShim();
        IntPtr module = LoadLibraryW(dll);
        Assert.NotEqual(IntPtr.Zero, module);
        var getState = Marshal.GetDelegateForFunctionPointer<GetStateFn>(GetProcAddress(module, "XInputGetState"));

        // The raw pad: stick barely off-centre (inside the dead zone) on the left, a clear forward push on the right,
        // face button A held, left trigger lightly pressed, right trigger firmly pressed.
        var raw = new Xbox360Report(Xbox360Report.A, 50, 200, 3000, 0, 0, 20000);
        var profile = new PaRuX.Contracts.GamingControllerProfile
        {
            LeftDeadzone = 8000, TriggerThreshold = 100, InvertRightY = true,
            ButtonRemap = new() { [Xbox360Report.A] = Xbox360Report.B },
        };

        var backend = new SharedMemoryXInputBackend();
        IVirtualXboxPad pad = backend.TryCreatePad(out _)!;
        try
        {
            // Without a profile the game sees the pad untouched.
            Assert.True(pad.Submit(PadFeel.Apply(raw, null)));
            var plain = new XState();
            Assert.Equal(Success, getState(0, ref plain));
            Assert.Equal(Xbox360Report.A, plain.Buttons);
            Assert.Equal((short)3000, plain.Lx);
            Assert.True(plain.Ry > 0);

            // The same physical input with the game's own profile: this is exactly what VirtualPadForwardingSession submits.
            Assert.True(pad.Submit(PadFeel.Apply(raw, profile)));
            var felt = new XState();
            Assert.Equal(Success, getState(0, ref felt));
            Assert.Equal(Xbox360Report.B, felt.Buttons);   // A is remapped to B
            Assert.Equal((short)0, felt.Lx);               // inside the dead zone
            Assert.True(felt.Ry < 0);                      // right stick Y inverted
            Assert.Equal(0, felt.Lt);                      // below the trigger threshold
            Assert.InRange((int)felt.Rt, 1, 199);          // above it: rescaled from the threshold, not passed through
        }
        finally { pad.Dispose(); ReleaseShim(module); }
    }

    [ShimDllFact(sharedState: false)]
    public void A_game_that_passes_a_null_pointer_gets_an_error_not_a_crash()
    {
        string dll = RequireShim(sharedState: false);
        IntPtr module = LoadLibraryW(dll);
        var getKey = Marshal.GetDelegateForFunctionPointer<GetKeystrokeFn>(GetProcAddress(module, "XInputGetKeystroke"));
        var getStateRaw = Marshal.GetDelegateForFunctionPointer<NullStateFn>(GetProcAddress(module, "XInputGetState"));
        Assert.Equal(160u, getStateRaw(0, IntPtr.Zero));   // ERROR_BAD_ARGUMENTS, the answer real XInput gives
        Assert.NotNull(getKey);
        ReleaseShim(module);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint NullStateFn(uint index, IntPtr state);
}
