# Matching Gaming FPS captures (Windows, physical acceptance not run)

PaRuX's target is strictly less than 2% loss under the same conditions.
The offline evaluator measures application-present FPS, not displayed,
generated-frame or compositor FPS. It validates files supplied by the owner;
it neither launches a game nor installs or runs PresentMon.

The [opt-in capture helper](../../tools/validation-runs/GAMING-FPS-CAPTURE.md) can
record one already running PID on Windows and produce a CSV hash receipt. It
does not control the game, assemble matched pairs or decide the performance gate.

1. Use a dedicated Windows test PC, the exact PaRuX candidate build, one
   pinned game build and one repeatable scene. Keep resolution, preset,
   power and thermal conditions, driver, controller/input sequence and
   installed software fixed. Use the same capture build and v1 metric profile
   in every run. See the official [PresentMon console and CSV schema](https://github.com/GameTechDev/PresentMon/blob/main/README-ConsoleApplication.md).
2. Record at least five control/PaRuX pairs, alternating which condition
   runs first. In the control run PaRuX must not be running; in the treatment
   run use the candidate and its real Gaming workload handoff. Use separate
   whole-run CSV files with the same game application, an unambiguous or
   explicitly selected game swap chain, and at least 30 seconds of measured
   data after warm-up. Use the default 45-second request to leave room for
   the selected chain’s retained interval boundaries. Keep the underlying
   capture data.
3. Place a version-3 manifest next to the original capture folders and
   receipts. Record attempts (including uncaptured pairs), exact distinct
   relative CSV paths and their SHA-256 values. Include the candidate's full
   source commit and artifact digest. Obtain those two expected values
   independently from the reviewed build/package, not the capture manifest.

   To avoid retyping capture digests, omit only the capture-level `sha256`
   keys in the version-3 draft and prepare a **new filename** in the same folder:

   ```powershell
   python tools/validation-runs/evaluate-gaming-fps.py evidence/draft.json `
     --prepare-manifest --expected-source-commit <full-commit> --expected-artifact-sha256 <sha256> > evidence/manifest.json
   ```

   Preparation fills a missing digest only if the original receipt matches the
   CSV bytes, and never replaces an existing bad digest. Keep the candidate and
   tool pins, attempts, roles, paths and conditions explicit. Exit 0 here means
   a manifest was emitted, not a performance pass; run step 4 separately. On
   failure discard the empty redirected output and keep the original draft.
4. Run the offline check with those expected values:

   ```powershell
   python tools/validation-runs/evaluate-gaming-fps.py evidence/manifest.json `
     --physical-acceptance --expected-source-commit <full-commit> --expected-artifact-sha256 <sha256>
   ```

   The switch requires the version-3 receipt-bound attempt ledger, both expected
   candidate identifiers, and at least 30 measured seconds in each selected
   chain, in addition to the existing receipt and paired-span tolerances.
   Passing requires at least five qualifying pairs and no uncaptured declared attempt. Captures
   below that floor can still be reviewed diagnostically without the switch,
   but cannot qualify in this procedure. The switch does not prove physical
   execution. The expected values gate consistency with the claimed candidate,
   not which process ran. Without the switch, versions 1 and 2 remain diagnostic;
   omitting both expected identifiers leaves diagnostic candidate comparison unbound.

Exit 0 means every valid pair came in below 2%; 1 means at least one pair did
not; 2 means the evidence could not be validated. An exact 2% loss does not
pass. If the numeric `loss_percent` rounds to 2.0, use the pair’s
`loss_limit_comparison` (`BELOW`, `AT`, or `ABOVE`) and
`loss_percent_exact_ratio` (a fraction in percent) to read the decision.
Only `BELOW` passes; the numeric spread is approximate. The tool verifies
capture bytes and consistency, not who ran them,
whether PaRuX was present or absent, or the declared hardware/build.
Keep the original observations and candidate/package provenance with any
accepted report. This diagnostic cannot by itself certify gaming performance
across other games, scenes, computers or drivers.

**Current status:** logic verified with synthetic fixture files; no physical
Windows FPS result has been recorded for this checkpoint.
