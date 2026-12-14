<#
 Read-only controller enumeration (XInput slots, Windows.Gaming.Input, raw HID/RawInput).
 Run with Windows PowerShell 5.1 (WinRT projection). Does not write, pair, or change drivers/settings.
 powershell.exe -NoProfile -File tools/controller/Enumerate-Controllers.ps1
#>
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text; using System.Collections.Generic;
public static class CtlProbe {
  [StructLayout(LayoutKind.Sequential)] public struct XGamepad{public ushort Buttons;public byte LT,RT;public short LX,LY,RX,RY;}
  [StructLayout(LayoutKind.Sequential)] public struct XState{public uint Packet;public XGamepad Pad;}
  [StructLayout(LayoutKind.Sequential)] public struct XCaps{public byte Type,SubType;public ushort Flags;public XGamepad Pad;public ushort VL,VR;}
  [DllImport("xinput1_4.dll")] static extern uint XInputGetState(uint i, out XState s);
  [DllImport("xinput1_4.dll")] static extern uint XInputGetCapabilities(uint i,uint f,out XCaps c);
  public static string XInput(){var sb=new StringBuilder();
    for(uint i=0;i<4;i++){XState s; uint r=XInputGetState(i,out s);
      if(r!=0){sb.AppendLine("  slot "+i+": empty (code "+r+")");continue;}
      XCaps c; XInputGetCapabilities(i,0,out c);
      sb.AppendLine("  slot "+i+": CONNECTED type="+c.Type+" subtype="+c.SubType+" flags=0x"+c.Flags.ToString("X")+" packet="+s.Packet+" buttons=0x"+s.Pad.Buttons.ToString("X4")+" LT="+s.Pad.LT+" RT="+s.Pad.RT+" L=("+s.Pad.LX+","+s.Pad.LY+") R=("+s.Pad.RX+","+s.Pad.RY+")");}
    return sb.ToString();}
  [StructLayout(LayoutKind.Sequential)] struct RIDL{public IntPtr h;public uint t;}
  [DllImport("user32.dll")] static extern uint GetRawInputDeviceList([In,Out]RIDL[] l, ref uint n, uint sz);
  [DllImport("user32.dll",EntryPoint="GetRawInputDeviceInfoW",ExactSpelling=true)] static extern uint GetRawInputDeviceInfoW(IntPtr h,uint cmd,IntPtr data,ref uint sz);

  const uint Hid = 2, DeviceName = 0x20000007, DeviceInfo = 0x2000000b;
  const uint MaxDevices = 1024, MaxNameCharacters = 4096, InfoBytes = 32;
  const uint NativeError = uint.MaxValue;

