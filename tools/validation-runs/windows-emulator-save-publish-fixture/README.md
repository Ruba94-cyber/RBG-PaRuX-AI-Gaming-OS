# Windows single-save create-only publish fixture

Run with .NET 10 in a normal local Windows session. The diagnostic takes no
paths and creates only its own random temporary directory on plain fixed
NTFS. No game, live save folder, PaRuX route, or production code calls it.

```powershell
dotnet run --project tools/validation-runs/windows-emulator-save-publish-fixture -c Release -- --run-disposable-fixture
```

The tool tests one exact file, not a restore transaction. It keeps a held
source file and destination directory, checks their actual NTFS volume
identity, and validates the held staging digest. Then, for one literal
fixture leaf only, it asks Windows (`ntdll!NtSetInformationFile` with `FileRenameInformation`) to rename that exact handle relative to
the held directory with **ReplaceIfExists=false**. No absolute-path, ordinary
move, copy-delete, or replace fallback exists. It checks the staged bytes
and occupied leaf before/after refused operations, verifies an earlier
cancellation and mismatched digest leave the target absent, and verifies on
success that the destination has the original staged file identity, matching
bytes, and that an unrelated file remains unchanged. The tool attempts only
nonrecursive cleanup of its own generated fixture data.

A managed layout/leaf check is available with `--check-managed-layout`. JSON
`PASS` (0) means the native disposable fixture passed; `FAIL` (1) means any
required assertion or native call failed; `NOT RUN` (2) means only managed
checks, unsupported prerequisites, or no opt-in. Compiling on Linux cannot
establish that the Win32 rename call accepts the handle-relative request.
No untested platform fallback should be added if a native fixture fails.

The managed scoped-restore preparation places immutable ready staging under
the PaRuX data root. That root and an eventual owner-selected save folder
may be on different volumes: this primitive cannot publish across volumes.
A production design needs a separately secured destination-volume staging
lifecycle and fresh exact owner-reviewed destination/leaf binding; this tool
does not create one. It does not prove real-path ancestry across adversarial
changes, existing-file replacement, multi-file rollback/atomicity, durability
across power loss, or any live-game behavior.

Primary references: [FILE_RENAME_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_rename_info),
[FILE_RENAME_INFORMATION](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_rename_information),
[SetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle),
[CreateFileW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew),
and [GetFinalPathNameByHandleW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew).
