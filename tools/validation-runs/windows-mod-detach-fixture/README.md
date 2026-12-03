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

The test pins each ordinary ancestor top-down from the fixed drive root.
It retains directory handles without write/delete sharing, checks the
normalized volume-GUID name beneath the held parent, and rechecks retained
directory identities. It opens only generated fixture leaves and checks that
the live ZIP, independent backup and synthetic receipt are ordinary
single-link files, with the exact names, distinct identities and expected
bounded SHA-256. The fixture includes a same-bytes stale-ID refusal,
wrong-digest and wrong-leaf refusals, and an ordinary hard-linked alias of its
own unrelated fixture file. It checks write/delete sharing refusal, sets
disposition only on the reviewed live handle, closes it, then requires Win32
`ERROR_FILE_NOT_FOUND` under the still-held parent. Backup and receipt must
reopen with their retained identities and bytes; both unrelated ZIPs must be
unchanged. The hard-link cleanup has its own exact identity and link-count
check and also uses only the retained alias handle.

A PASS is evidence only for this disposable primitive on that Windows host.
The fixture does not create a reparse point or prove behavior under actively
raced metadata changes; the chain rejects reparse handles, but a separate
native negative fixture would be needed to exercise that condition.
It does not validate production path admission/ACLs, process or Gaming state,
cross-volume archives, crash durability, loader behavior, or actual mod
disable and rollback. There is no production route. Do not call it from a
real game directory or loosen ACLs to make it pass. Diagnostic only; Windows
execution and assertions are **NOT RUN** as part of this source change.

Primary references: [CreateFileW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew),
[GetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfileinformationbyhandle),
[GetFinalPathNameByHandleW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew),
[GetVolumeInformationByHandleW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getvolumeinformationbyhandlew),
[CreateHardLinkW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createhardlinkw),
[FILE_DISPOSITION_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_disposition_info), and
[SetFileInformationByHandle](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle).
