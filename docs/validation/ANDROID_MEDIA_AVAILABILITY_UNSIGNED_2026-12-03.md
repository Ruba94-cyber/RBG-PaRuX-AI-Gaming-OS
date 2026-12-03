# Android media availability: exact unsigned technical APK (2026-12-03)

This is one Android development artifact, not a release candidate.

| Item | Evidence |
|---|---|
| Exact source | `24d7c0150f07b79647e45958df4e353b1d4a2619` |
| Package | `com.parux.android`, 4.10.0, version code 33; minimum API 26, target API 35 |
| APK | 4,593,646 bytes; SHA-256 `6f12246d373a6741de1dc819ab1fb1ba26fceb2a1345ae6a72e12db8961bb709` |
| Managed checks | 154 Android JVM passes in 35 suites, with zero failed, errored or skipped cases; Release lint: 0 errors, 21 warnings, 2 informational notices. Matched Android source was tested in a separate clean export with checked overlay. |
| Artifact | Fresh exact source export, offline Release compile/Gradle/R8, ZIP/DEX source marker and package inspected. No signature is present. |
| Reproducibility | A second empty export of the same commit was compiled and assembled with the same cached toolchain, build cache disabled, and without sharing generated files between exports. Both independently inspected APKs are byte-identical (`cmp`, same SHA-256). Not a different-host result. |
| External gates | Physical device, installation, actual paired Windows, real LAN/tunnel, provider, playback codecs, sharing grants and MediaStore acceptance NOT RUN. |

A completed job can retain a PC file without making its bytes available to
a phone. This build uses the opt-in path-free Core view and distinguishes
desktop-only, unavailable and legacy-unknown rows. It does not add an
endpoint that reads PC files. Kotlin tests use an in-memory HTTP chain;
the companion Core scope has 72 Linux passes at `ba417dc4`. Earlier Gallery
builds that reset the viewer on normal polls are not current evidence.

## Scoped dependency and payload evidence

The exact Android export resolved 119 public Maven coordinates for
Release; the scoped CycloneDX BOM SHA-256 is
`325f1ef8a8f90815b0801186e18d487b344acc252abeb31340e02c70a8b5f6d3`.
A fresh [OSV batch API](https://google.github.io/osv.dev/post-v1-querybatch/)
request returned 119 complete positional results with no package-version
matches. Request SHA-256:
`e0d09f63dd2c9a10852811418e3132762362ebcc64c8c3ff56aa1e2410b337e0`.
Response SHA-256:
`dcd26bb197dc66166a5cbfc7a10833ff2e31ce6eddffc97485fb0ea4586d7f75`.
This is not source or dependency reachability analysis.

Cached Maven POMs contain 114 direct license declarations and five no
direct declaration. The license evidence SHA-256 is
`ce7a491be35c8a6d30dd94b93b153da4936858c1abea3162e9ce15cf0c793215`.
Eight native ZIP entries (two each on ARM64, ARMv7, x86 and x86-64;
169,600 bytes total) each match one cached AAR JNI entry byte-for-byte.
The comparison SHA-256 is
`c3d856e9c91d448584a9b7cafd1072b0fdad7c582607b91949db4767ac0bd349`.
This is scoped attribution, not distinct origin proof for the Android
packager, native execution, license clearance or a security sign-off.
No signing, tag or release publication was performed.
