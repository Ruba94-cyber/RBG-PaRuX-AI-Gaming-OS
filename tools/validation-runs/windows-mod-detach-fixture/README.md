# Disposable Windows mod-detach primitive fixture

This opt-in diagnostic is separate from PaRuX production code and the release gates.
Run in a standard local Windows session with the .NET 10 SDK and a plain local fixed-NTFS temp directory:

```powershell
dotnet run --project tools/validation-runs/windows-mod-detach-fixture -c Release -- --run-disposable-fixture
```

The tool accepts no paths, needs no elevation, and creates a fresh random temp
directory. It uses inert ZIPs it writes itself; no game, loader, mod code,
real receipt, or user-managed mod path is opened. The JSON status and exit
codes are **PASS (0)**, **FAIL (1)**, and **NOT RUN (2)**. Unsupported
hosts or invocation without the exact opt-in never create fixture files. The
tool attempts scoped, nonrecursive cleanup; changed content stops cleanup
instead of being removed. An interrupted run can leave inert fixtures.

The test holds open ordinary fixture directory and file handles, confirms a
competing write/delete-access open is share-denied, verifies independent
single-link backup and live file identity and content, sets disposition only
on the reviewed live handle, closes it, and requires Win32 `ERROR_FILE_NOT_FOUND`
at the original name while the fixture parent remains held. The backup and
unrelated file are checked against original content; the backup also reopens
at its original name.

A PASS is evidence only for this primitive on this test host. It does not
validate production ancestor/reparse race defenses, games/process policy,
general rollback, power-failure behavior, other filesystems, or PaRuX detach
readiness. No production detach API is enabled. Linux can compile the program
and verify NOT RUN, not execute the Windows assertions.

Primary references: [CreateFileW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew),
[GetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfileinformationbyhandle),
[FILE_DISPOSITION_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_disposition_info), and
[SetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle).
