# AI and Gaming reference controls (4 December 2026)

This is a documented behavior comparison, not a throughput or FPS benchmark.
No reference product or native PaRuX build was run in this comparison. The older
RTX 5080 observations in the [handoff audit](../AI_GAMING_HANDOFF_AUDIT_2026-11-22.md)
must not be reused as measurements for these versions or for the current candidate.

| Reference control | PaRuX release decision | Acceptance required |
|---|---|---|
| [Playnite Fullscreen](https://api.playnite.link/docs/manual/gettingStarted/playniteFullscreenMode.html) is its controller-first surface; [Playnite configuration](https://api.playnite.link/docs/manual/gettingStarted/configuringPlaynite.html) separates the two mode settings. | Keep Playnite and Aniky as the console frontend. PaRuX owns handoff, intent and resource state, not a second fullscreen library. Distinguish a same-folder candidate from desktop and fullscreen files found in unrelated folders. | Exact Playnite and Aniky versions on Windows: switch both ways, verify one input per physical action, focus on return from a game and owner-visible fallback when the expected mode or theme cannot start. Managed folder observations are not presentation or controller acceptance. |
| Playnite's [troubleshooting guide](https://api.playnite.link/docs/manual/gettingStarted/helpAndTroubleshooting/troubleshooting.html) identifies controller duplication and missing focus after leaving a game as separate conditions. | Do not treat process exit as proof of restored input or focus. Do not elevate Playnite or change device filters merely to pass the check. Retain the manual recovery path if focus or ownership is unverified. | Test the same physical controller with forwarding both off and on, a locally approved emulated-input configuration, full game exit and an unrelated/manual window. Record what is actually focused and count accepted actions; do not infer state from a setting. |
| The [Ollama local FAQ](https://docs.ollama.com/faq#how-do-i-keep-a-model-loaded-in-memory-or-make-it-unload-immediately) documents preload, manual unload and an explicit idle lifetime; its [cloud-disable setting](https://docs.ollama.com/faq#how-do-i-disable-ollamas-cloud-features) is a separate control. | Show whether prepared inference is resident, stopped, or unknown. A request to unload, a GPU-wide memory drop and exact PaRuX-owned process exit are different observations. Never stop a user-managed external process just because its runtime is recognised. Corporate local-only needs an independent network-denial check. | Run matched local and owner-managed external cases. Record PID ownership, whole-device VRAM, and time from the same explicit transition to next useful output. Separately test first offline use on the clean Corporate package without API credentials. |
| The [LM Studio CLI reference](https://lmstudio.ai/docs/cli) exposes both disk inventory and loaded-model inventory, plus load/unload and local-server control. | Make on-disk availability, loaded residency, active backend and permission to stop a runtime distinct states. A familiar runtime UI is a baseline; duplicating its unrelated controls is not a prerequisite for this release. | Record selected artifact digest, runtime backend and device before comparing cold start, warm response and unload. Compare comparable local model, context, prompt, generation settings and hardware; report unavailable controls rather than drawing a speed ranking. |

## Native runs still required

- Gaming: use [paired FPS capture](../../tools/validation-runs/GAMING-FPS-CAPTURE.md)
  on the same game, scene, display mode and driver. Record baseline and PaRuX
  trials and the frame-time distribution, not a single snapshot. The stated
  regression gate remains **less than 2%, NOT RUN** on the current candidate.
- Lifecycle: collect [Gaming-to-AI recovery evidence](../../tools/validation-runs/GAMING-RETURN-TO-AI-ACCEPTANCE.md)
  with an actual owned session before checking play duration or return latency.
- Corporate: follow the [clean package validation](../../tools/validation-runs/CORPORATE-PACKAGE-LOCAL.md).
  A managed offline policy assertion is not the same as an offline clean
  Windows installation or successful first local inference.

Steam Big Picture, GOG Galaxy, the handheld device suites, and the workspace/RAG
reference clients remain separate comparison work. No competitor performance
ranking or product-scope expansion is implied here.

### Rerun safety status after this review

The Desktop idle harness now reports its exact launched Desktop process only.
It does not measure or control Core, refuses package layouts that could override
its isolated data root, and discards measurements if the exact Desktop exit
cannot be confirmed. The historical Core runner is now an inert preflight
(BLOCKED / exit 2): the current workflow cannot both prove ownership of the
Core process tree and ensure complete safe cleanup. It does not read a bearer
token, start a runtime or produce throughput numbers. Historical results are
not retroactively changed.
