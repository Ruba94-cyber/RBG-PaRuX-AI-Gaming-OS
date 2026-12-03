# Linux managed Core test shards

This local harness inventories an already-built `PaRuX.Server.Tests` Release
.NET 10 assembly, then optionally runs deterministic whole-class shards.
It does not build, restore packages, call GitHub Actions, or look in actual
PaRuX data. Use a trusted checkout and an assembly produced by the same
recorded clean commit. Supply the artifact's SHA-256 from that build record;
matching bytes plus a clean source tree confirm the inputs are the ones
specified, not independent proof of how they were compiled. The script
requires the ordinary Release path under `tests/PaRuX.Server.Tests/bin/Release/net10.0`.

```bash
python3 tools/validation-runs/managed-linux-shards/run.py \
  --checkout /path/to/clean/parux \
  --dotnet /path/to/dotnet \
  --commit '<full commit from the actual build>' \
  --assembly-sha256 '<SHA-256 from the actual build>'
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
and **`PARUX_DATA_ROOT`**; it does not inherit API keys, proxy variables,
runtime-provider or native-validation opt-ins. Source and test assembly are
rechecked against the requested identities through the run. Use this tool
on an approved offline execution host: it is not a network or filesystem
sandbox for arbitrary test code and does not certify that unrelated
dependencies are safe. No OS policy, signing state, repository configuration,
or developer caches are changed by the script itself.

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

## Continue from a stable shard and combine batches

`--start-shard N` is a **1-based ordinal in the complete discovery plan**.
Using it does not omit the earlier cases from the inventory or renumber the
later shards. Pair it with `--max-shards K` to run at most K consecutive
shards, for example `--run --start-shard 1 --max-shards 10` and then
`--run --start-shard 11 --max-shards 10`. Keep exactly the same
`--rows-per-shard` setting, artifact hash, commit and canonical checkout
path. Read the prior batch result before choosing a continuation: a time
or evidence cap may have attempted fewer than K shards. Individual offset
batches cannot certify the entire suite.

To combine completed, disjoint plan batches, supply their **original run
directories** (not just their summaries), and omit `--run` and `--dotnet`:

```bash
python3 tools/validation-runs/managed-linux-shards/run.py \
  --checkout /path/to/clean/parux \
  --commit '<same full commit>' \
  --assembly-sha256 '<same compiled test assembly SHA-256>' \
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

Only batches emitted by this version with the full-plan selection support
merge; legacy runs and `--only-class` runs are intentionally not promoted
into global shards. Evidence is locally cross-checked, not cryptographically
signed. The tool cannot independently authenticate someone who constructs
an entire fabricated report and matching local metadata.
