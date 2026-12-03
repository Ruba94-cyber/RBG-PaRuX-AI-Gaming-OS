# Android Tools unsigned technical checkpoint, 3 December 2026

A clean checkout of `da6c7d338836f1527bd06a1c599045647dac0f16` completed
offline Gradle 8.9 / JDK 17 `:app:testDebugUnitTest :app:assembleRelease`
without signing inputs. **115 passed, zero failed, errors or skipped** across
23 suites. The Tools UI adds English and Italian action labels, section
headings, empty/loading status, and local file feedback; server-returned content
and protocol IDs are unchanged. No TalkBack session or paired Core was run.

| Artifact property | Observed value |
|---|---|
| Application ID | `com.parux.android` |
| Technical app version, not a new official release | `4.10.0`, code 33 |
| Minimum and target SDK | 26 and 35 |
| Bytes | 4,571,810 |
| SHA-256 | `f7e5b5612cdccb5aeaec8db1dcbc51f5daa9c40d2a054975ddd4e467f315816b` |
| Signature | Unsigned; independently inspected with Android SDK tooling |
| Embedded source | Full exact source marker observed in the compiled DEX |

A development-marker APK produced first was explicitly rejected by the receipt
inspector. The verified rerun supplied `PARUX_SOURCE_COMMIT` from the clean Git
HEAD. It did not substitute the rejected bytes for an exact-source receipt.

The exact bound Android runtime graph has 118 resolved Maven components and
its scoped BOM validated against the official CycloneDX 1.5 schema. Cache
metadata lists 113 direct Maven POM license declarations and five absent.
All eight APK JNI members (four ABI labels, 169,600 decoded bytes) match one
cached AAR entry each within 92 scanned AARs: four within AndroidX Graphics
Path 1.0.1 and four within Camera Core 1.3.4. These matches do not establish
AGP build provenance, code actually retained in DEX, license clearance or
native compatibility.

The exact APK matched its supplied receipt in the
[pre-signing inventory](../../tools/validation-runs/PRE-SIGNING-INVENTORY.md).
The inventory remains **BLOCKED**: there is no matching MSI or Corporate ZIP.
Separate MSI clean, MSI upgrade and Corporate package reports are **NOT RUN**.
No phone, live Tools integration, native Windows, signing, tag or release
publication was part of this checkpoint. The pinned Android Gradle plugin warns
that it was tested through SDK 34 while this project compiles against SDK 35;
no hardware or platform-support claim is inferred.
