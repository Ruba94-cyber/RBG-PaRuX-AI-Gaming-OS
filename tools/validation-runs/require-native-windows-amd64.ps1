# Shared positive architecture check for native acceptance runners.
function Test-PaRuXNativeAmd64([UInt16]$ProcessMachine, [UInt16]$NativeMachine) {
    # IsWow64Process2 returns UNKNOWN for a native process. AMD64 is the
    # native machine, not the architecture an ARM64 emulator presents.
    return $NativeMachine -eq 0x8664 -and $ProcessMachine -eq 0
}

function Assert-PaRuXNativeWindowsAmd64 {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'PaRuX native acceptance requires Windows x64. This script does not simulate a Windows run.'
    }

    # Use the same Windows API from Desktop PowerShell 5.1 and PowerShell 7.
    # Framework RuntimeInformation and environment variables are not trusted
    # for native OS vs WOW/emulated process identity.
    $architectureProbe = @'
using System;
using System.Runtime.InteropServices;

namespace PaRuX.LocalValidation
{
    public static class WindowsArchitecture
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        public static bool TryRead(out ushort processMachine, out ushort nativeMachine)
        {
            return IsWow64Process2(GetCurrentProcess(), out processMachine, out nativeMachine);
        }
    }
}
'@
    [UInt16]$processMachine = 0
    [UInt16]$nativeMachine = 0
    try {
        if (-not ('PaRuX.LocalValidation.WindowsArchitecture' -as [type])) {
            Add-Type -TypeDefinition $architectureProbe -Language CSharp -ErrorAction Stop
        }
        $observed = [PaRuX.LocalValidation.WindowsArchitecture]::TryRead([ref]$processMachine, [ref]$nativeMachine)
    } catch {
        throw 'PaRuX could not observe native Windows and runner architecture. Use a supported native Windows x64 host and x64 PowerShell.'
    }
    if (-not $observed) {
        throw 'PaRuX could not observe native Windows and runner architecture. Use a supported native Windows x64 host and x64 PowerShell.'
    }
    if (-not (Test-PaRuXNativeAmd64 -ProcessMachine $processMachine -NativeMachine $nativeMachine) -or
        -not [Environment]::Is64BitProcess) {
        throw 'PaRuX acceptance requires native AMD64 Windows and a native x64 PowerShell process. ARM64 and WOW/emulation are not accepted.'
    }
}
