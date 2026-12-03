# Cached Android AAR native-library comparison

From the repository root:

```sh
python3 tools/validation-runs/compare-android-native-aar-cache.py <unsigned.apk> \
  --apk-evidence <unsigned-APK-evidence.json> \
  --source-commit <full-target-commit> \
  --runtime-graph <release-runtime-graph.json> \
  --gradle-module-cache <GRADLE_USER_HOME>/caches/modules-2/files-2.1
```

Provide the same stable local evidence used for the
[APK native-library inventory](ANDROID-NATIVE-LIBRARY-INVENTORY.md).
The comparison rechecks the exact APK SHA-256, length, and source receipt;
checks the declared graph source and resolved coordinates; then reads cached
AARs in those exact module directories. It hashes the AAR and its standard
`jni/<ABI>/*.so` entries without extracting or executing anything. No Gradle
resolution, install, rebuild, phone, or network is involved. Renamed published
artifact filenames and checksum bucket labels with omitted leading zeroes are
valid Gradle cache layouts, not evidence of a different coordinate.

`MATCHED ONE CACHED ENTRY` means one exact size and SHA-256 match within the
scanned sources, without requiring a filename match. `AMBIGUOUS` means duplicate
matching candidate payloads or duplicate packaged bytes; all matching candidates
remain visible. `NO IDENTICAL CACHED MATCH` means no matching bytes in this cache,
not that AGP omitted, stripped, or built the library. A partial cache, Gradle
transforms/stripping, nonstandard locations such as Prefab, and artifacts from
outside the supplied graph can prevent matches. An exit 0 means the comparison
ran, not that every entry matched. Exit 2 means blocked/invalid evidence.

The report includes APK, graph, receipt and candidate-set SHA-256 values;
candidate coordinates, artifact names and hashes; entry names; and scope
counts. It bounds directories, archive count/raw bytes, central directories,
JNI count/expanded bytes, and total report match links. This is a cached-byte comparison, not AGP merge
provenance, a full SBOM, license compliance, platform compatibility, or device
validation. Match direct cached POM declarations **separately** with
[`android-maven-license-evidence.py`](android-maven-license-evidence.py); POM
declarations do not grant legal clearance or authenticate the cached objects.
