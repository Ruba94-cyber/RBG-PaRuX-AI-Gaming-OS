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
