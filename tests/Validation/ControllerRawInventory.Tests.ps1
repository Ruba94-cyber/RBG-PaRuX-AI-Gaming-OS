# Exercise the exact embedded C# inventory with recording native function stand-ins.
# Do not run the physical Windows probe.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$probe = Join-Path $PSScriptRoot '../../tools/controller/Enumerate-Controllers.ps1'
$tokens = $null
$issues = $null
$null = [System.Management.Automation.Language.Parser]::ParseFile($probe, [ref]$tokens, [ref]$issues)
if ($issues.Count) { throw 'Controller probe has invalid PowerShell syntax.' }
$source = Get-Content -LiteralPath $probe -Raw
$body = [regex]::Match($source, "(?s)Add-Type -TypeDefinition @'\r?\n(.*?)\r?\n'@").Groups[1].Value
if (-not $body) { throw 'Controller probe body not found.' }
$ports = @'
  public static int Mode, MetadataCalls, NameCalls;
  static uint GetRawInputDeviceList(RIDL[] list, ref uint n, uint stride) {
    if (list == null) {
      n = Mode == 2 ? 1025u : 2u;
      return Mode == 1 ? uint.MaxValue : 0;
    }
    list[0].h = new IntPtr(1); list[0].t = 2;
    list[1].h = new IntPtr(Mode == 6 ? 1 : 2); list[1].t = 2;
    if (Mode == 3) return uint.MaxValue;
    if (Mode == 4) return n + 1;
    if (Mode == 5) return 1;
    return 2;
  }
  static uint GetRawInputDeviceInfoW(IntPtr handle,uint command,IntPtr data,ref uint n) {
    int index = handle.ToInt32();
    if (command == 0x2000000b) {
      MetadataCalls++;
      Marshal.WriteInt32(data,4, Mode == 9 && index == 1 ? 1 : 2);
      Marshal.WriteInt32(data,8,0xF11A);
      Marshal.WriteInt32(data,12,index);
      Marshal.WriteInt16(data,20,1);
      Marshal.WriteInt16(data,22,(short)(index == 1 ? 5 : 6));
      if (Mode == 7 && index == 1) return uint.MaxValue;
      if (Mode == 8 && index == 1) return 23;
      return 32;
    }
    NameCalls++;
    string privatePath = Mode == 13 ? "private-test-unrelated" : "private-test-device#IG_07";
    if (data == IntPtr.Zero) {
      n = Mode == 10 ? 4097u : (uint)privatePath.Length + 1;
      return Mode == 11 ? uint.MaxValue : 0;
    }
    char[] buffer = (privatePath + (Mode == 15 ? "X" : "\0")).ToCharArray();
    Marshal.Copy(buffer,0,data,buffer.Length);
    if (Mode == 12) return uint.MaxValue;
    if (Mode == 14) return (uint)buffer.Length * 2;
    if (Mode == 16) return 1;
    return (uint)buffer.Length;
  }
'@
$list = '[DllImport("user32.dll")] static extern uint GetRawInputDeviceList([In,Out]RIDL[] l, ref uint n, uint sz);'
$info = '(?m)^  \[DllImport\("user32\.dll",EntryPoint="GetRawInputDeviceInfoW"[^\r\n]*\r?$'
if (-not $body.Contains($list) -or [regex]::Matches($body, $info).Count -ne 1) { throw 'Unexpected native declarations.' }
$fixture = [regex]::Replace($body.Replace($list, $ports), $info, '')
Add-Type -TypeDefinition $fixture

$failures = 0
function Confirm-RawInventory([int]$Mode, [int]$ExpectedRows, [string]$Status, [int]$ExpectedMetadata, [int]$ExpectedNames) {
    [CtlProbe]::Mode = $Mode
    [CtlProbe]::MetadataCalls = 0
    [CtlProbe]::NameCalls = 0
    try {
        $items = @([CtlProbe]::Raw())
        $rows = @($items | Where-Object { $_ -like '  VID_*' })
        $summary = @($items | Where-Object { $_ -like '  RawInput inventory*' })
        if ($rows.Count -ne $ExpectedRows -or
            ($rows | Where-Object { $_ -cnotmatch '^  VID_F11A PID_000[12] usagePage=0x1 usage=0x[56]$' }) -or
            ($items -match 'private-test-') -or
            [CtlProbe]::MetadataCalls -ne $ExpectedMetadata -or [CtlProbe]::NameCalls -ne $ExpectedNames -or
            ($Status -eq '' -and $summary.Count -ne 0) -or
            ($Status -ne '' -and ($summary.Count -ne 1 -or $summary[0] -notlike "  RawInput inventory $Status*"))) {
            throw 'Unexpected inventory or native call count.'
        }
        "PASS: RawInput scenario $Mode"
    } catch {
        $script:failures++
        "FAIL: RawInput scenario $Mode"
    }
}

Confirm-RawInventory 0 2 '' 2 2        # normal HID and otherwise unclassified IG_ interface
Confirm-RawInventory 1 0 'NOT RUN' 0 0 # initial native error
Confirm-RawInventory 2 0 'NOT RUN' 0 0 # unbounded native count refused before allocation
Confirm-RawInventory 3 0 'NOT RUN' 0 0 # device churn before the bounded list read
Confirm-RawInventory 4 0 'NOT RUN' 0 0 # returned count exceeds allocated capacity
Confirm-RawInventory 5 1 '' 1 0        # shrinking list does not read unused slots
Confirm-RawInventory 6 1 'INCOMPLETE' 1 0 # duplicate handle is not an extra device
Confirm-RawInventory 7 1 'INCOMPLETE' 2 2 # ejected device leaves healthy sibling
Confirm-RawInventory 8 1 'INCOMPLETE' 2 2 # short native info is not a full row
Confirm-RawInventory 9 1 'INCOMPLETE' 2 2 # wrong native type is not HID evidence
Confirm-RawInventory 10 1 'INCOMPLETE' 2 1 # oversized device name never fetched
Confirm-RawInventory 11 1 'INCOMPLETE' 2 1 # name query failed
Confirm-RawInventory 12 1 'INCOMPLETE' 2 2 # name fetch failed
Confirm-RawInventory 13 1 '' 2 2        # non-controller node stays excluded
Confirm-RawInventory 14 2 '' 2 2        # returned byte count is not interpreted as an index
Confirm-RawInventory 15 1 'INCOMPLETE' 2 2 # unterminated identifier in the full bounded buffer
Confirm-RawInventory 16 1 'INCOMPLETE' 2 2 # reported bytes cannot contradict readback length
if ($failures -ne 0) { throw "$failures RawInput fixture(s) failed." }
