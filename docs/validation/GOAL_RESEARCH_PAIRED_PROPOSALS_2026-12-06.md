# Goal research: paired Android proposal and Desktop review

Scope: PRX-AUTO-001 and PRX-AUTO-005. The implementation is partial pending native acceptance; this is not release or package evidence.

- Goal Mode on a paired Android can prepare a proposal, with the private goal separate from the public query, exact permitted hostnames, cadence and output limits. An active paired operator can send it to the PC; a viewer cannot. The private goal is sent only over the directly pinned LAN connection, never via Cloudflare, including on fallback. No proposal is sent to a discovery provider or a model.
- In Desktop Workflows, the owner can review the exact pending proposal, approve its scope or dismiss it. Approval saves a revision without activating it or sharing it. Activation and exact-revision device access are separate owner controls. After activation, the PC runs on its own schedule without requiring Android to stay open or reconfirm each run.
- Android checks that the receipt belongs to the submitted request, confirms no execution, and ignores results or stale form callbacks after a PC session change. It does not send a new proposal automatically if the receipt is unknown.

Evidence (Linux, network disabled): 147 focused source-linked Core cases passed in three runs, including owner/operator/viewer paths, strict tunnel exclusion and existing schedule/proposal storage checks. Desktop source syntax and independent approval/activation wiring checked, not WinUI compilation or GUI execution. Android scoped Kotlin/JVM compile includes Compose UI, EN/IT resource-key checks and production endpoint routing, with compile-only credential/provider adapters; 12 JUnit cases passed. No APK, live LAN transaction, Cloudflare connection, Windows UI execution or physical Android device was tested.

Native acceptance remains NOT RUN: pair operator and viewer, submit with the operator on LAN, review and enable from an owner Desktop, verify the viewer can't submit and a tunnel-only phone cannot send the private goal. Close the app and confirm a scheduled run on Windows with real approved sources and local models. Reopen Android, read only the granted draft, pause recurrence and stop an active run without altering its future cadence. Verify persisted state after restarting the PC and device.

## Reviewed proposal retries

After an owner approves or dismisses a proposal, the inbox atomically replaces
its payload with an expiring reviewed-ID record. An identical or changed retry
from that phone cannot recreate the pending decision during the original
24-hour window, including after a store reopen. Another paired operator's
same request ID is independent. The marker contains no private goal, public
query, or decision status. The approved revision, if any, stays local and
inactive as before. The recent-ID cap is 16 per phone and 64 overall, in
addition to the original pending caps. Unexpired IDs are not evicted to make
room; expired entries are pruned on accepted submissions. A new Core reads
older pending rows, but an older Core cannot read a reviewed-ID row and
refuses the inbox rather than acting on its contents.

150 focused Linux Core checks passed in three network-disabled runs. Three
reviewed-retry cases failed before the change, then passed against real
temporary inbox files reopened by fresh store instances. No physical phone,
full HTTP transaction, native Windows, live model or live web search was run.

## Scheduled recovery without the draft pipeline

On restart the PC can mark an abandoned draft run interrupted even when its
draft pipeline is unavailable, after acquiring that run's execution lease.
No run is replayed, no catch-up search is sent, and a new draft still requires
the draft pipeline. If the UTC clock steps backwards before result
publication, the host settles that run as interrupted and holds the last
published result and the next scheduled time unchanged. It does not publish
a receipt stamped earlier than its claim. Older journal reads remain
compatible.

152 focused Linux cases passed in three network-disabled Release runs.
Both new hosted recovery cases failed on previous source and passed with
real temporary schedule files and controlled providers. No physical phone,
Windows host, live model or live web search was used.
