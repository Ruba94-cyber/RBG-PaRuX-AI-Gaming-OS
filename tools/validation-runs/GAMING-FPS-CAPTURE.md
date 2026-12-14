# Opt-in PresentMon capture on Windows

Use PowerShell 7 on an authorized Windows machine. Start the game yourself,
choose its PID, and use an already trusted local PresentMon executable with
its independently known SHA-256. Create the destination folder first. The
script never finds or downloads a tool, starts a game, attempts elevation, or
stops another trace session.

```powershell
pwsh -NoProfile -File tools/validation-runs/capture-gaming-fps.ps1 `
  -AllowCapture -GameProcessId <game-pid> -PresentMonExe <local-exe-path> `
  -ExpectedPresentMonSha256 <known-digest> -OutputDirectory <local-directory> -DurationSeconds 45
```

Input and output paths must be absolute and nonlinked, on ready local fixed,
removable or RAM drives. Mapped network drives are refused. Run for 30–180 seconds
using one already-running PID. The tool uses the
[PresentMon console capture flags](https://github.com/GameTechDev/PresentMon/blob/main/README-ConsoleApplication.md)
for a unique trace session, v1 metrics, application presents (including those
not displayed), and no input tracking. It checks its own process budget and
attempts to stop only its own PresentMon process if the operation fails.
A failed run can leave a private partial capture and has no successful receipt.

A successful run writes `capture.csv` and a small `receipt.json` in a newly
created `presentmon-<id>` directory. The report contains the tool hash,
capture path relative to the receipt, exact size and SHA-256, selected PID,
and requested duration. It does not include the executable's path, host/device
identity, or trace console output. Keep raw evidence private: the CSV can
still contain a process name and run-specific telemetry.

`CAPTURED`/exit 0 means one bounded receipt was produced, not a performance
pass. `BLOCKED`/exit 2 means no successful capture receipt. Obtain at least
five real matched baseline/PaRuX pairs using the same controlled gameplay
scenario, then pass their declared conditions and exact file hashes to
[`evaluate-gaming-fps.py`](evaluate-gaming-fps.py). The capture helper does not
measure displayed frames or attest the driver, settings, source, thermal
conditions, device, or the benchmark target.

### Match each run to its capture receipt

For a candidate comparison, retain each original `presentmon-<id>` folder
with both `capture.csv` and `receipt.json`. Use the version 2 evaluator manifest:
set `"version": 2`, add `"presentmon_sha256"` with the independently trusted
tool digest and `"duration_seconds"` with the common requested capture length.
Point every pair entry to its original relative `presentmon-<id>/capture.csv`,
as well as supplying the CSV SHA-256 and the capture context. The evaluator
checks the adjacent receipt against the CSV bytes, observed target PID, tool
digest and requested duration; it prints each matched receipt hash.
The selected swap chain's measured span must also be within ±5% of the
requested window for every receipt-bound capture, even when both members
of a pair have similar but incorrect spans. For receipt consistency, a
30-second request allows 28.5–31.5 measured seconds to accommodate the
frame-window edges. That does not waive the physical acceptance minimum:
the [matched-captures procedure](../../docs/validation/GAMING_FPS_MATCHED_CAPTURES.md)
uses `--physical-acceptance` to require the version-3 receipt-bound ledger,
both expected candidate identifiers, and at least 30 measured seconds from
every selected chain. Passing needs at least five qualifying pairs and no
uncaptured declared attempts. Use the default 45-second request to leave headroom.
The separate 5% paired-span check still applies. These checks do not prove
that the selected frames cover the same gameplay or that the machine
configuration matches the experiment declaration.
Version 1 without receipts remains diagnostic and reports `NOT SUPPLIED`.
A receipt match does not prove which hardware, game build or PaRuX session
actually produced the files.

### Account for every declared attempt

Use manifest version 3 for a campaign that records attempt order and misses.
Keep the version 2 fields and add `"attempts"` in the order attempted:

```json
[
  {"id": "run-01", "first": "baseline", "outcome": "captured"},
  {"id": "run-02", "first": "parux", "outcome": "not-captured"}
]
```

Alternate the first condition even when a capture fails. Put only complete
pairs in `"pairs"`, in the same order and with the exact captured IDs. A
measured pair exceeding or equaling the 2% limit still fails. Otherwise
fewer than five measured pairs or any declared uncaptured pair yields
`INCOMPLETE` (exit 2), with missing IDs separate from measured results.
Versions 1 and 2 remain usable without an attempt ledger. The evaluator
cannot detect omitted attempts or verify the actual order.

### Compare a reviewed release candidate

Obtain the candidate's full commit and artifact SHA-256 independently from
the reviewed package/inventory, not from the capture manifest. Supply both
to the offline evaluator:

```powershell
python tools/validation-runs/evaluate-gaming-fps.py evidence/manifest.json `
  --expected-source-commit <full-commit> --expected-artifact-sha256 <sha256>
```

A different manifest declaration returns `INVALID` before any capture is
opened. `candidate_pin_binding: "MATCHED EXPECTED IDENTIFIERS"` compares the
declared strings only; it is separate from capture receipt matching, and
does not verify that the candidate ran, prove native attribution or certify
performance. Without both independent inputs, omit both flags to run a
diagnostic comparison with `candidate_pin_binding: "NOT SUPPLIED"`.

### Evaluator evidence stability

The paired evaluator (`feff8925`) keeps the strict less-than-two-percent
decision independent of ambient decimal precision and rejects a capture
whose observed file identity or metadata changes while reading. The
existing digest, matching-context and unique-capture conditions remain.
Fourteen local protocol and numeric fixtures passed, including the two
former failure cases. This does not authenticate the hardware, attest
capture provenance, or measure an actual FPS regression.


### Present-interval tail diagnostics

The same selected application-present intervals are used for each capture's
nearest-rank p95, p99 and maximum, excluding the first selected row just as
for mean FPS. Compare the paired p99 change (positive means worse); investigate
long intervals even if the existing exclusive 2% average-FPS gate passes.
These are not displayed-frame metrics or a release threshold. Report the tails
alongside the average rather than treating a passing average as proof of
smoothness. Keep driver, game build, settings, warm-up, workload and power
configuration identical, and alternate which condition runs first.
