# Same explicit local fixture inputs used by the opt-in TypeScript/Python
# declaration pipes. Metadata only: no parser, package, model or version probe.
function Read-PaRuXSemanticParserFile([string]$Path, [string]$InputLabel, [string[]]$Extensions) {
    $failure = "BLOCKED: $InputLabel must identify an ordinary, nonempty local parser fixture file."
    try {
        $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
        $localAbsolute = if ($windows) { $Path -cmatch '^[A-Za-z]:[\\/][^:]*$' }
            else { $Path.StartsWith('/', [StringComparison]::Ordinal) -and !$Path.StartsWith('//', [StringComparison]::Ordinal) }
        if (!$localAbsolute -or $Path -match '[\x00-\x1f"<>|*?]' -or $Path -match '(?:^|[\\/])\.{1,2}(?:$|[\\/])') { throw $failure }
        $full = [IO.Path]::GetFullPath($Path)
        if ($windows -and [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne [IO.DriveType]::Fixed) { throw $failure }
        $extension = [IO.Path]::GetExtension($full)
        if ($extension -notin $Extensions) { throw $failure }
        $file = Get-PaRuXResidentCandidateFile -ArtifactPath $full -Extension $extension
        if ($file.FullName -cne $full -or $file.Length -le 0 -or ($file.Attributes -band [IO.FileAttributes]::Device)) { throw $failure }
        return [pscustomobject]@{
            Input = $InputLabel; Path = $full; SelectedPath = $Path; Length = $file.Length
            Modified = $file.LastWriteTimeUtc.Ticks; Created = $file.CreationTimeUtc.Ticks
        }
    } catch { throw $failure }
}

function Get-PaRuXSemanticParserPrerequisites($Spec) {
    if ($Spec.TypeScriptPlants -gt 0) {
        $nodeName = 'PARUX_TYPESCRIPT_TEST_NODE'
        $workerName = 'PARUX_TYPESCRIPT_TEST_WORKER'
        $node = Read-PaRuXSemanticParserFile ([Environment]::GetEnvironmentVariable($nodeName, 'Process')) $nodeName @('.exe')
        $worker = Read-PaRuXSemanticParserFile ([Environment]::GetEnvironmentVariable($workerName, 'Process')) $workerName @('.mjs', '.cjs', '.js')
        # Mirrors the exact companion allowed by TypeScriptSyntaxProcess.CreateStartInfo.
        $compilerPath = Join-Path ([IO.Path]::GetDirectoryName($worker.Path)) 'node_modules/typescript/lib/typescript.js'
        $compiler = Read-PaRuXSemanticParserFile $compilerPath 'the selected TypeScript worker companion typescript.js' @('.js')
        $node; $worker; $compiler
    }
    if ($Spec.PythonPlants -gt 0) {
        $exeName = 'PARUX_PYTHON_AST_TEST_EXE'
        $pythonWorkerName = 'PARUX_PYTHON_AST_TEST_WORKER'
        $python = Read-PaRuXSemanticParserFile ([Environment]::GetEnvironmentVariable($exeName, 'Process')) $exeName @('.exe')
        $pythonWorker = Read-PaRuXSemanticParserFile ([Environment]::GetEnvironmentVariable($pythonWorkerName, 'Process')) $pythonWorkerName @('.py')
        $python; $pythonWorker
    }
}

function Assert-PaRuXSemanticParserPrerequisitesUnchanged($Spec, [object[]]$Expected) {
    $current = @(Get-PaRuXSemanticParserPrerequisites $Spec)
    if ($current.Count -ne $Expected.Count) { throw 'BLOCKED: the reviewed parser fixture selections changed.' }
    for ($i = 0; $i -lt $current.Count; $i++) {
        $a = $current[$i]; $b = $Expected[$i]
        if ($a.Input -cne $b.Input -or $a.Path -cne $b.Path -or $a.SelectedPath -cne $b.SelectedPath -or
            $a.Length -ne $b.Length -or $a.Modified -ne $b.Modified -or $a.Created -ne $b.Created) {
            throw 'BLOCKED: the reviewed parser fixture selections changed.'
        }
    }
}
