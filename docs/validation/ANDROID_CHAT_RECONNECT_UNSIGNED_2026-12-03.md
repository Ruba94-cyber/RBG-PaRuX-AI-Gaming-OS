# Android Chat reconnect: unsigned technical build (2026-12-03)

This is scoped development evidence, not a complete release candidate.

| Item | Evidence |
|---|---|
| Exact Android source stamp | `173298ad80132b45f7e397d981a172e5c7203579` |
| Technical bundle | `com.parux.android`, version 4.10.0, version code 33; minimum Android API 26, target 35 |
| Unsigned APK | 4,572,898 bytes; SHA-256 `cacdad1928831982686a4f9ab57796d6cb01d7559b0fd87ec318e82223ecd432` |
| Evidence | Clean exported source, offline cached JDK 17/Gradle 8.9/SDK build, R8 and assembly succeeded. ZIP integrity verified, source stamp found in the compiled DEX, and app metadata read from the APK. Signature verification rejects the unsigned APK; no key was supplied and no publishing command ran. |

Android Chat refresh belongs to its current connection. Reconnect no longer
lets the prior Core update Gaming/profile state or stop voice on the new
connection. An unconfirmed current connection is not described as a
confirmed Gaming session. The reconnect source and four new coroutine
fixtures passed the exact-source local JVM run: 125 tests in 27 suites, zero failures,
errors or skips. A fresh release lint check after
removing a direct StateFlow read in Compose passed with zero errors
and 23 warnings; none were suppressed by that change. App Toolkit/SDK
compatibility and retained lint/deprecation warnings still require ordinary
review. Two dependency JNI libraries could not be stripped and were
packaged as supplied. This is not native dependency or release-wide audit.

No install, pairing, physical phone, actual LAN or tunnel, or live speech
playback was used. No byte-identical repeat for this exact reconnect APK
is claimed. Do not apply the advisory-scan or reproducibility evidence for
the [older Jobs/Gallery APK](ANDROID_JOBS_UNSIGNED_2026-12-03.md) to this
artifact without matching inputs. See [current status](../DEVELOPMENT_STATUS.md).
