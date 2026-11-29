# Sealed publication candidate recovery

Segmented publication seals a manifest before activating it. The seal stores the
result generation and moves the candidate to state 1 in SQL. Activation moves
that row to state 2 in the transaction that changes the serving projection. A
source deletion cannot retire any manifest still referenced by a candidate in
state 0 or 1. This applies to base, draft and result generations.

A manifest seal can commit even if the publisher receives an error while
acknowledging the commit or releasing its SQL recovery lease. After a successful
handoff, cancellation, an activation failure or an idempotent publish replay
can leave the same durable pin behind. If the IIS worker continues to run,
catalogue maintenance has no process-exit proof and must leave the pin in place.

## Design and implementation

1. Track the candidate across the manifest seal and recovery lease release. After
   placement returns, the native work has unwound and an exact-owner abandonment
   attempt is safe. In the earlier build phase, retain the existing classification
   of known refusals. Keep unknown native outcomes pinned. Preserve the first
   failure if lease release also fails.
2. Use the same abandonment path for a returned snapshot when a publish
   transition, survivor cutover or derived refresh does not consume it. Give
   cleanup its own five-second token so activation cancellation cannot suppress
   it. If SQL refuses cleanup, keep its durable evidence and preserve the
   original operation outcome.
3. Preserve release safety in SQL. The exact-owner abandonment transaction shares
   the activation fence and checks the candidate row and process incarnation.
   Committed activations remain terminal. A process crash or an unconfirmed
   cleanup still falls back to catalogue maintenance, which rechecks process exit
   under the fence. Explicit rebuild candidates use their own recovery path.

## Verification

Exercise committed seal acknowledgement loss, lease release failure, competing
failure reporting, interrupted survivor cutover and an idempotent publish replay.
Run the source deletion and catalogue maintenance against disposable SQL Server
and real USearch fixtures. Prove that live and unknown owners keep the manifest
pinned, and that a reported exit of the exact owner lets the original deletion
finish. Check the surviving projection and the original source file. Run a
separate segmented StagingHost against its own catalogue and synthetic sources
through the native HTTP contract.

## Existing stranded candidates

Confirm the blocking reference, ordinary build purpose and recorded machine,
process ID and start time. The existing catalogue maintenance path can abandon
the candidate once it observes the exact owner has exited. A controlled IIS stop
and start during a reviewed incremental deployment can provide this condition.
If the owner is unknown or the candidate belongs to an explicit rebuild, stop
and assess the applicable recovery path. Inspect the candidate and original
deletion operation after recovery and allow the coordinator to retry its
existing unit. Leave the manifest retirement checks in force.
