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

## Exact source dependency evidence

The separately resolved `releaseRuntimeClasspath` uses the same Android
source stamp and is linked to the packaged APK identity in a scoped
CycloneDX 1.5 BOM. It includes 119 Maven artifact coordinates, with 114
direct license declarations found in cached POMs and five lacking a direct
declaration. Inherited licensing, native payload coverage and legal
clearance remain separate. The BOM SHA-256 is
`db97d87e53e08479f43fa74abc8fe8339b000d469b3c0ae066d85b9ccbee2f0b`.

The [OSV batch API](https://google.github.io/osv.dev/post-v1-querybatch/) returned
119 complete positional results with no matching advisories for this batch.
The exact request SHA-256 is
`e0d09f63dd2c9a10852811418e3132762362ebcc64c8c3ff56aa1e2410b337e0`;
the response SHA-256 is
`dcd26bb197dc66166a5cbfc7a10833ff2e31ce6eddffc97485fb0ea4586d7f75`.
This is not reachability, native code, OS, plugin or product security sign-off.

No physical Android, install, Windows pair, real LAN/tunnel, migration or
native device/provider was used. The first repeat stopped during R8 after an
unexpected Gradle daemon exit. A later clean export built with the same
cached compiler/SDK and a bounded Gradle JVM produced a byte-for-byte match
with the same SHA-256. This verifies reproducibility within this toolchain,
not on a different build host. The older [privacy-only APK](ANDROID_PRIVACY_UNSIGNED_2026-12-03.md)
has a different source and digest. No signing, tag or publication was performed.
