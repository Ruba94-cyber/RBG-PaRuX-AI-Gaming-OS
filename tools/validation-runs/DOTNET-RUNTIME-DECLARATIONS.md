# Offline .NET runtime declaration evidence

For a known PaRuX.Server build, preserve its independently recorded SHA-256
values, full source commit and expected runtime target. Point the tool at the
build output directory that contains both `PaRuX.Server.dll` and
`PaRuX.Server.deps.json`. The output directory is an input; no files are
created in it.

```sh
python3 -B tools/validation-runs/inventory-dotnet-runtime-declarations.py \
  --output-directory PATH_TO_KNOWN_BUILD_OUTPUT \
  --source-commit FULL_SOURCE_COMMIT \
  --runtime-target '.NETCoreApp,Version=v10.0' \
  --deps-sha256 EXPECTED_DEPS_SHA256 \
  --host-sha256 EXPECTED_DLL_SHA256 > local-dotnet-declarations.json
```

Use the exact target in the build receipt (include the RID if present).
The tool never substitutes another target. Exit 0 means both supplied file
digests match and a bounded declaration list was emitted; exit 2 means the
evidence is blocked or malformed. It neither executes the assembly nor
contacts a package feed. Keep this output local until reviewed: selected
NuGet IDs can reveal private dependencies.

The result lists NuGet declarations for the selected target. Asset tags count
declarations, not copied or loadable DLLs. This is not evidence of compiler
provenance, deployed Windows/Corporate payloads, licensing, vulnerability
status, native validation, or a full product SBOM.

## Verified Linux diagnostic

The exact clean managed Release build of
`f31163aff5dbe0c4dfe54fb5dbcdb675394f516c` has 36 NuGet declarations on
`.NETCoreApp,Version=v10.0`. Independent repeated tool runs were byte
identical; five focused cases and all 116 Python tooling tests passed.
No Windows packages or runtime were exercised.

| Evidence | SHA-256 |
|---|---|
| Managed host DLL | `c280b402ea9ea6f0dd66d2d995daf894ea65ff8df266da6a9fc066d27a2c0baa` |
| Generated dependency manifest | `8d88421e4f4188b630875548a4a3fb6eb5e47f15955399654bf08febc4e09df5` |
| Scoped declaration report | `bb3075853fe7f46c995271203c8a07def753317e85ba68c6ab18f3868a480ad2` |

## Optional offline NuGet license declarations

On a host supporting no-follow directory descriptor opens (verified on
Linux), point the tool at the exact declaration report and an allowed local
NuGet cache. The independently expected report hash is required.

```sh
python3 -B tools/validation-runs/inventory-nuget-license-declarations.py \
  --runtime-declaration-receipt LOCAL_DOTNET_DECLARATIONS_JSON \
  --receipt-sha256 EXPECTED_RECEIPT_SHA256 \
  --nuget-cache PATH_TO_APPROVED_LOCAL_NUGET_CACHE > local-nuget-licenses.json
```

This reads only bounded selected `.nuspec` metadata using no-follow
descriptor opens, with exact package coordinates and matched receipt identity.
It reports a declared expression or that a license file was declared; it
does not open that file or follow legacy URLs. Unsupported hosts, malformed
documents and mismatched receipts are refused rather than silently widened.
Package names and expressions remain local until reviewed for disclosure.

For the above 36 exact Linux runtime declarations, the local fixture found
**30 declared expressions, 5 license-file declarations, and 1 package
without a direct declaration**. Independent runs matched byte-for-byte:
report SHA-256 `474f516ab7d46d7f0c17fef994097a012d39d84efff5ff345198d1c26b1ee5da`.
All 126 Python tooling tests passed (7 dedicated cases). This does not resolve
license obligations, license-file contents, packaged payload retention,
native binaries or the Windows and Corporate distribution inventories.
