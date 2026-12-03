# Android picker: exact unsigned technical APK, 16 KiB check failed

Source `93745022895d3f784d86fe2b64ed11261ccb5d1e` compiled offline from a
clean checkout. This APK is **not a release candidate**.

| Evidence | Observed |
|---|---|
| APK size / SHA-256 | 4,602,022 bytes / `48e81ae32723e691f23c95fce3de34e243a4e002c985a6780d17ed4fa4d5bad4` |
| Identity | Compiled source marker in DEX, `com.parux.android`, 4.10.0 (33), min SDK 26, target SDK 35; deliberately unsigned |
| Software test | 167 JVM PASS / 0 FAIL / 0 SKIP in 38 suites; Release lint 0 errors, 36 warnings, 2 informational notices |
| ZIP packaging | Official `zipalign -c -P 16 -v 4` with SDK Build Tools 35.0.0: PASS |
| Actual ELF load alignment | Native CameraX image processing library: **4 KiB, FAIL** across the four packaged ABIs. AndroidX Graphics Path: 16 KiB across the same ABIs |
| Reproducibility / device | One clean APK completed; the second run stopped before build on a Gradle cache lock from an independent diagnostic. Physical 4/16 KiB device, camera and paired Core NOT RUN |

The 16 KiB ELF check used the unmodified bytes from the packaged APK, not
just the ZIP placement and not source dependency names. All eight native
libraries were ordinary stored members. The failing camera binaries in the
artifact match the official CameraX 1.3.4 AAR; official CameraX 1.4.2 supplier
bytes measured 16 KiB for all four ABIs. This supplier result alone cannot
verify a modified APK. Verify the actual packaged graph, zipalign, ELF
segments and real 16 KiB camera/paired acceptance after rebuilding.

See [Android page-size guidance](https://developer.android.com/guide/practices/page-sizes)
and [CameraX release notes](https://developer.android.com/jetpack/androidx/releases/camera).
