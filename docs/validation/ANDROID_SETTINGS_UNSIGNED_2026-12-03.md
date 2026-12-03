# Android Settings connection: exact unsigned technical APK

Source: `b928ca7b5813016eb28a908c04d8a6508ea03e41`. Two separately
built exact source directories produced the same **unsigned** bytes. One
intermediate build attempt lost its Gradle process; it is not a third build.

| Field | Evidence |
|---|---|
| APK size | 4,596,638 bytes |
| SHA-256 | `0413fddab9964ab2bac8c6263c6016b48577f4db296f6659da2e73f38704cd7b` |
| Manifest | `com.parux.android`, version 4.10.0 (33); min SDK 26, target SDK 35 |
| Package inspection | `classes.dex`, four ABIs; all eight packaged JNI library hashes match the earlier `24d7c015` package |
| Managed verification | 158 JVM PASS, 0 FAIL, 0 SKIP in 36 suites; Release lint 0 errors, 21 warnings, 2 information notices |

Settings distinguishes a rejected pairing or forbidden request from a
transport failure, fences old client results, and retries the existing
connection without deleting credentials. The four new JVM cases cover
connection classifications, replacement/same-client route changes,
cancellation, and stale results. These runs do not verify real pairing,
a physical phone, network routing, whole-application security, production
distribution, or signing. This is not a release candidate.
