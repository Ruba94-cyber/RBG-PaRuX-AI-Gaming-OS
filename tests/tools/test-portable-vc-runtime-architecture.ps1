# Inert local fixtures only. Does not verify/create a real signature, build a
# package, load DLLs, or start a process. Run in an isolated PowerShell session.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../scripts/portable-offline-assets.ps1')

$leaves = @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_2.dll',
            'msvcp140_atomic_wait.dll', 'msvcp140_codecvt_ids.dll')
$parent = Join-Path ([IO.Path]::GetTempPath()) ('parux-native-arch-fixture-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $parent 'redist with spaces'
$saved64 = $env:ProgramFiles
$saved32 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$savedOverride = $env:PARUX_VC_REDIST_X64_DIR
$failures = 0
$cases = 0

# Doubles local to this test script. The destination copies and the production
# PE reader are real. No bytes claim to contain Authenticode material.
function Get-Item {
    param([string]$LiteralPath, [string]$Path)
    $name = if ($LiteralPath) { $LiteralPath } else { $Path }
    $item = Microsoft.PowerShell.Management\Get-Item -LiteralPath $name
    if ($item.Name -eq 'vcruntime140.dll') {
        return [pscustomobject]@{ VersionInfo = [pscustomobject]@{ FileVersion = '14.42.34433.0' } }
    }
    return $item
}

function Get-AuthenticodeSignature {
    param([string]$LiteralPath)
    $leaf = [IO.Path]::GetFileName($LiteralPath)
    $script:signatureChecks.Add($leaf)
    $status = if ($leaf -eq $script:unsigned) { 'NotSigned' } else { 'Valid' }
    $publisher = if ($leaf -eq $script:foreignPublisher) { 'O=Fixture Corp' } else { 'O=Microsoft Corporation' }
    return [pscustomobject]@{ Status = $status; SignerCertificate = [pscustomobject]@{ Subject = $publisher } }
}

function Write-Shape {
    param([string]$Path, [string]$Shape)
    $file = [IO.File]::Open($Path, [IO.FileMode]::Create, [IO.FileAccess]::Write)
    try {
        # DOS e_lfanew -> PE/COFF -> fixed optional header + directory slots
        # and a complete section table. No code, imports or signed content.
        $file.SetLength(1024)
        $writer = [IO.BinaryWriter]::new($file)
        try {
            $writer.Write([uint16]0x5a4d)
            $file.Position = 0x3c
            $writer.Write([int]128)
            $file.Position = 128
            $writer.Write([uint32]0x4550)
            $machine = switch ($Shape) { 'x86' { 0x014c } 'arm64' { 0xaa64 } 'arm64ec' { 0xa641 } default { 0x8664 } }
            $writer.Write([uint16]$machine)
            $writer.Write([uint16]1)
            $file.Position = 148
            $writer.Write([uint16]240)
            $writer.Write([uint16]0x2022)
            $writer.Write([uint16]0x020b)
            switch ($Shape) {
                'x86'          { $file.Position = 152; $writer.Write([uint16]0x010b) }
                'pe32'         { $file.Position = 152; $writer.Write([uint16]0x010b) }
                'exe'          { $file.Position = 150; $writer.Write([uint16]0x0022) }
                'not-runnable' { $file.Position = 150; $writer.Write([uint16]0x2020) }
                'wrong-flag'   { $file.Position = 150; $writer.Write([uint16]0x2122) }
                'missing-mz'   { $file.Position = 0; $writer.Write([uint16]0) }
                'missing-pe'   { $file.Position = 128; $writer.Write([uint32]0) }
                'offset-small' { $file.Position = 0x3c; $writer.Write([int]32) }
                'offset-neg'   { $file.Position = 0x3c; $writer.Write([int]-1) }
                'offset-huge'  { $file.Position = 0x3c; $writer.Write([int]::MaxValue) }
                'dos-short'    { $file.SetLength(30) }
                'coff-short'   { $file.SetLength(150) }
                'table-short'  { $file.SetLength(431) }
                'opt-small'    { $file.Position = 148; $writer.Write([uint16]2) }
                'opt-beyond'   { $file.Position = 148; $writer.Write([uint16]65535) }
                'no-sections'  { $file.Position = 134; $writer.Write([uint16]0) }
                'max-sections' { $file.Position = 134; $writer.Write([uint16]97); $file.SetLength(5000) }
            }
        } finally { $writer.Dispose() }
    } finally { $file.Dispose() }
}

function Test-Tuple {
    param([string]$Name, [string]$Shape = 'x64', [switch]$Uniform,
          [string]$ExpectedError = '', [int]$ExpectedChecks = 7)
    $script:cases++
    $destination = Join-Path $parent ('dest ' + $Name)
    $other = Join-Path $parent ('second ' + $Name)
    $script:signatureChecks = [Collections.Generic.List[string]]::new()
    $script:unsigned = if ($Name -eq 'unsigned') { $leaves[-1] } else { '' }
    $script:foreignPublisher = if ($Name -eq 'wrong-publisher') { $leaves[-1] } else { '' }
    try {
        foreach ($leaf in $leaves) {
            $fixtureShape = if ($Uniform -or $leaf -eq $leaves[-1]) { $Shape } else { 'x64' }
            Write-Shape (Join-Path $source $leaf) $fixtureShape
        }
        if ($Name -eq 'missing') { [IO.File]::Delete((Join-Path $source $leaves[-1])) }

        $reported = $null
        try { $version = Copy-PaRuXVcRuntime -Destinations @($destination, $other) }
        catch { $reported = $_.Exception.Message }
        if ($ExpectedError) {
            if ($reported -notlike ('*' + $ExpectedError + '*')) { throw "Expected refusal ($ExpectedError), got '$reported'." }
            if ([IO.Directory]::Exists($destination) -or [IO.Directory]::Exists($other)) {
                throw 'A rejected tuple wrote destination state.'
            }
        } else {
            if ($reported -or $version -ne '14.42.34433.0') { throw "Expected the x64 tuple, got '$reported'." }
            foreach ($folder in @($destination, $other)) {
                if ([IO.Directory]::GetFiles($folder).Length -ne $leaves.Count) { throw 'Incorrect file count.' }
                foreach ($leaf in $leaves) {
                    $original = Get-FileHash -LiteralPath (Join-Path $source $leaf) -Algorithm SHA256
                    $copy = Get-FileHash -LiteralPath (Join-Path $folder $leaf) -Algorithm SHA256
                    if ($original.Hash -ne $copy.Hash) { throw 'Destination bytes differ.' }
                }
            }
        }
        if ($script:signatureChecks.Count -ne $ExpectedChecks) { throw "Unexpected signature-check count $($script:signatureChecks.Count)." }
        for ($i = 0; $i -lt $ExpectedChecks; $i++) {
            if ($script:signatureChecks[$i] -ne $leaves[$i]) { throw 'Signature check did not use the exact leaf order.' }
        }
    } catch {
        $script:failures++
        Write-Host "FAIL $Name : $($_.Exception.Message)"
    }
}

try {
    [IO.Directory]::CreateDirectory($source) | Out-Null
    $env:ProgramFiles = ''
    [Environment]::SetEnvironmentVariable('ProgramFiles(x86)', '')
    $env:PARUX_VC_REDIST_X64_DIR = $source
    Test-Tuple 'valid-x64'
    Test-Tuple 'unsigned' -ExpectedError 'not validly signed by Microsoft'
    Test-Tuple 'wrong-publisher' -ExpectedError 'not validly signed by Microsoft'
    Test-Tuple 'missing' -ExpectedError 'runtime file missing' -ExpectedChecks 6
    Test-Tuple 'all-x86' -Shape 'x86' -Uniform -ExpectedError 'not a native x64 PE32+ DLL' -ExpectedChecks 0
    Test-Tuple 'all-arm64' -Shape 'arm64' -Uniform -ExpectedError 'not a native x64 PE32+ DLL' -ExpectedChecks 0
    foreach ($shape in @('x86','arm64','arm64ec','pe32','exe','not-runnable','wrong-flag','missing-mz','missing-pe',
                         'offset-small','offset-neg','offset-huge','dos-short','coff-short','table-short',
                         'opt-small','opt-beyond','no-sections','max-sections')) {
        Test-Tuple ('mixed-' + $shape) -Shape $shape -ExpectedError 'not a native x64 PE32+ DLL' -ExpectedChecks 6
    }
} finally {
    $env:ProgramFiles = $saved64
    [Environment]::SetEnvironmentVariable('ProgramFiles(x86)', $saved32)
    $env:PARUX_VC_REDIST_X64_DIR = $savedOverride
    if ([IO.Directory]::Exists($parent)) { [IO.Directory]::Delete($parent, $true) }
}

Write-Host "$($cases - $failures)/$cases PASS"
if ($failures -ne 0) { exit 1 }
