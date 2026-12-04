# Linux managed Core test shards

This local harness inventories an already-built `PaRuX.Server.Tests` Release
.NET 10 assembly, then optionally runs deterministic whole-class shards.
It does not build, restore packages, call GitHub Actions, or look in actual
PaRuX data. Use a trusted checkout and an assembly produced by the same
recorded clean commit. Supply the test DLL and generated MVC test manifest
SHA-256 values from that build record. Matching bytes plus a clean source
tree confirm the specified inputs, not independent proof of compilation.
The script requires both `PaRuX.Server.Tests.dll` and
`MvcTestingAppManifest.json` under
`tests/PaRuX.Server.Tests/bin/Release/net10.0/`.

## Read-only offline prerequisite

```bash
python3 tools/validation-runs/managed-linux-shards/run.py --offline-preflight
```

This standalone flag needs no checkout, .NET binary, assembly hash, or PowerShell.
It reads bounded Linux kernel text for the interface table (`/proc/net/dev`),
IPv4/IPv6 routes, the IPv4 forwarding table, and loopback flags
(`/sys/class/net/lo/flags`). It does **not** create a socket, bind to loopback,
resolve a hostname, launch any process, or write an evidence file. It prints a
small JSON result: **`OBSERVED_LOOPBACK_ONLY`** (exit 0) means only an active
IPv4 loopback and no external route was observed; **`BLOCKED`** (exit 1) means
the host could not establish that prerequisite. A second interface, a default
route or gateway, missing/unreadable/over-budget data, and no known usable
loopback all fail closed. The exact Linux IPv6 rejected-default placeholder
on `lo` is not an active route and is not by itself a blocker.

Discovery and test execution are gated by this observation before tool launch,
including each shard; there is no bypass flag. **Evidence merging** does not
launch tests and is not gated by live network state. The observation cannot
guarantee that network state remains unchanged, that kernel interfaces are
honest in an untrusted mount setup, that a socket can actually bind, or that
other mechanisms cannot communicate. This is not a network sandbox, proof
against all egress, Windows acceptance, or authorization to retry a rejected
run. Only use execution modes in an independently approved, isolated host.

```bash
python3 tools/validation-runs/managed-linux-shards/run.py \
  --checkout /path/to/clean/parux \
  --dotnet /path/to/dotnet \
  --commit '<full commit from the actual build>' \
  --assembly-sha256 '<test DLL SHA-256 from the actual build>' \
  --mvc-manifest-sha256 '<generated MVC manifest SHA-256 from the actual build>'
```

Default is a **dry plan**. It runs `dotnet test --no-build --no-restore
--list-tests`, never the tests themselves. Add `--run` to execute the plan.
Use `--run --only-class PaRuX.Server.Tests.GameShortcutTests` for one exact
class while still comparing against full assembly discovery. A deliberately
selected subset or capped run stays **INCOMPLETE**, even if every selected
case passes; a run with missing/invalid evidence becomes **ABORT** and genuine
test failures become **FAIL**. A requested run exits nonzero unless it
accounts for all discovered rows without a failure or abort. A dry plan
returns 0 only on successful inventory. The process/test/evidence bounds can
be adjusted with `--rows-per-shard`, `--max-shards`, `--timeout`,
`--wall-time`, and `--evidence-mib`.

The summary, full display inventory, stdout, and raw TRX reports live under
the fresh private `/tmp/parux-managed-shards-…` directory printed by the tool.
Every phase uses its own `HOME`, `TMPDIR`, XDG directories, `DOTNET_CLI_HOME`,
and **`PARUX_DATA_ROOT`**. In v4, `HOME` is under `profiles/current-user`, so
its parent protects only the private profiles tree. Temporary, application-data
and XDG paths are outside that tree. The harness does not inherit API keys, proxy variables,
runtime-provider or native-validation opt-ins. Source and test assembly are
rechecked against the requested identities through the run. The generated
MVC manifest must name exactly the tracked Server, Contracts and Intelligence
source directories at canonical paths within the selected checkout. Copied
artifacts that still name another checkout are rejected even if the supplied
manifest hash matches. Build naturally in the selected clean checkout;
do not hand-edit the manifest to make a copied build pass. In addition to
validating the manifest, the runner sets ASP.NET Core's explicit, per-assembly
content-root settings from the verified checkout to prevent accidental
content-root fallback. Inherited overrides are not used.

