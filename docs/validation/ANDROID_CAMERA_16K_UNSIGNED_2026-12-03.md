# Exact unsigned Android technical APK after the CameraX fix

Clean source `5d6915bba6fb67e22e8c6af663fe25a5f6640a3f`. This is an unsigned
technical artifact, not a signing or release candidate.

| Evidence | Actual outcome |
|---|---|
| APK SHA-256 | `08c27927233607e4cc8a095b4964974c2b28af7622cfec038fe8ddfc21df0d8e` (4,644,005 bytes) |
| App identity | `com.parux.android`, version 4.10.0 (33), min SDK 26, target SDK 35; exact Git SHA in DEX and expected absence of signing |
| Build | JDK 17.0.21.1, Gradle 8.9, AGP 8.7.2, Kotlin 2.1.21; clean, offline, ordinary minified Release APK |
| Tests | **167 Release JVM PASS / 0 FAIL / 0 SKIP**. Matching CameraX/toolchain development run also had 167 Debug JVM passes and Release lint 0 errors / 36 warnings / 2 informational notices |
| Native compatibility preflight | Official Build Tools 35 `zipalign -c -P 16 -v 4` PASS; exact receipt-bound ELF and stored ZIP alignment PASS for **12 native members across arm64-v8a, armeabi-v7a, x86 and x86_64** |
| Scoped dependency evidence | 121 resolved Maven runtime components; CameraX runtime modules at 1.4.2, no matches in the completed OSV query for those public coordinates |
| Repeatability and device | Two independent clean working trees built offline with the build cache disabled and produced byte-identical unsigned APKs; both static checks passed independently. Actual 16 KiB phone, camera/QR scanning, pairing and Core exchange NOT RUN |

The [prior exact unsigned APK](ANDROID_PICKER_UNSIGNED_2026-12-03.md) is a
separate retained negative artifact. A static pass here does not establish
Android runtime, physical acceptance, complete security, dependency-license
or Windows packaging results.

| Scoped advisory evidence | SHA-256 |
|---|---|
| CycloneDX runtime BOM | `e24953c4e788940f0758c548570e3f7f3c768ba615db22652d5348d0c0fadcf4` |
| Submitted public Maven batch | `18fb2aeafd795669e90c8d72dc0e8f5a8d01d4c2d88ef672a4a3660272684417` |
| Returned advisory response | `1d5a677dadf1933cfc2a35c28fbc203f25b7a638ac614dc9cd3c4432a9865f25` |

See [Android page sizes](https://developer.android.com/guide/practices/page-sizes),
[AGP 8.7 release compatibility](https://developer.android.com/build/releases/agp-8-7-0-release-notes),
and [Kotlin build compatibility](https://kotlinlang.org/docs/gradle-configure-project.html).

## Later exact APK with localized context

The clean tracked source 2daee1a2601134dfa8701b5a8fd722170fd373fe includes the
Android localized exact context readout. A bounded one-worker offline Gradle
retry built the ordinary minified unsigned Release artifact after the initial
multi-task daemon disappeared. This is one completed build, not a new pair
of independent matching builds.

- APK: **4,644,433 bytes**, SHA-256
  **48f6dd7e3b2629f742996597f25bf9e0621f9dee85546018b5ca657985fae368**.
  Exact source marker, com.parux.android, version 4.10.0 (33), min SDK 26,
  target SDK 35 and unsigned status verified.
- **168 Release JVM PASS / 0 FAIL / 0 SKIP** in 38 suites. Release lint:
  **0 errors, 19 warnings, 2 informational notices**.
- All **12** native members across the four configured ABIs passed the
  exact-artifact 16 KiB ELF and ZIP preflight. The official Android Build
  Tools 35 full zipalign check passed. Static inventory SHA-256:
  9bfe00adc69c6fa6a7d695ebe3cfae7627ef02df57e1414acfd8bfbcb7ef3962.
- The earlier two-build reproduction and 121-coordinate OSV receipt above
  remain historical. This technical APK was not signed, installed, paired,
  or approved for release. Physical 16 KiB handset and real camera NOT RUN.

The refreshed exact APK also has a fresh resolved Release APK-bound
CycloneDX runtime inventory, covering 121 public Maven coordinates. The
actual fresh OSV response reported no matches for the submitted coordinates.
It is not a license, native-binary, reachability or platform audit.

| Refreshed scoped evidence | SHA-256 |
|---|---|
| APK-bound runtime BOM | 5c34dbc78821290f1bf5fd2d4db9e37d843ad21ffc49b9eb937c604dd7b8a4f0 |
| Submitted public coordinate batch (identical to the earlier public request) | 18fb2aeafd795669e90c8d72dc0e8f5a8d01d4c2d88ef672a4a3660272684417 |
| Fresh response bytes | 1d5a677dadf1933cfc2a35c28fbc203f25b7a638ac614dc9cd3c4432a9865f25 |
| Receipt binding the BOM, request and response | aeeab7ab151dafef926c1e857efe3f1daae779cf6243755a2f5a99239e69f934 |

The same artifact's cached Maven evidence has **116 direct POM license
declarations** and **5 without a direct declaration**. This does not infer
parent/POM licensing or clear any component for redistribution. All **12**
APK native libraries each matched one cached standard AAR JNI entry by
uncompressed bytes across the exact resolved graph. That is byte attribution,
not proof of the Android build merger's provenance or a native run.

| Additional scoped evidence | SHA-256 |
|---|---|
| Direct POM declaration inventory | 2ff37f624915c19b9e9d805b4dcee827467b0a6f113198354333708fad30c1df |
| Cached AAR byte comparison | 059ef51adcd6e70e829c9d4dabda20b948ec0a839ea0fd1f65f6ec1a2e63a1bb |
