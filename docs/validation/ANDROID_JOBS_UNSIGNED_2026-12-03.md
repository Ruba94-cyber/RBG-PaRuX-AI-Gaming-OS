# Android Jobs and Gallery unsigned technical checkpoint

The clean official source `2631cd7d3f2844e2cdcb92224327809c2c4c2c32` ran
offline `:app:testDebugUnitTest :app:assembleRelease`, including release
lint and R8. The actual JUnit XML files report **121 passed, zero failures,
errors or skips** in 26 suites. Intentional tests reproduce acceptance of a
late poll or a stale media request without the guard. The current app binds
rows, notifications, asset routes and action delivery to the exact Core
connection that supplied them; Jobs and Gallery have separate polling leases.
The portable tests do not validate actual Android MediaStore, FileProvider,
playback, device reconnect, pairing or background behavior.

| Artifact property | Observed value |
|---|---|
| Application ID | `com.parux.android` |
| Technical version, not a new release | `4.10.0` code 33 |
| Minimum/target SDK | 26/35 |
| Size | 4,572,278 bytes |
| SHA-256 | `1be5a0585b38f59f753e240477685f9868e45713849615af08853d447093a315` |
| Signature and source | Unsigned; Android SDK inspection found the exact public commit in compiled DEX |

An independent assembly from a fresh source archive of the same commit
repeated the unsigned release build offline with the same SDK, JDK 17.0.13+11,
Gradle 8.9 and cached dependencies, with Gradle's build cache disabled. It
executed 47 release tasks, including lint and R8. Direct byte comparison
matched both 4,572,278-byte APKs exactly (same SHA-256 without normalization).
The second assembly did not re-run JVM tests. This verifies one repeat under
the same toolchain and inputs, not signed bytes or changes of host/toolchain.

The exact release runtime graph still selects Guava `33.7.2-android`.
An independent [scoped OSV check](../../tools/validation-runs/ANDROID-MAVEN-OSV.md)
validated 119 complete Maven results without matches. The exact CycloneDX 1.5
scope passes the official schema; cached POMs supply 114 direct declarations
and five have none. Eight packaged JNI paths (169,600 decoded bytes) each
matched one cached AAR member. None of these claims establishes vulnerability
reachability, complete provenance, license clearance or native security.

The pre-signing receipt matched the Android file and SHA. The overall
inventory is **BLOCKED** on the Windows MSI and Corporate ZIP. The phone,
paired Core and operating-system integrations remain **NOT RUN**. Nothing
was signed, tagged or published.
