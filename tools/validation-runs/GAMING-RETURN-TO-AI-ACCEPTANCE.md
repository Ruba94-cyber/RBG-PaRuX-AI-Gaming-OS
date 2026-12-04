# Gaming Return to AI: native Windows acceptance

This is a release gate for BIC-04. `verify-main-local.ps1` reports
`gamingReturnToAiNative: "NOT RUN"` independently of the selected suites.
`GamingRestoreConfirmationTests` proves managed behavior with injected stop and
health results, not native process exit, VRAM reclamation, or a working model.
The GPU benchmark's raw GameStart/GameStop timings and PresentMon captures do
not complete this gate. No current runner performs or imports this physical lane.

For a future exact native receipt, use an authorized, isolated Windows x64
host and an independently verified candidate. Use only a tester-controlled
game, PaRuX-owned runtime, and already approved local model. No elevation,
policy changes, downloads or unrelated process manipulation are needed. Record:

- Exact clean source commit, candidate SHA-256 and build/edition, time,
  adapter and driver class, model hash and input scenario. Keep private logs
  on the test host and omit credentials and personal identifiers.
- Starting non-AI VRAM baseline and loaded-model reading on the same adapter,
  a declared settle interval and tolerance, and process birth identity for the
  owned AI child. Verify the child has actually exited during Gaming; record
  VRAM after settling and confirm return within the declared baseline tolerance.
  Device-wide deltas do not by themselves prove zero per-process leakage.
- An explicit owner Return to AI, positive completion of the stop boundary,
  cleared Gaming state, and a fresh owned runtime serving a successful local
  request with the reviewed model. A marker deletion, HTTP acceptance without
  a working response, or healthy runtime of unknown ownership is insufficient.
- Outcome and referenced evidence for each prerequisite and check. An observed
  failed criterion is `FAIL`; unavailable ownership proof, telemetry, or host
  prerequisites are `BLOCKED`; an unexecuted run is `NOT RUN`. None of these
  counts as a pass. Keep CPU-only, UMA and discrete GPU results separate;
  a GPU-less host cannot certify the VRAM criterion.

A local JSON receipt may be preflighted with
`python tools/validation-runs/evaluate-gaming-return-to-ai.py receipt.json --expected-source-commit <full-commit> --expected-artifact-sha256 <sha256>`.
Independently obtain the expected identities; do not copy them from the receipt.
The tool verifies only the shape and internal consistency of the observations.
It refuses a receipt observed changing during the read and includes the exact
receipt-byte SHA-256 for non-rejected results.
Even an admissible file returns `nativeAcceptanceVerified: false`; it does
not start a runtime, verify the real readings, or complete the release gate.
