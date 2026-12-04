# Broad managed Linux regression diagnostic — 3 December 2026

## First exact run: `fea026d5`

**Result: ABORT (incomplete), not a release candidate or a suite pass.**
The tested commit was `fea026d5a7a6e48bffa07deb3ebcec954fc3c892` in a clean
detached checkout, compiled Release with .NET SDK 10.0.302 on Linux.
Discovery and the planned shard inventory both contained 19,050 test rows
across 1,471 classes. All 177 shard ordinals were attempted in isolated
profiles, bounded at 95 seconds per shard. The compiler reported zero
errors and 599 warning emissions, not 599 distinct warnings.

| Outcome | Shards | Test rows |
|---|---:|---:|
| PASS | 120 | Included below |
| PASS with explicit skips | 32 | Included below |
| FAIL | 23 | Included below |
| ABORT, missing admissible complete result | 2 | 230 unaccounted |
| Admitted result rows | 175 | 18,820: 18,643 PASS, 65 FAIL, 112 explicit SKIP |
| Planned discovery rows | 177 | 19,050 |

Aborted shards 45 (120 rows) and 122 (110 rows) exceeded their time
bounds and are not counted as either passes or skips. This run used earlier
Compat and Ollama test fixtures. Later exact classes were grouped with
independent authenticated hosts and reran successfully in selected checks
(`3659c708`, `015a2e9`); they do not retroactively pass these shards.

Known red outcomes spanned both production issues and tests that expected
Windows-only behavior or used Windows filenames on Linux. For example, later
work corrected platform-native data-root identities, updated Playnite path
fixtures, and preserved native assertions as explicit skips while using real
inert child processes for portable identity and cleanup checks. The recorded
65 failures apply only to this revision; later scoped passes do not remove
them here. There is no native acceptance, Windows sandbox or DLL smoke,
live-provider, paired-phone or full candidate claim.

| Evidence | SHA-256 |
|---|---|
| Source-bound test assembly | `8151634746525522501f4ff1714f5570a475a57ee114046d91cae14e3c815802` |
| MVC manifest | `8b35d462ffbfac0ad8494e7d6b484b650eb20c768000d89549b4082973aa52fb` |
| Discovery | `3042d88b17b1a15ebe06fa87a1a6ec3b50c30ad6f59d3c63af59a1125b2a23bc` |
| Shard plan ID | `12492638fdd3f6f957288d042a9323c3246f9aa7fc72cfe5e86a7b2602018aac` |
| Final private runner summary | `aa18009b277fdb3094550ff7ea1747021ca37c214be7756f7cd33f7052f2afaf` |
| Private inventory | `c3a1f7a0ea145ddc1ba931c48ffa5c24587c40fd463113a10a81c905d7698a38` |

## Second exact run: `0ae54277`

**Result: FAIL.** The full discovered Linux inventory was accounted for,
but this is not a suite pass or a release acceptance result. The clean
detached source was `0ae5427723f72b8cb57c53bca43d213dc006019a`.
Managed Release build: 0 errors, 585 warning emissions. All 177 shard
ordinals ran in isolated profiles with a 180-second per-shard cap; no
shards aborted. Discovery found 19,100 rows across 1,476 classes.

| Outcome | Shards | Test rows |
|---|---:|---:|
| PASS | 128 | Included below |
| PASS with explicit skips | 46 | Included below |
| FAIL | 3 | Included below |
| ABORT | 0 | 0 unaccounted |
| Admitted result | 177 | 18,946 PASS, 11 FAIL, 143 explicit SKIP |
| Planned discovery rows | 177 | 19,100 |

| Failed shard | Rows failed | Observed cause on the tested revision |
|---|---:|---|
| 80 | 1 | Stale NVIDIA shared-runner inventory, corrected in later `50849432`; focused checks are separate |
| 151 | 1 | The existing wrapper fixture used Windows path syntax on Linux; a later test-only host separator correction is `b20002aa` |
| 174 | 9 | Windows sandbox policy tests hit missing Windows junction/ACL APIs and Windows-specific path/interop expectations; this report retains all nine failures. No native sandbox acceptance |

