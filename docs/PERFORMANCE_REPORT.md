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

## Current managed Gaming entry guard

At `364ab671`, 142 compiled Linux tests passed in seven named classes.
Gaming admission waits for the exact active Candidate evaluation runner and
its one tracked cancellation dispatch. Timeout refuses handoff before
accepting GPU telemetry or launching a game; unrelated shutdown attempts
still run. Held synthetic fixtures do not measure physical RAM/VRAM, FPS,
eGPU, hardware resume or native process behavior.

## Current managed PDF pause and restart behavior

The compiled Linux selection at `a4cd32a0` passed 48 focused tests. Its
real synthetic PDF/SQLite assertions address the requested page boundary,
not internal PDF decoder work: resuming starts at the first unstaged page,
cooperative pause and Stop gate verification reads (64 KiB per application
read), and the prior complete index stays available if publication is stopped.
A reopened fully staged PDF runs the full digest check again but makes no
application page requests. An in-progress synchronous filesystem read or
SQLite commit is not preempted.

A separate opt-in 30,000-page run on that same compiled managed revision
passed. The synthetic 13,964,686-byte input SHA-256 was
`cc97a4b9f7de9fc033f386126b50581647776cd66a48c22ede8ee1d2af75fede`.
Stop at 14,992 left the same count staged and no visible partial results.
Resume started at 14,993 (first checkpoint through 15,008) and published
30,000 distinct cited pages plus the filename chunk. Pages 1, 15,000 and
30,000 were independently queried; an unchanged scan made no duplicates.
Observed: 2.680 s before controlled cancellation, 4.180 s for resume/index
publication, 18.021 s shell wall time and 645,414,912 bytes peak working set
of the test process. This is not a paired comparison: input hashes, process
conditions and source differ from the historical run below. The peak is not
a package memory floor or a Corporate hardware measurement. OCR and
embeddings were disabled; Windows/package, inference and physical RAM remain
NOT RUN.

## Managed PDF restart and capacity: historical synthetic 30,000-page Linux trial

One opt-in run of `KnowledgeLargePdfBenchmarkTests` exercised real PdfPig and
SQLite, without OCR, model inference or actual Corporate documents. The
fixture from `e8a711f3` ran against the managed Core/Contracts source identical
between `f25cffba` and `f956354f`. Its 13,964,686-byte PDF SHA-256 was
`4d318df7a7da997cd8094228102b7f9130d276551426a0175a530eaf212640af`.

- Stop at the 14,992-page checkpoint left 14,992 staged rows and no searchable
  partial passages. A new index instance resumed at page 14,993 and reported
  its first committed batch through page 15,008.
- Final SQLite state contained 30,000 distinct cited text pages plus one
  filename chunk. Exact citations checked pages 1, 15,000 and 30,000. An
  unchanged scan created no duplicates.
- This single isolated run observed 14.482 s process wall clock, 2.968 s before
  the controlled indexing stop, 5.253 s for resume and publication, and
  239,300,608 bytes peak working set for the test process. Times include that
  fixture's controlled environment and are not an inference or release SLA.

To reproduce on a disposable development checkout with the project SDK already
available, use `PARUX_LARGE_PDF_BENCHMARK_PAGES=30000` and filter to
`KnowledgeLargePdfBenchmarkTests` with a detailed console logger.
Without opt-in, the test is explicitly skipped, not passed.
Clean non-admin Windows, OCR/scanned documents, package, and physical
8/16 GB Corporate validation remain **NOT RUN**.

Use the requested ONEXPLAYER X1 AMD 8840U / 32 GB and RTX 5080 via OCuLink as one
reference lane, not as proof for all supported configurations. An emulated Windows
host can help with package/UI compatibility; it cannot certify controller,
HDR/eGPU, physical FPS, or microphone/output hardware. Preserve FAIL/BLOCKED
and NOT RUN rather than substituting synthetic counters. Apply the candidate
checklist in [test plan](TEST_PLAN.md).
