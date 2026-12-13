# Inert tests: import only the actual helper ASTs. No launcher, network,
# bootstrap token, app/installer, or native host observations.
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Corporate harness does not parse.' }
foreach ($name in @('Get-CorporateColdBootstrapEntry', 'Assert-CorporateColdBootstrapAbsent', 'Read-CorporateColdBootstrap', 'Wait-CorporateColdCore')) {
    $found = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (!$found) { throw "Missing exact cold-start helper: $name" }
    Invoke-Expression $found.Extent.Text
}

$count = 0
function Require([bool]$Pass, [string]$Name) {
    if (-not $Pass) { throw "Failed: $Name" }
    $script:count++
}
function Require-Refused([scriptblock]$Call, [string]$Reason, [string]$Name) {
    $message = $null
    try { $null = & $Call } catch { $message = $_.Exception.Message }
    Require ($null -ne $message -and $message.Contains($Reason, [StringComparison]::Ordinal)) $Name
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('corporate-cold-fixture-' + [Guid]::NewGuid().ToString('N'))
$server = Join-Path $root 'server'
$file = Join-Path $server 'bootstrap.json'
try {
    [IO.Directory]::CreateDirectory($root) > $null
    Assert-CorporateColdBootstrapAbsent $root
    Require ($null -eq (Get-CorporateColdBootstrapEntry $root)) 'missing server is an observed absence'
    [IO.Directory]::CreateDirectory($server) > $null
    Assert-CorporateColdBootstrapAbsent $root
    Require ($null -eq (Get-CorporateColdBootstrapEntry $root)) 'empty ordinary server is an observed absence'
    [IO.File]::WriteAllText($file, 'neutral synthetic data')
    Require-Refused { Assert-CorporateColdBootstrapAbsent $root } 'existing package bootstrap' 'existing file is not cold'
    Require (([IO.File]::ReadAllText($file)) -ceq 'neutral synthetic data') 'existing file not altered or removed'
    [IO.File]::WriteAllText($file, '')
    Require-Refused { Read-CorporateColdBootstrap (Get-CorporateColdBootstrapEntry $root) } 'Invalid bootstrap length' 'empty held entry cannot admit a bootstrap'
    [IO.File]::WriteAllText($file, (' ' * 4097))
    Require-Refused { Read-CorporateColdBootstrap (Get-CorporateColdBootstrapEntry $root) } 'Invalid bootstrap length' 'oversized held entry cannot admit a bootstrap'
    [IO.File]::WriteAllText($file, '{"note":"neutral synthetic data"}')
    Require ((Read-CorporateColdBootstrap (Get-CorporateColdBootstrapEntry $root)).note -ceq 'neutral synthetic data') 'bounded ordinary UTF-8 object can be parsed'
    [IO.File]::Delete($file)
    [IO.Directory]::CreateDirectory($file) > $null
    Require-Refused { Assert-CorporateColdBootstrapAbsent $root } 'ambiguous bootstrap entry' 'directory at bootstrap path is not absence'
    [IO.Directory]::Delete($file)
    [IO.Directory]::Delete($server)
    [IO.File]::WriteAllText($server, 'neutral synthetic data')
    Require-Refused { Assert-CorporateColdBootstrapAbsent $root } 'ordinary package server directory' 'wrong-kind server prevents deeper probe'
    Require-Refused { Assert-CorporateColdBootstrapAbsent (Join-Path $root 'missing') } 'missing' 'missing package root is not absence'
} finally {
    if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root, $true) }
}

$clock = @{ Ms = 0; Reads = 0; Calls = 0; Limits = [Collections.Generic.List[int]]::new() }
$elapsed = { $clock.Ms }
$pause = { param($ms) $clock.Ms += $ms }
$value = Wait-CorporateColdCore 1000 $elapsed {
    $clock.Reads++; $clock.Reads -eq 2
} {
    param($ms) $clock.Limits.Add($ms); $clock.Calls++
    if ($clock.Calls -eq 1) { 503 } else { 200 }
} $pause
Require ($clock.Reads -eq 2 -and $clock.Calls -eq 2 -and $value -eq 600) 'only exact 200 after one admitted bootstrap completes readiness'
Require ($clock.Limits[0] -eq 700 -and $clock.Limits[1] -eq 400) 'HTTP probes consume the shared remaining budget'

$clock.Ms = 0
Require-Refused {
    Wait-CorporateColdCore 600 $elapsed { $false } { throw 'unexpected probe' } $pause
} 'did not observe a new Core bootstrap' 'missing bootstrap expires without any readiness probe'
Require ($clock.Ms -eq 600) 'missing bootstrap delay is bounded'

$clock.Ms = 0
Require-Refused {
    Wait-CorporateColdCore 350 $elapsed { $true } { 204 } $pause
} 'did not observe a successful Core readiness response' 'HTTP 204 is not readiness'
Require ($clock.Ms -eq 350) 'poll delay is clipped to remaining time'

$clock.Ms = 0
Require-Refused {
    Wait-CorporateColdCore 500 $elapsed { $clock.Ms = 500; $true } { throw 'unexpected probe' } $pause
} 'did not observe a successful Core readiness response' 'no probe starts after bootstrap consumed the budget'

$clock.Ms = 0
Require-Refused {
    Wait-CorporateColdCore 100 $elapsed { $true } { $clock.Ms = 100; 200 } $pause
} 'did not observe a successful Core readiness response' 'late 200 cannot establish cold start'

$clock.Ms = 0; $clock.Calls = 0
$value = Wait-CorporateColdCore 1000 $elapsed { $true } {
    $clock.Calls++
    if ($clock.Calls -eq 1) { throw [System.Net.Http.HttpRequestException]::new('synthetic unavailable') }
    200
} $pause
Require ($clock.Calls -eq 2 -and $value -eq 300) 'transient transport error does not certify health or reset the budget'

$source = $ast.Extent.Text
$absent = $source.IndexOf('Assert-CorporateColdBootstrapAbsent $dataRoot', [StringComparison]::Ordinal)
$launch = $source.IndexOf('$appProc = Start-Process (Join-Path $app "PaRuX.exe")', [StringComparison]::Ordinal)
$wait = $source.IndexOf('$coldMilliseconds = Wait-CorporateColdCore', [StringComparison]::Ordinal)
$metric = $source.IndexOf('$R.cold_start_to_core_s =', [StringComparison]::Ordinal)
Require ($absent -ge 0 -and $absent -lt $launch -and $launch -lt $wait -and $wait -lt $metric) 'real cold metric follows absent, launch, then observed readiness'
Write-Host "PASS: $count Corporate cold-start evidence assertions."
