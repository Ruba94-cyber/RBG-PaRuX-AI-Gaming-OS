# Current performance evidence and acceptance

Current project source includes managed probe cancellation, Corporate memory
recovery and a matched Gaming capture evaluator. None is a current hardware
sign-off. Earlier [reference measurements](PERFORMANCE_BENCHMARKS.md) remain
historical, tied to the exact hardware, build and workload recorded there.

| Metric | Acceptance evidence for the candidate | Current state |
|---|---|---|
| Gaming overhead | At least five matched PresentMon A/B capture pairs for the same game, scene, frame-generation/display settings and build. Preserve capture SHA-256 and exact candidate identity. Loss strictly below 2% in each evaluated pair. | Physical benchmark NOT RUN. [Opt-in Windows capture](../tools/validation-runs/GAMING-FPS-CAPTURE.md) and [offline evaluator](validation/GAMING_FPS_MATCHED_CAPTURES.md) verified with inert inputs only. |
| Gaming resource isolation | During the same run, verify nonessential AI tasks and indexing stop, resident model VRAM is released, and eligible jobs resume once after the game. Separate real eGPU reconnect and sleep/resume from ordinary manual game exit. | Current physical Windows and GPU evidence NOT RUN. Probe cancellation and output limit are tested with inert processes only. |
| Cold/warm startup and idle | Compare launch-to-interactive and desktop/Core CPU and RAM after a stable idle period; separate package first launch from ordinary warm start. Report repetitions and artifacts, not best-of-one numbers. | Candidate not built/tested on Windows. |
| Inference and voice | Measure first token, steady-state rate and audible time to first audio as separate quantities using matching models, backend, prompt and speaker. Do not infer audible output from MediaEnded or from FIFO/token delivery. | No candidate hardware measurement. [Native PCM fixture](../tools/PaRuX.WinRtSpeechAcceptance/README.md) is prepared, not run on Windows. |
| Corporate memory and long-running use | Verify actual CPU-only 8/16 GB recovery, capped model selection, simultaneous local RAG pressure, sustained process memory and log behavior in a clean non-admin host. | Linux measurements are control-path tests only. Actual constrained PC and soak NOT RUN. |

Use the requested ONEXPLAYER X1 AMD 8840U / 32 GB and RTX 5080 via OCuLink as one
reference lane, not as proof for all supported configurations. An emulated Windows
host can help with package/UI compatibility; it cannot certify controller,
HDR/eGPU, physical FPS, or microphone/output hardware. Preserve FAIL/BLOCKED
and NOT RUN rather than substituting synthetic counters. Apply the candidate
checklist in [test plan](TEST_PLAN.md).
