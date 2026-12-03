# Android Guava remediation and unsigned technical checkpoint

The clean public source `2e991cc740fd2f773611072646b022bae7f178bf`
built offline with JDK 17 and Gradle 8.9. The offline Gradle Debug JVM XML
reports contain **117 executed and passed, zero failures, errors or skips**
across 24 suites. Release validation and assembly ran R8 and release lint.
The existing tested compile-SDK warning from the Android Gradle plugin does
not establish SDK-level runtime compatibility.

| Artifact property | Observed value |
|---|---|
| Application ID | `com.parux.android` |
| Technical version, not a new release | `4.10.0` code 33 |
| Minimum / target SDK | 26 / 35 |
| Byte length | 4,571,810 |
| SHA-256 | `6eb6bd917a3e80c49da974c99ed85ca3639279b173dbcaa4a01c2aa7789ea165` |
| Signature and source | Unsigned; independent Android SDK inspection found the exact commit in compiled DEX |

Gradle dependency insight confirmed the original Media3 1.4.1 request for
Guava `33.0.0-android` now resolves `33.7.2-android` with
`androidRuntimeElements`. The old technical APK matches the public OSV
advisory [GHSA-xxph-c9ww-hj94 / CVE-2026-102554](https://osv.dev/vulnerability/GHSA-xxph-c9ww-hj94)
and should not be carried forward. The [scoped checker](../../tools/validation-runs/ANDROID-MAVEN-OSV.md)
independently validated a fresh OSV response for all **119 resolved public
Maven coordinates** in the rebuilt APK's graph, with zero matches and no
pagination. This is not a statement about reachability or security across
the product, platform, plugins or native code.

The same-source scoped CycloneDX 1.5 BOM passes the official schema. 114
resolved Maven components have a direct declaration in the cached POM, five
do not. Eight JNI members, 169,600 decoded bytes across four ABI labels,
each had one byte-for-byte matching member in the cached AAR comparison.
Neither license compliance nor the build provenance of all native code is
established by those checks.

The pre-signing inventory matched the exact Android receipt and bytes, but
is **BLOCKED** without Windows MSI/Corporate artifacts. Installed phone,
paired Core and playback or accessibility on a real device remain **NOT RUN**.
No signing, tags, Actions or official publication were performed.
