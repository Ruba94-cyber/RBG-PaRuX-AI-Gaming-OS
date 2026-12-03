# Android pairing: unsigned technical APK (2026-12-03)

This is Android development evidence, not a complete release candidate.

| Item | Evidence |
|---|---|
| Exact source stamp | `1a2bec718e81979e1fbe295960896a72ee2e0118` |
| Identity | `com.parux.android` 4.10.0 / version code 33, minimum API 26 and target API 35 |
| Unsigned APK | 4,573,542 bytes; SHA-256 `20482f5b1a6bd3df7c02505ba7587c23acdea720decce4dacaf00a1dcf58a959` |
| JVM and lint | 133 PASS across 30 suites, zero failures/errors/skips. Release lint: zero errors, 22 warnings. An offline clean base tree plus the seven checked files matches the Android source of the commit; artifact assembly used a separate exact export of the commit. |
| Packaged checks | Offline Gradle/R8 release assembly completed. ZIP integrity, APK metadata, DEX source stamp, and compiled backup/migration opt-outs were checked. No signature is present. |

LAN pairing retains the exact certificate fingerprint confirmed in the QR
flow. A tunnel-address refresh can replace the address only while the same
client and saved pairing still own the result. The added tests use
synthetic credential data and exercise the ownership and fingerprint
selection logic. They do not validate live TLS or Keystore behavior.

No physical Android, install, Windows pair, real LAN/tunnel, migration or
native device/provider was used. No claim is made about a second byte-identical
build or a new dependency advisory check for this artifact. The older
[privacy-only APK](ANDROID_PRIVACY_UNSIGNED_2026-12-03.md) has a different
source and digest. No signing, tag or publication was performed.
