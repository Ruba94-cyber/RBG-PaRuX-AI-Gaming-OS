# Android Jobs submission ownership: unsigned technical APK

This is an Android development artifact, not a complete release candidate.

| Item | Measured result |
|---|---|
| Exact Git source and DEX marker | `5d625f4b0b21fff2627d0078e855ed5e746ffaff` |
| APK | 4,573,542 bytes, SHA-256 `df9d3c640628a57d5b55854ce320374249e5bcfe18d44e62db8424e8153d1123` |
| Identity | `com.parux.android` 4.10.0 / version code 33; min API 26, target API 35 |
| Managed JVM | 141 PASS in 31 suites, zero failures/errors/skips; six cases exercise the new attempt fence |
| Offline release assembly | Success on the exact Git export with separate compilation and assembly invocations |
| Release lint | Zero errors, 23 warnings. The one new warning is an unused prior submission message, not a packaging failure. Lint did not change the APK bytes. |
| Artifact scope | SDK badging, APK integrity, exact DEX marker and absent signature verified; no physical install, pairing, provider or signing |

The UI accepts a submission response only for the matching Core instance,
observed routing context and active attempt. A late response does not
close or replace a newer draft. If a still-owned request has an
unconfirmed result, the UI tells the user to check the queue before
trying again, since a lost response does not prove rejection. The existing
same-pair transport policy is unchanged; no new resubmission is scheduled.

The earlier [Stop APK](ANDROID_STOP_UNSIGNED_2026-12-03.md) was independently
rebuilt byte-identically. That evidence does not make this new hash
reproducible, nor does it establish native or signed acceptance.
