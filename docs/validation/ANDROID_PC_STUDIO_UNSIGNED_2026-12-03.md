# Android PC Studio unsigned technical checkpoint, 3 December 2026

The clean public checkout `7f95be5f4c82f298a5e474bca45f49f28315b0a4`
completed offline Gradle 8.9 / JDK 17 `:app:testDebugUnitTest :app:assembleRelease`
with an exact source marker and no signing credentials. The XML reports show
**117 passed, zero failed, errors or skipped** in 24 suites. The Release
assembler ran R8 and release lint. PC Studio read responses are now fenced
to their exact live transport, request and selected Project. The new tests
exercise the read-ownership policy with delayed results, not a real device.

| Artifact property | Observed value |
|---|---|
| Application ID | `com.parux.android` |
| Technical version, not a new release | `4.10.0` code 33 |
| Minimum / target SDK | 26 / 35 |
| Byte length | 4,571,810 |
| SHA-256 | `0b2065c32330a71b1f719852a06964c25d629643aebe7ed115e304c1b8f8003b` |
| Signature and source | Unsigned; independent Android SDK inspection found the exact commit in compiled DEX |

The supplied APK receipt and bytes matched the local pre-signing inventory.
In the same clean source the resolved release graph contains **118 Maven
components**. The scoped CycloneDX 1.5 BOM validated against the official
schema; direct cached POM declarations cover 113 components, and five
have none. A second check hashes eight JNI members (169,600 decoded bytes)
and each matches one cached AAR member among 92 AARs. This is neither full
license compliance nor administered provenance, and says nothing about
native execution. The Android Gradle plugin emits its existing warning
that compile SDK 35 is beyond the version it was tested for.

The inventory status is **BLOCKED**, because Windows MSI and Corporate ZIP
were not built in this environment. MSI clean, MSI upgrade, Corporate package,
installed phone operation, paired Core, TalkBack and real background
supervision are **NOT RUN**. No signing, tag, Actions or publication was used.


## Dependency advisory disposition

**Do not use this snapshot as a candidate.** A public-coordinate [OSV batch
query](https://google.github.io/osv.dev/post-v1-querybatch/) returned 118
responses for the 118 resolved release-runtime components, with no pagination.
It returned one advisory, [GHSA-xxph-c9ww-hj94 / CVE-2026-102554](https://osv.dev/vulnerability/GHSA-xxph-c9ww-hj94),
for `com.google.guava:guava:33.0.0-android`. OSV lists
`33.7.2-android` as the fixed Android version. This package match is not a
reachability finding or a complete Android security audit. Main pins the fixed
version in `2e991cc7`. Do not substitute this older APK for a rebuilt,
inspected and rescanned artifact on the mitigated graph.