| Evidence | SHA-256 |
|---|---|
| Source-bound test assembly | `4561eb288bf1b019b44c157903e3a287fb17f1cc71ec3e76aee8b116b3242704` |
| MVC manifest | `edf93b9d6961b45584ffee2c8d937a6923651a1a0cceb69094dbc55f2897f03a` |
| Discovery | `e3dcf8aa5a108350913be5eeac85be3aaaf6a36b37c748324916498b5c4a8e3c` |
| Shard plan ID | `b51131dfc15d4d116147043bbaa2138c72a661a989ab8ffb5061ae295b7dde1f` |
| Final private runner summary | `2dfa5f45270a780c3d80ed0e9118fbf69e5b24996677ac0b29dbf15833d04ecb` |

This diagnostic includes managed and fixture results only. Native packages,
actual Windows sandbox, real games/hardware, connected providers and Android
device acceptance are not certified. Rerun the full plan on a newer immutable
revision after reviewing the remaining failed fixture group. Do not merge its
results into this earlier report.

## Third exact run: `6fdf4592`, completed 4 December

**Result: FAIL.** All 19,172 discovered rows were accounted for on clean
source `6fdf4592750420cc4b3cab1019c3423b1082e98c`. Managed Release build:
0 errors, 582 warning emissions. All 178 shards ran in isolated profiles
with a 180-second per-shard cap and no aborts, spanning 1,482 classes.

| Outcome | Shards | Test rows |
|---|---:|---:|
| PASS | 129 | Included below |
| PASS with explicit skips | 48 | Included below |
| FAIL | 1 | Included below |
| ABORT | 0 | 0 unaccounted |
| Admitted result | 178 | 19,016 PASS, 1 FAIL, 155 explicit SKIP |

The sole failure is shard 153: retained source assertion for the original
incremental repository call. Later `85a95106` changes the assertion to
require the verified incremental batch and hash argument, without removing
the old intentional full-rebuild path. It passed on the later combined
focused run and in the exact `9ad65891` critical instrumented selection.
Those later results do not change this exact diagnostic, and 155 skipped
cases do not count as passes or native acceptance.

| Evidence | SHA-256 |
|---|---|
| Source-bound test assembly | `4b3735e53bf99fb697f7a422999090ca3459c20748f7c1ac85d247736470138e` |
| MVC manifest | `b1c4a0de446f0d6d6a2b76f97d3bd494fae719bb1352aa11f90e3c0d14c926fa` |
| Discovery | `3febcce1e741cea62829ced6bc33f155823f961ddc34958fe38a6e8752eac087` |
| Shard plan ID | `1d27d9b9a64a0740a5e3f700822be7fcda2f0559ea417efc2ad0983d681fba21` |
| Failed shard 153 TRX | `a6c43a6d2c33063f2f524597edbd5ec59dbbf2bba426bb6fe0bfdfb8e1f02375` |
| Final private runner summary | `46ed312c22b469c062e5b3c95fd0eafe3330e13302ead6fea0bf703bd30810ec` |

## Fourth exact run: `9ccb5253` (4 December)

**All discovered rows accounted for, no failed managed tests, explicit skips
remain.** The runner returns **INCOMPLETE**, not a complete mandatory test
pass. Exact source `9ccb52532c853718f8dba2b0aabafe3cd2190495`,
clean detached Release checkout, Linux and .NET SDK 10.0.302.
The build completed with zero errors and 515 warning emissions. The checked
in plan discovered 19,253 rows from 1,485 test classes and 12,026 methods
and completed all 180 test shards with separate profiles.

| Outcome | Count |
|---|---:|
| PASS rows | 19,094 |
| FAIL rows | 0 |
| Explicit SKIP rows | 159 |
| Unaccounted / unexpected rows | 0 / 0 |
| Shards without skips / with explicit skips | 130 / 50 |

