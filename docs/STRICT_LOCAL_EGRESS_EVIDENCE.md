# Strict-local egress evidence

PaRuX core inference must stay on this machine. Evidence comes in three layers; only the first two are
automated today.

## 1. Code-level denial (automated tests)

- `CloudFallbackTests` and `StrictLocalInferenceIntegrationTests`: restored cloud credentials never arm
  inference, and a ready-runtime failure sends no request to the configured fallback endpoint (a loopback
  observer counts zero connections).
- `ManagedListenerOwnershipTests` and the connected-peer attestation tests: a prompt is sent only to a
  loopback connection owned by the recorded PaRuX-launched runtime.

## 2. Non-elevated connection sampling

`scripts/sample-process-egress.ps1` polls the TCP/UDP tables for chosen processes and their descendants and
records any connection whose remote endpoint is not loopback.

```powershell
# prove the detector (loopback-only child passes; a child dialing 192.0.2.1 is flagged)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\sample-process-egress.ps1 -SelfTest

# sample a running Core during a chat/agent run
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\sample-process-egress.ps1 `
  -ProcessName PaRuX.Server -DurationSeconds 120 -OutFile .ai\artifacts\egress.json
```

Limits (stated in the result's `method` field): this is polling, not a capture. Connections shorter than the
effective sample period (about 0.4 s because the table query itself is slow) and individual UDP datagrams are
invisible; UDP only reveals the local bind. A `LOOPBACK_ONLY_AT_SAMPLED_INSTANTS` verdict is evidence, not proof.

## 3. Owner-operated packet observation (NOT RUN)

From the repository root, print the dry-run prerequisite checklist:

```powershell
pwsh -NoProfile -File tools/validation-runs/prepare-packet-capture.ps1
```

This prints a plan only. It does not inspect the machine, request elevation, start a capture, or certify
readiness. Only the owner may operate Packet Monitor on an authorized disposable Windows system. Review
the generated plan locally, one step at a time; do not evaluate its JSON as a script. Stop the
experiment if another session or any filters are present, ownership is unclear, the intended component
is absent, or that Windows build does not support the proposed metadata-only options. Do not remove
filters, stop someone else's session, change firewall policy, or substitute a broader capture. Keep all
raw observations in a private local directory outside the repository and outside shared/synced storage.

For each separately observed component, family, transport, and path, take whole-second offsets from
the same local time origin. The positive-control window must end strictly before the workload window
starts, including when both are rounded to whole seconds. A loopback control can show visibility but
cannot validate outbound observation. Record unobserved paths explicitly.

After the owner has reviewed the metadata, prepare a **UTF-8 aggregate JSON summary** locally. Use
only the exact keys below; never include hostnames, addresses, ports, file paths, raw metadata, or
payloads. Do not guess missing counts or mark an unobserved control as observed.

| JSON object | Exact fields |
| --- | --- |
| Root | `schema` (2), `observation` (`Egress` or `LoopbackControl`), `component`, `maximumWindowSeconds`, `samePathConfirmed`, `onlyIntendedActivity`, `control`, `workload` |
| Both windows | `component`, `family` (`IPv4` or `IPv6`), `transport` (`TCP` or `UDP`), `pathKind` (`direct`, `vpn`, `virtual`, or `loopback`), `startSecond`, `endSecond`, `lost`, `wrapped` |
| Control only | `positiveObserved`, `outboundPositiveObserved` |
| Workload only | `attributedOutbound`, `unattributedOutbound`, `attributionComplete` |

Feed only that summary to the offline assessor. On Windows, run from the repository root in Command
Prompt, replacing the example filename with the private aggregate summary location:

```cmd
python tools\validation-runs\assess-packet-observation.py < "private-aggregate-summary.json"
```

A `NONE_DETECTED_IN_SCOPED_WINDOW` result requires a visible outbound positive control and adequate
attribution on the matching path. It says nothing about unobserved paths, times, processes or
enforced network isolation. `OUTBOUND_OBSERVED` is a finding, not a pass, even though both valid
scoped findings return exit code 0. `INCONCLUSIVE` and `NOT RUN` return exit code 2.
