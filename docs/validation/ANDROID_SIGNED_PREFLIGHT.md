# Signed Android artifact preflight

Use this offline check on an APK that was already signed through a separately
authorized process. It neither needs nor reads a signing key. An unsigned
technical APK cannot pass this preflight or be installed for testing.

Run from repository root with Python 3 and trusted local Android SDK build-tools
and Java. Supply the signed APK digest, approved public signer certificate
digest, exact intended source commit and expected manifest identity from
independent release or test-signing records, not by accepting the candidate's
own claims. Digests use lowercase hexadecimal.

```powershell
python tools/validation-runs/inspect-signed-android-apk.py $apk `
  --expected-sha256 $signedApkSha256 --expected-signer-sha256 $approvedSignerSha256 `
  --source-commit $expectedCommit --package com.parux.android `
  --version-name $expectedVersion --version-code $expectedVersionCode `
  --min-sdk $expectedMinSdk --target-sdk $expectedTargetSdk `
  --expected-launchable-activity com.parux.android.MainActivity `
  --build-tools $trustedBuildTools --java $trustedJava
```

The check binds both SDK tools to the same local file snapshot and verifies the
signature and exact single signer, application ID, package version, and SDK
levels. With the optional launcher expectation from the approved source, it also
requires a single matching launcher activity in the SDK badging output. This
does not prove that Android will resolve or run it. It corroborates the
expected source marker in DEX, which is not an
independent rebuild or source attestation. It does not sign, publish, install,
run ADB, contact a device, or produce a device acceptance receipt.

Device acceptance remains **NOT RUN** after a successful preflight. Record
install/first launch, upgrade/uninstall, approved pairing and revocation tests,
and physical-only checks separately on authorized disposable devices. An APK
signed with a different test signer cannot prove upgrade from a release signed
with the maintainer's key.
