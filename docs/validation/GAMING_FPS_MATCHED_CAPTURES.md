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
   data after warm-up. Keep the underlying capture data.
3. Place a version-1 manifest next to the captures, with the 40-character
   source commit and 64-character SHA-256 of the candidate binary or
   installation artifact. Each pair cites distinct relative CSV filenames
   and exact SHA-256 values. Use the schema printed by `--help`.
4. Run the one-step offline check:

   ```powershell
   python tools/validation-runs/evaluate-gaming-fps.py evidence/manifest.json
   ```

Exit 0 means every valid pair came in below 2%; 1 means at least one pair did
not; 2 means the evidence could not be validated. An exact 2% loss does not
pass. The tool verifies capture bytes and consistency, not who ran them,
whether PaRuX was present or absent, or the declared hardware/build.
Keep the original observations and candidate/package provenance with any
accepted report. This diagnostic cannot by itself certify gaming performance
across other games, scenes, computers or drivers.

**Current status:** logic verified with synthetic fixture files; no physical
Windows FPS result has been recorded for this checkpoint.
