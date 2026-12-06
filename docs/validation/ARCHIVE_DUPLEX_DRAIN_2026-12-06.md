# Archive-worker managed transport: cleanup and operation settlement

PRX-RAG-ARCHIVE-DUPLEX-DRAIN is an internal prerequisite for PRX-RAG-008. The future-worker supervisor makes the
managed request, reply and exit-observation lifetimes visible alongside the
exact process lease. Process cleanup can start as soon as the attempt is
cancelled or the transport fails. It does not itself settle an asynchronous
managed operation. Reuse now requires both, as well as a drained cancellation
dispatch, within the original deadline. A non-settled operation at the
deadline permanently quarantines the instance. Its cancellation token stays
valid until tracked work settles; a late completion does not reopen the gate.

45 source-linked managed Linux cases passed in three network-disabled Release
runs. All six added ordinary task-lifecycle controls failed against the
previous code: request completion, output reading, and exit observation,
each settling either before or after the cleanup deadline. Tests use inert
streams and fake lease responses; no decoder, hostile data, network port,
runtime installation or native process was started. The production 7z path, real
worker executable, native Job/AppContainer limits and Windows package
validation are not completed by this change.

## Output-only admission follow-up

The same exact-lease cleanup is necessary but not sufficient on the
standalone output path. Cleanup starts without waiting for a retired read
or exit observer; reopening additionally requires the actual output/exit
task to settle within the same cleanup reserve, with identity still exact.
A completion after quarantine never reopens this instance. Cancellation
always discards its output, even when the observer settles in time.

45/45 source-linked Linux Release cases passed in three network-disabled
runs (admission, request and supervisor). Two adjusted lifecycle controls
failed against the previous source: pending output admission returned
before exit settled, and an expired exit wait did not quarantine the gate.
No archive decoder, native launcher or Windows containment was tested.
