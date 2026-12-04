# Exact unsigned Android chat checkpoint, 4 December

**Technical Android artifact only. Not a release candidate.**
Source `05da06c124c464c7b28f26071d945e1490fffc60` was built in an exact
clean detached checkout, offline with the pinned local Gradle 8.9, JDK 17
and Android SDK/build-tools 35.0.0. The exact artifact contains the expected
source marker. PaRuX did not sign, install, publish or pair it.

| Check | Exact result |
|---|---|
| Package identity | `com.parux.android`, version 4.10.0 / version code 33; min API 26, target API 35 |
| Gradle Release JVM | 171 PASS / 0 FAIL / 0 SKIP in 38 test XML suites |
| Release lint | 0 errors, 19 warnings, 2 informational findings |
| APK | 4,644,433 bytes, unsigned; SHA-256 `64b518e41555e5ebdba4b9279bfee3d97891acb316740a56a0eca9230e3b045e` |
| Packaged native alignment | 12/12 ELF and stored ZIP entries pass static 16 KiB checks; SDK `zipalign -c -P 16 -v 4` also passes |
| Device / Core / voice | NOT RUN on a paired physical Android device; no live provider or signing |

The combined packaging/lint attempt and the first separate optimization
attempt both stopped at R8 when the Gradle daemon exited. The independent
test result was retained. Release minification succeeded on a separate
bounded single-CPU serial-GC run; assemble and lint then succeeded in
their own stages. No optimization, lint or required validation was
disabled. This is a build result, not proof of the cause of the earlier
interruption or byte-for-byte reproducibility for this revision.

| Evidence | SHA-256 |
|---|---|
| JVM build log | `0f5f7a4a90dbedbb3cddd16e3ec29c2606e76bcd94232b87284c0b2409a7f629` |
| Completed R8 log | `a8849b9c483308ebe8734e2f243138dcd23a55ed4528568e8260ad76e65b9574` |
| Assemble log | `25de2499ff126a8325b19c7d70050128bbdf287b26b4d7c56afb5b9038a407d8` |
| Lint log | `47dccf2ee30999e3343f0dca8170031dc0f45f2aee5a9647c68e48b396949d6e` |
| Unsigned APK inspection | `3ba722c7c0cf84282f396e08593cb8e3655403f9cdc18eb5c9ae0102af5b02cf` |
| Static native report | `a45549f4a328791bb4d4e2e19843e15551bd0c46ddfb73983832710af371507a` |
| Full SDK zipalign log | `8ce7a11cb751479f32560d692e04ad11b58edee2d7ecbfeb2c4c6d684b274b4b` |

The earlier `2daee1a2` advisory report and the `5d6915bb` independent
byte-identical build pair remain evidence for those exact artifacts only.

## Exact APK-bound offline dependency declarations

The same exact checkout exported its offline Release runtime graph and scoped
CycloneDX 1.5 receipt, tied to the APK hash above: **121 resolved Maven
coordinates**. This set matches the previously measured `2daee1a2`
coordinate set, but its distinct APK hash is retained. The cached POM checks
reported **116 direct declarations and 5 without a direct declaration**.
No new online advisory check, inferred DEX retention, legal conclusions, or
complete Windows/Corporate SBOM are claimed.

| Evidence | SHA-256 |
|---|---|
| Resolved runtime graph | `5ff61830b29d7a14a34cf660769e2a3f3a3e5d452cd09b3366385a21648ff003` |
| Scoped CycloneDX receipt | `2db1153af378a23b719db46223d3cc0ba16d62f843e88680a8255c31456bf5d9` |
| Cached direct POM declarations | `b77f0a016d7294cf953882baa0c7709e14d9494b5ebce0331f5ae5a70d50a71d` |

### Exact graph online advisory refresh

The [scoped 4 December security receipt](../SECURITY_REVIEW.md#current-scoped-dependency-evidence-4-december-2026)
covers the same exact 121-coordinate resolved Maven graph described above.
OSV returned a complete response with no reported package/version matches.
This was not an installation, native binary audit, reachability analysis,
or a security decision for any final signed package.
