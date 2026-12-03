# Android unsigned technical build, 3 December 2026

The clean checkout at `299b993c697d1c94e3433701d0ba0d83ec41435f` ran the
cached/offline Gradle 8.9 and JDK 17 tasks `:app:testDebugUnitTest` and
`:app:assembleRelease` with no release signing inputs. Gradle completed both
tasks. The actual unit reports contain **113 passed, zero failed or skipped**
in 22 suites, including the new interrupted/failed stream and history tests.

| Artifact property | Observed value |
|---|---|
| Filename | `app-release-unsigned.apk` |
| Application ID | `com.parux.android` |
| Technical version | `4.10.0`, code 33 (not an official new release) |
| Android SDK levels | minimum 26, target 35 |
| Byte length | 4,542,610 |
| SHA-256 | `680bc5555b3af5f9fc1608d5fb38e1a02127b295170ef14c683828f9a0c20e8b` |
| Signature | Unsigned, independently inspected using Android SDK tooling |
| Embedded source | Exact source marker found in the APK's DEX |

The APK inspection, resolved `releaseRuntimeClasspath` and BOM all bind to
this source and artifact SHA-256. The scoped CycloneDX 1.5 document validated
against the official schema: **118** actual resolved Maven artifacts, with
**113** direct cached POM license declarations and **5** without one. This
does not establish DEX retention, inherited license obligations, bundled
native-library completeness, or compliance certification.

The offline pre-signing inventory rehashed the supplied APK and matched its
receipt. Its overall status remains **BLOCKED** because this exact candidate
set has no MSI or Corporate ZIP. Physical phone install, pairing, Core
restart, media recovery, and native accessibility are **NOT RUN**.
No signing, tag, GitHub Actions, or official publication was performed.

Build warnings observed: the pinned Android Gradle plugin reports that it was
validated up to compile SDK 34, while this build uses 35, and the toolchain
packaged two AndroidX native libraries without stripping their symbols. The
build completed, but this does not clear platform/device validation or a
separate package/software-supply-chain review.
