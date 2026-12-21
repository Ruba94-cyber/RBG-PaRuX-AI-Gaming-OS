# A first-boot Corporate distribution may never carry an earlier machine's
# state. Use relative archive member names only; never inspect those payloads.
function Assert-PaRuXCorporateNoMachineLocalMembers {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$Names)

    foreach ($name in $Names) {
        $parts = $name.Split('/')
        $leaf = $parts[-1]
        $isOrdinaryState = ($parts.Count -gt 1 -and $parts[0] -ieq 'PaRuXData' -and
            ($parts[1] -iin @('server', 'history', 'attachments') -or
                ($parts.Count -eq 2 -and $leaf -imatch '\Aparux\.db(?:(?:-wal|-shm|-journal)|\.import-tmp)?\z'))) -or
            $leaf -imatch '\A(?:bootstrap\.json|(?:rag|knowledge)\.db(?:-wal|-shm|-journal)?)\z'
        # Named account storage/sidecars mirror the Core reserved members. Exact
        # GUID-suffixed staging names can survive an interrupted provisioning.
        $isNamedState = $name -imatch '(?:\A|/)corporate-humans(?:\.init-[0-9a-f]{32})?(?:/|\z)' -or
            $leaf -imatch '\A(?:corporate-human-installation\.(?:v1|lock)|corporate-human-accounts\.db(?:\.[0-9a-f]{32}\.init)?(?:-wal|-shm|-journal)?)\z'
        if ($isOrdinaryState -or $isNamedState) {
            throw 'The Corporate distribution contains reserved machine-local state; build from a clean stage.'
        }
    }
}