Among the skipped cases were Windows process/connection ownership,
PowerShell child lifecycle, DPAPI, and shell-link COM. No native Windows,
Corporate package, external-provider, graphics/controller, or physical
Android certification is implied. This receipt is for the exact source
above, not newer indexing, media or download commits. The previous exact
failed and aborted runs remain historical. The independent seven-pattern
[branch coverage diagnostic](BRANCH_COVERAGE_BASELINE_2026-12-02.md) was
run on isolated matching binaries; its 90% gate remains failed.

| Inputs and evidence | SHA-256 |
|---|---|
| Test assembly (verified unchanged after run) | `cc275a0701d915e962339a05577b3152c33343cb2715cde60c99e0dc3e9a3926` |
| Core assembly (verified unchanged after run) | `e6833801781127d5003478653f07471896908368f2f42526c2cf3b45b8af9c84` |
| MVC manifest | `88b40f9af452465ddb688dc783c710ecea7fe64cadc8e504be42885d8aa31261` |
| Discovery | `00de6b5ca926dfcb2917d3c695609d3fe888567e6cf28f61dd06bc63d128d5a1` |
| Shard plan ID | `d91f84f289693cd1455216a12254d0d608f5797cdb07d3a70e4c32631471175e` |
| Final runner summary | `0f957305fdce0155fe1928bba67a903e0ca19133005a3325a1b245416a5e10c1` |

## Subsequent exact build and interrupted coverage attempt: `0f3ab808`

A separate clean managed Release build at
`0f3ab808cebe9006ffb96a44cad3410b654553f5` completed with zero errors
and 512 warning emissions. The follow-on coverage session was stopped by
execution safety due to an unexpected blocked request to a Microsoft endpoint.
The sending component and proposed payload were not independently established.
No complete coverage or broad results exist for that revision; it does not
supersede the earlier published counters. Do not rerun with unrestricted egress.

The isolated test profiles now explicitly opt out of PowerShell update probes
and CLI telemetry (`6eb98fc5`), verified by 28 Python fixture cases only.
The environment flags are not a network isolation guarantee. A kernel
network-namespace check for a separate pure SQLite/attribute assertion slice
had no external interfaces or routes, but regular VSTest loopback transport
could not be established there. Only named in-process assertions were run;
there is no new VSTest or coverage claim.

Older aggregate counters are raw results for their revisions. In particular,
the old semantic index 50k, three scale cases and pinned real corpus cases
returned early by default. Their benchmark bodies did not execute just because
the earlier framework had reported PASS. `e20c1903` preserves the five
cases as individually and explicitly skippable until opted in.

An independent read of the retained `9ccb5253` TRX shards found **14
specific PASS rows whose guarded exercises did not run**: the five previous
semantic opt-ins, the separate 5,000-file profile, and eight Windows-only
listener, DXGI, runtime path, and DPAPI cases. This is a confirmed subset,
not an estimate of all such cases. The historical raw TRX totals are
unchanged; these rows cannot count as executed performance or Windows
checks. `965a2992` converts all fourteen identified rows to explicit
skippable declarations without removing their test bodies. A separate
offline metadata check confirmed their fourteen skip reasons. It did not
execute any of those native or benchmark bodies.

Five further historical PASS rows had unexecuted real-fixture bodies:
live tokenizer, three multilingual model cases, and native OCR. The old
shards did not configure a live tokenizer/provided model fixture and ran
on Linux. `f3cc838d` now declares these unavailable cases as skipped by
default. The later network-isolated metadata proof found **19 explicit
skip declarations** across the documented native, benchmark and provider
cases; it did not activate any of them.

The current runner (`4cd8ffb6`) now requires a positive loopback-only
preflight observation before discovery or run. Its 33 pure tooling fixtures
passed, and the actual standalone preflight returned BLOCKED on the cloud
namespace without launching any test process. This is a conservative prerequisite,
not a replacement for enforced egress controls. It does not authorize rerunning
the interrupted coverage attempt.
