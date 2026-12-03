# Android Chat Stop: unsigned technical APK (2026-12-03)

This is a technical Android artifact, not a release candidate or a device test.

| Item | Measured result |
|---|---|
| Exact source marker | `936efbc00644d05f9fc5cd3f8d4ac61b754a8dc5` |
| Package | `com.parux.android` 4.10.0, version code 33; min SDK 26, target SDK 35 |
| APK | 4,573,542 bytes; SHA-256 `6fa51f4de943805cd4eb1ef0d81b393adf538b2a47bd6ca67ff93f1ca849a721` |
| JVM test run | 135 PASS in 30 suites; zero failures, errors or skips |
| Release lint | 0 errors and 22 warnings; run after assembly checked unchanged APK bytes |
| Offline assembly | Separate successful `assembleRelease` and `lintRelease` on the exact Git export |
| Artifact inspection | ZIP, DEX source marker, SDK metadata and unsigned state checked. The SDK badging report declares `com.parux.android.MainActivity`. |

Explicit Stop keeps the interrupted or empty reply in the current session
only. It does not send a save request or use either interrupted message
to build future model context. Confirmed messages and the normal Done
path are unchanged. The shared reducer rejects a successor turn and a
changed conversation/privacy context. Managed JVM fixtures exercise the
display-only projection, so do not infer Android UI or real Core behavior.

An earlier combined assemble/lint attempt at 960 MiB failed due to Java
heap exhaustion. The retry used the same exact source export, one worker,
and 1536 MiB, with separate assemble/lint invocations. No package was
signed, installed, launched, published or paired. A separate, clean Git export of the same source emitted a byte-identical
APK with the same SHA-256 using the same cached toolchain and no Gradle
build cache. The first attempt in that second tree lost its Gradle daemon;
a new invocation resumed only its own local intermediates, not outputs
from the first tree. This is reproducibility within the available toolchain,
not an independent environment or device. The older [pairing APK](ANDROID_PAIRING_UNSIGNED_2026-12-03.md)
has a different source stamp, SHA-256 and separate advisory evidence.
