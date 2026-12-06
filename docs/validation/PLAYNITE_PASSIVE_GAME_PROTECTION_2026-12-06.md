# Playnite passive game protection

PRX-GAM-PLAYNITE-PASSIVE. Turning off automatic AI pause now stops only the
automatic action, not the existing observer that protects save operations
and mode changes while a tracked game is running. An unreadable snapshot
does not clear that session. Pending new yield retries are dropped, but an
exact already-owned restore obligation is preserved until the verified game
end. Re-enabling the option acts on a newly detected game, not on the
existing session. Explicitly skipping the Playnite component still disables
observation when there is no owned obligation. Passive observation uses the
existing quiet/urgent cadence, not a new polling loop.

68 scoped source-linked Linux managed cases passed in three offline Release
runs. Three deterministic regressions reproduced on the prior code. Fake
process tables and target transitions exercised the linked service;
production save/mode guards and both Desktop status views were source checked,
not run. Existing cross-platform Contracts ACL warnings and an unused fake
host field in the isolated subset are unchanged. Actual Windows process
polling cost, native Playnite, WinUI and physical FPS remain NOT RUN.