Each isolated profile also explicitly disables .NET CLI and PowerShell
telemetry, [PowerShell update notifications](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_update_notifications),
and [VSTest's telemetry opt-in](https://github.com/microsoft/vstest/blob/main/src/vstest.console/TestPlatformHelpers/TestRequestManager.cs).
These settings are defense in depth, not proof of denied egress anywhere in
the process tree.

Use this tool on an approved isolated execution host: these checks protect
the MVC source-content binding, not a general filesystem or network sandbox
for arbitrary test code. They do not certify unrelated dependencies or
prevent test code from making its own explicit path choices. No OS policy,
signing state, repository configuration, or developer caches are changed
by the script itself.

Exact selected method filters are constructed only from strictly parsed
xUnit discovery names. TRX checks distinguish every displayed theory row,
including duplicate display text with distinct result IDs. Unexpected,
missing, expanded-but-not-discovered, wrong-assembly, or
unrecognized results prevent a full PASS rather than being silently dropped.
Explicit skipped rows and their reasons are preserved. Windows-native tests
marked skipped are **NOT RUN**, not passed or Windows-certified.

Portable verifier fixtures:

```bash
python3 tools/validation-runs/managed-linux-shards/test_run.py -v
```

See [.NET CLI with VSTest](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-test-vstest)
for the discovery, exact filter, and TRX command conventions.

## Optional trusted PowerShell 7

For a batch that requires PowerShell 7, add both options from the trusted
local tool record:

```text
--pwsh /absolute/canonical/path/to/pwsh --pwsh-sha256 <known-executable-sha256>
```

The executable must be a regular, executable, nonlinked file named `pwsh`.
Each phase exposes just that verified executable via a private PATH entry;
the executable's installation directory and caller's ambient PATH are not
added. The harness rechecks the executable bytes through the run and around
merge. This is an executable pin, not an independent audit or hash of the
PowerShell installation, its libraries, or additional modules.

The absolute executable path and SHA-256 become part of the discovery plan
and batch identity. Reuse the same two options for every continuation and
when merging those batches. Within v4, omit both options for the default
no-override profile. No-override and pinned batches, or batches
with different pinned paths/hashes, cannot be merged or promoted to each
other. The default allowlisted system PATH is unchanged.

## Continue from a stable shard and combine batches

`--start-shard N` is a **1-based ordinal in the complete discovery plan**.
Using it does not omit the earlier cases from the inventory or renumber the
later shards. Pair it with `--max-shards K` to run at most K consecutive
shards, for example `--run --start-shard 1 --max-shards 10` and then
`--run --start-shard 11 --max-shards 10`. Keep exactly the same
`--rows-per-shard` setting, both artifact hashes, commit, canonical checkout
path and optional PowerShell profile. Read the prior batch result before
choosing a continuation: a time or evidence cap may have attempted fewer
than K shards. Individual offset
batches cannot certify the entire suite.

To combine completed, disjoint plan batches, supply their **original run
directories** (not just their summaries), and omit `--run` and `--dotnet`:

```bash
python3 tools/validation-runs/managed-linux-shards/run.py \
  --checkout /path/to/clean/parux \
  --commit '<same full commit>' \
  --assembly-sha256 '<same compiled test assembly SHA-256>' \
  --mvc-manifest-sha256 '<same generated MVC manifest SHA-256>' \
  --rows-per-shard 120 \
  --merge-evidence /tmp/parux-managed-shards-first \
  --merge-evidence /tmp/parux-managed-shards-second
```

Merge does not execute tests. It independently parses each raw discovery log,
rebuilds the whole plan and expected rows for the batch's exact global
ordinals, then checks the raw shard console summary and TRX rows. The recorded
discovery, console and TRX hashes must agree with the supplied bytes.
Overlapping or repeated batch IDs/ordinals, mixed plans/builds/checkouts,
unexpected physical shard directories, or edited/missing evidence cannot
produce a successful merge. Original batch directories are not changed.
Nonexecuted ordinals remain missing; tests that really failed are retained
as FAIL, and invalid/missing shard proof or a runner abort remains ABORT.
A pass with explicit skips accounts for those selected rows, but the
combined suite remains INCOMPLETE and native validation remains NOT RUN.
If rerunning an overlapping batch, explicitly choose which complete batch
evidence to include; this tool never silently replaces an earlier result.

Only v4 batches emitted with the full-plan selection and
`isolated-profile-tree-v1` environment support merge. The profile and schema
are included in each plan digest. Keep existing v3 evidence as historical
evidence; do not edit its metadata or merge it with v4. Rerun the affected
plan under v4. Older assembly-only reports also did not verify source content
roots. `--only-class` runs are not promoted into global shards. Evidence is locally cross-checked, not cryptographically
signed. The tool cannot independently authenticate someone who constructs
an entire fabricated report and matching local metadata.

Official binding behavior: [ASP.NET Core 10.0.15 WebApplicationFactory source](https://github.com/dotnet/aspnetcore/blob/v10.0.15/src/Mvc/Mvc.Testing/src/WebApplicationFactory.cs).

## Scoped managed branch coverage (separate from the all-shard verdict)

The [checked-in VSTest filter](critical-managed.vstest-filter) selects the
current managed regression, existing archive-worker input/projection checks,
classic and Structured document readiness, bounded GPU diagnostic consumer
fixtures, and the portable install intent/review logic. Keep the Windows
Playnite folder-lock and explicit subprocess-restart fixtures in their separate
lanes.
The filter does not define the mandatory release set. It includes explicit
platform skips; neither an excluded native scenario nor a skip counts as pass.

Use a disposable, clean Linux checkout with .NET 10/Coverlet console 10.1.0
already installed and the opted-in native PDF benchmark unset. Compile
Release from that exact checkout, record its source revision and both
assembly hashes, and use distinct temporary HOME, TMPDIR, XDG and
PARUX_DATA_ROOT. Do not build or run another test process against the
instrumented binaries concurrently.

The following invocation uses an existing Release build and assumes
`work`, `repo`, `dotnet` and `coverlet` are absolute paths for the
private result directory, exact checkout and trusted tools. Initialize
the private profile before running, and export the shown arguments only:

```bash
assembly="$repo/tests/PaRuX.Server.Tests/bin/Release/net10.0/PaRuX.Server.Tests.dll"
filter="$repo/tools/validation-runs/managed-linux-shards/critical-managed.vstest-filter"
sut="$(dirname "$assembly")/PaRuX.Server.dll"
sha256sum "$assembly" "$sut" > "$work/before.sha256"
git -C "$repo" rev-parse HEAD > "$work/source"
cat > "$work/run-vstest" <<'SCRIPT'
#!/bin/bash
set -eu
exec "$DOTNET" vstest "$ASSEMBLY" --TestCaseFilter:"$(cat "$FILTER")" \
  --ResultsDirectory:"$EVIDENCE" --Logger:'trx;LogFileName=critical-managed.trx'
SCRIPT
chmod u+x "$work/run-vstest"
DOTNET="$dotnet" ASSEMBLY="$assembly" FILTER="$filter" EVIDENCE="$work" \
  "$coverlet" "$assembly" --target "$work/run-vstest" --format cobertura \
  --output "$work/critical-managed.xml" \
  --include '[PaRuX.Server]*KnowledgeIndex*' --include '[PaRuX.Server]*Archive*' \
  --include '[PaRuX.Server]*GameDownloadManager*' \
  --include '[PaRuX.Server]*PortableGameInstallService*' \
  --include '[PaRuX.Server]*PortableGameInstallIntentJournal*' \
  --include '[PaRuX.Server]*StreamingMcpToolLoop*'
sha256sum -c "$work/before.sha256"
python3 "$repo/tools/validation-runs/check-branch-coverage.py" \
  "$work/critical-managed.xml" --minimum 90
```

The threshold tool checks numeric coverage only. Adding the new durable
intent journal as a sixth type pattern widens the denominator; report the
older five-pattern baseline separately instead of comparing raw percentages
without scope. Inspect the matching TRX for failures, skips and missing results even when the check passes. Preserve
the source identity and both raw files for a failed diagnostic as well as for
a green run. This does not exercise an actual isolated archive worker, game
loader, clean Windows package, or physical hardware.
