# Scoped Android Maven advisory check

Build the unsigned technical APK, inspect its exact source marker, and export
the same-source resolved Release runtime graph. Pass the resulting scoped
CycloneDX 1.5 file from `build-android-runtime-sbom.py` to the following
commands. Use a new evidence directory after each build. The first and third
commands are offline; the middle command makes a read-only advisory request
to [OSV](https://google.github.io/osv.dev/post-v1-querybatch/) containing only
Maven group, artifact and version. Inspect the generated request and submit
only public coordinates, not private package names, the BOM or the APK.

```sh
python3 tools/validation-runs/check-android-maven-osv.py runtime-scoped.cdx.json > osv-query.json
curl --fail --silent --show-error --max-time 60 --max-filesize 8388608 \
  -H 'Content-Type: application/json' --data-binary @osv-query.json \
  https://api.osv.dev/v1/querybatch > osv-response.json
python3 tools/validation-runs/check-android-maven-osv.py runtime-scoped.cdx.json \
  --submitted-query osv-query.json --response osv-response.json > osv-review.json
```

Stop on HTTP error. Preserve the actual submitted request and response from the
same invocation: OSV batch results are positional and do not echo each
coordinate. The offline report does not authenticate a response file or
establish its age. It verifies the ordered request against the BOM, rejects
incomplete or paginated responses, and hashes all three retained files.
Exit 1 is a package-version advisory match requiring triage; malformed or
incomplete evidence exits 2. Exit 0 from report mode means no matches reported
for this batch, not that the artifact has no vulnerabilities. It does not
test advisory reachability, bundled native payloads, Android platform security,
Gradle plugins or the Windows/Corporate distributions.
