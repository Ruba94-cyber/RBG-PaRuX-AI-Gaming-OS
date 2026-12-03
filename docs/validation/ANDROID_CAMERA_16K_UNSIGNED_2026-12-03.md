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
