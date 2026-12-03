# Windows speech playback acceptance

This standalone tool links the production PCM FIFO, playback coordinator, sample clock and
unselected WinRT sink. It needs an interactive Windows session with an available output device,
the repository's .NET 10 SDK and its normal Windows targeting references. It uses no PaRuX
server, network, account, TTS provider, recording, audio file, or audio settings changes.
It is not part of the product package.

Only run with the local operator's consent: the fixture can produce brief quiet tones (16-bit
PCM peak 64, about −54 dBFS, independent of system volume). From an exact clean checkout:

```powershell
pwsh -NoProfile -File tools/PaRuX.WinRtSpeechAcceptance/run-opt-in.ps1 -AllowAudibleFixture
```

Without the exact consent option, outside an interactive Windows session, or on an OS other
than Windows where the portable .NET host can run the tool, the process reports `BLOCKED`
and no fixture plays. Exit 0 means scoped PASS, 1 FAIL, and 2 BLOCKED. Ctrl+C cancels the owned
turn. stdout contains a JSON report without device identifiers, audio, exception details or
local filesystem paths. The launcher checks clean Git status before and after building, and
playback requires the expected commit to match the assembly's embedded source. This is a local
consistency check, not authenticated provenance or a proof of the host's device identity.

- Normal and fresh turns independently require the sink to observe actual native
  `MediaEnded` after queue EOF.
- The stopped turn forces at least one real player sample pull using FIFO backpressure,
  deliberately withholds completion, then cancels. PASS requires the producer and the
  sink's own teardown task to settle before the fresh turn.
- Native method success and lifecycle events do not prove audible sound or time to first
  audio. Observe sound separately if authorized; don't infer speech synthesis, output
  volume, whether audio was heard, hardware latency, or Settings behavior from this tool.
