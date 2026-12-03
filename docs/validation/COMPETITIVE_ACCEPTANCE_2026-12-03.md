# Competitive acceptance references, 3 December 2026

Documentation comparison only. No competing client, device, model or game was
benchmarked in this environment. Statements in the first column reflect vendor
documentation, not measured behavior, completeness or relative speed. PaRuX
gates below are proposed scenario baselines mapped to existing requirements,
not new release criteria or grounds to waive existing ones.

| Reference and differentiator | PaRuX release acceptance comparison | Later research, not added to the release gate |
|---|---|---|
| [LM Studio model residency](https://lmstudio.ai/docs/developer/core/ttl-and-auto-evict) and [memory estimates](https://lmstudio.ai/docs/cli/local-models/load): demand loading, idle eviction and preview of memory use | BIC-16 / Corporate: first local answer from clean setup with an explained fit choice; observe RAM/VRAM when idle and on Gaming entry; compare the same model, context and backend wherever possible | Compare alternative eviction heuristics only after native baseline |
| [Ollama tool calling](https://docs.ollama.com/capabilities/tool-calling) and [Chat endpoint](https://docs.ollama.com/api/chat): local protocol, tool calls and structured options | BIC-05: official client run for supported chat, schema, stored tool correlation, stream termination, Stop and recovery; verify unsupported streaming tools/residency remain explicit rather than silently claiming compatibility | Add negotiated parity only after the production contract and authority model are safe and verified |
| [Open WebUI retrieval](https://docs.openwebui.com/features/chat-conversations/rag/): citations and optional hybrid retrieval | Use the same synthetic corpus with exact terminology, paraphrases, conflicting documents and intentionally missing facts. Compare citation correctness, recall and elapsed time separately; require actual offline native Corporate evidence | External vector stores and optional advanced controls are not new dependencies |
| [AnythingLLM documents](https://docs.anythingllm.com/chatting-with-documents/introduction) and [desktop scope](https://docs.anythingllm.com/installation-desktop/overview) | Confirm a first private workspace, a bounded folder import, restart, incremental reconciliation and no required cloud account | Do not import multi-tenant scope solely for parity |
| [Jan local engine](https://docs.jan.ai/desktop/local-engine/llama-cpp) and [Fit to Hardware](https://docs.jan.ai/desktop/model-parameters): local acceleration and memory-aware context | Verify Simple setup on clean CPU-only and GPU machines. Show why a mode fits, restart without losing settings, and confirm Advanced can see the selected runtime without breaking those defaults | Vendor-specific backends must be useful before expansion |
| [GPT4All LocalDocs](https://docs.gpt4all.io/gpt4all_desktop/localdocs.html): local collection indexing and chat context | Compare time and steps from a fresh offline start to the first accurately sourced answer; test rebuild after a file moves and no invented attribution | Additional document connectors require separate acceptance |
| [Playnite Fullscreen](https://api.playnite.link/docs/manual/gettingStarted/playniteFullscreenMode.html) and [theme support](https://api.playnite.link/docs/manual/features/themesSupport/installingThemes.html) | Use Playnite with Aniky, not a duplicate Console frontend. Check user theme preservation, controller focus, game launch/return, and configuration/fallback after interruption | Theme design authoring is not a replacement for integration or native QA |
| [Steam Big Picture](https://help.steampowered.com/en/faqs/view/3725-76D3-3F31-FB63): TV/controller-first navigation | Compare couch usability with the same TV/controller: first launch, focus return, text entry, readable errors, and deliberate exit to Desktop | No dependency on a vendor UI component |
| [GOG GALAXY connections](https://support.gog.com/hc/en-us/articles/360003905618-How-do-I-connect-my-accounts-from-other-platforms-in-GOG-GALAXY): optional library integrations | Preserve source identity, do not hide incomplete imports, validate duplicate handling and launch installed games through authorized providers | Do not clone proprietary integration schemas or claim unsupported repair/install |
| [Armoury Crate SE](https://rog.asus.com/support/faq/1050220/) and [Legion Space](https://support.lenovo.com/us/en/solutions/ht515677): game profiles and accessible handheld controls | Compare user-visible friction for per-game profiles and recovery. Independently test PaRuX's Gaming suppression, resource release and exact settings restore on the owner's authorized reference PC | No OEM firmware/power control expansion solely for parity |

A measured performance comparison must record application and OS versions,
model/artifact checksums, context, backend, driver, power/display modes and
workload. Separate cold startup, warm latency, sustained throughput, idle
resource use and UI steps. Use identical game conditions on each matched FPS
pair, split GPU and CPU configurations, and do not compare native and virtual
runs as equivalent. See the [matched FPS evaluator](GAMING_FPS_MATCHED_CAPTURES.md)
and [test strategy](../TEST_PLAN.md). New competitor features don't replace a
product safety or release requirement.
