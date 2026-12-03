# Broad managed Linux regression diagnostic — 3 December 2026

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
