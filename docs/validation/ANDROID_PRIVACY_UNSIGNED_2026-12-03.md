# Android private data transfer policy: unsigned technical build (2026-12-03)

This is scoped development evidence, not an Android or multi-platform release
candidate.

| Item | Evidence |
|---|---|
| Exact Android source stamp | `202bfba4a8f980575946bb4cd0a01a3a7cfbb9a1` |
| Unsigned APK | 4,573,542 bytes; SHA-256 `b50e99d7b3dc8a145c72aed2247e02b99d1d79566275890e0232a2ae1b737002` |
| JVM checks | 127 PASS, zero failures, errors or skips across 28 suites |
| Release lint | Zero errors, 22 warnings; no suppressions added for this validation |
| Packaging | Clean exported source, offline Gradle/R8 assembly, ZIP integrity, compiled DEX source stamp and compiled manifest inspected; signature verification confirms unsigned input |

The app manifest disables legacy full backup and points modern Android to
separate explicit exclusion rules for cloud backup and device-to-device data
transfer. The rules exclude all declared credential-protected and
device-protected app file, database, preference and root domains plus the
app-specific external domain. The compiled manifest carries both opt-outs and
the data-extraction resource. The JVM fixtures inspect declared scope and policy
consistency; they do not exercise an OEM or system migration.

No physical Android, install, OS backup, device-to-device migration, live LAN,
tunnel, device credential or provider was used. No byte-identical rebuild or
fresh dependency advisory check is claimed for this exact artifact. No signing
or publishing took place.
