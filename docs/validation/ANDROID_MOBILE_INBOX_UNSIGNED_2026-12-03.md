# Android document delivery: exact unsigned technical APK

Android source: `58758c6501ca67beabdf4383425b93c95ef54644`. One clean
source-identified unsigned build passed offline. This is not a release
candidate or a claim of byte-for-byte reproduction for this revision.

| Field | Evidence |
|---|---|
| APK size | 4,600,950 bytes |
| SHA-256 | `907a0c19b2017e5507dad8bb54d0edd10869ced244e217c5af94178f5743f4e1` |
| Manifest | `com.parux.android`, version 4.10.0 (33), min SDK 26, target SDK 35 |
| Inspection | `classes.dex`; arm64-v8a, armeabi-v7a, x86 and x86_64; signature verification rejected the intentionally unsigned file |
| JVM / static analysis | 162 PASS / 0 FAIL / 0 SKIP in 37 suites; Release lint 0 errors, 21 warnings, 2 informational notices |

Android document selection binds to the original paired Core; stale upload
receipts and read retries cannot target a replacement. A file delivery receipt
is not proof of per-file indexing. Complementary Core source `cdf5a462` ran
64 managed Linux tests, including two actual authorized concurrent HTTP
uploads of one name without overwrite. This is not physical device or Windows
filesystem acceptance. Previous [Settings APK](ANDROID_SETTINGS_UNSIGNED_2026-12-03.md)
had two independent matching builds; that older proof does not transfer to
these changed bytes.
