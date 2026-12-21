# The same exact Microsoft CRT roster copied beside each native runtime and
# verified in a complete Corporate distribution. Defines no host actions.
function Get-PaRuXAppLocalVcRuntimeNames {
    @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll',
        'msvcp140_2.dll', 'msvcp140_atomic_wait.dll', 'msvcp140_codecvt_ids.dll')
}