  public static List<string> Raw() {
    var result = new List<string>();
    uint count = 0, stride = (uint)Marshal.SizeOf(typeof(RIDL));
    if (GetRawInputDeviceList(null, ref count, stride) != 0 || count > MaxDevices) {
      result.Add("  RawInput inventory NOT RUN (unavailable or over limit)."); return result;
    }
    if (count == 0) return result;
    var devices = new RIDL[count];
    uint written = GetRawInputDeviceList(devices, ref count, stride);
    if (written == NativeError || written > devices.Length) {
      result.Add("  RawInput inventory NOT RUN (device list changed or unavailable)."); return result;
    }
    bool incomplete = false;
    var handles = new HashSet<IntPtr>();
    for (int i = 0; i < written; i++) {
      var device = devices[i];
      if (device.t != Hid) continue;
      if (device.h == IntPtr.Zero || !handles.Add(device.h)) { incomplete = true; continue; }

      IntPtr info = Marshal.AllocHGlobal((int)InfoBytes);
      try {
        Marshal.WriteInt32(info, (int)InfoBytes);
        uint infoCapacity = InfoBytes;
        uint infoWritten = GetRawInputDeviceInfoW(device.h, DeviceInfo, info, ref infoCapacity);
        // All fields through the HID usage must be present in RID_DEVICE_INFO.
        if (infoWritten < 24 || infoWritten > InfoBytes || Marshal.ReadInt32(info, 4) != Hid) {
          incomplete = true; continue;
        }

        uint vid = (uint)Marshal.ReadInt32(info, 8), pid = (uint)Marshal.ReadInt32(info, 12);
        ushort up = (ushort)Marshal.ReadInt16(info, 20), us = (ushort)Marshal.ReadInt16(info, 22);
        bool gamepadUsage = up == 1 && (us == 4 || us == 5 || us == 8) || up == 0xFF00;
        if (!gamepadUsage) {
          // A path is only needed to recognize otherwise-unclassified XInput interfaces.
          // It may contain a device identifier, and is never part of the shared report.
          uint nameCapacity = 0;
          if (GetRawInputDeviceInfoW(device.h, DeviceName, IntPtr.Zero, ref nameCapacity) != 0
            || nameCapacity == 0 || nameCapacity > MaxNameCharacters) {
            incomplete = true; continue;
          }
          var utf16 = new char[nameCapacity];
          IntPtr name = Marshal.AllocHGlobal(checked(utf16.Length * 2));
          try {
            // RIDI_DEVICENAME takes character capacity. Inspect only this
            // initialized buffer rather than trusting a returned length as an offset.
            Marshal.Copy(utf16, 0, name, utf16.Length);
            uint characters = nameCapacity;
            uint nameWritten = GetRawInputDeviceInfoW(device.h, DeviceName, name, ref characters);
            if (nameWritten == 0 || nameWritten > nameCapacity * 2 || characters > nameCapacity) {
              incomplete = true; continue;
            }
            Marshal.Copy(name, utf16, 0, utf16.Length);
            int length = Array.IndexOf(utf16, '\0');
            if (length <= 0 || (nameWritten != length && nameWritten != length + 1
              && nameWritten != length * 2 && nameWritten != (length + 1) * 2)) {
              incomplete = true; continue;
            }
            if (new string(utf16, 0, length).IndexOf("IG_", StringComparison.OrdinalIgnoreCase) < 0) continue;
          } finally { Marshal.FreeHGlobal(name); }
        }
        result.Add("  VID_"+vid.ToString("X4")+" PID_"+pid.ToString("X4")
          +" usagePage=0x"+up.ToString("X")+" usage=0x"+us.ToString("X"));
      } finally { Marshal.FreeHGlobal(info); }
    }
    if (incomplete) result.Add("  RawInput inventory INCOMPLETE (one or more device readings unavailable).");
    return result;
  }
}
'@
"== XInput slots (xinput1_4, read-only GetState) =="
try { [CtlProbe]::XInput() } catch { "  XInput inventory NOT RUN (native reader unavailable)." }
"== Raw HID devices: gamepad/joystick usages and XInput-interface (IG_) nodes =="
try { [CtlProbe]::Raw() } catch { "  RawInput inventory NOT RUN (native reader unavailable)." }
"== Windows.Gaming.Input =="
try {
 [void][Windows.Gaming.Input.Gamepad,Windows.Gaming.Input,ContentType=WindowsRuntime]
 [void][Windows.Gaming.Input.RawGameController,Windows.Gaming.Input,ContentType=WindowsRuntime]
 $g=[Windows.Gaming.Input.Gamepad]::Gamepads; "  Gamepad class (XInput-style) count: $($g.Count)"
 $r=[Windows.Gaming.Input.RawGameController]::RawGameControllers; "  RawGameController count: $($r.Count)"
 foreach($c in $r){ "  - '$($c.DisplayName)' HardwareVID=0x{0:X4} PID=0x{1:X4} buttons=$($c.ButtonCount) axes=$($c.AxisCount) switches=$($c.SwitchCount) wireless=$($c.IsWireless) haptics=$($c.ForceFeedbackMotors.Count)" -f $c.HardwareVendorId,$c.HardwareProductId }
} catch { "  WGI inventory NOT RUN (native reader unavailable)." }
