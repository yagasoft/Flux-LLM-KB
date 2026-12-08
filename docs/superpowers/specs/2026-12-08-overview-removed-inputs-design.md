# Overview removed-source read design

The 8 December incident occurred when SQL plan 49323 repeatedly expanded removed-input JSON inside the Snapshot job-facts join. The Overview deadline cancelled the read. An empty cache after a scheduled IIS recycle made all status panels unavailable. The `main` base `5dc8e5e7` has the same application source as deployed `b2374c52`.

## Change

Use one parameterised Snapshot job-facts batch to parse the exact removed-source revision IDs and nonzero job blockers into separate indexed local temporary tables before the fact insert. Treat IDs as a set and collapse identical blocker pairs. Conflicting blocker codes for a job must fail the read rather than select arbitrary evidence. Keep left joins on the existing revision and job keys. Use the same batch for active and inactive rebuild variants, preserving effective worker, removal, branch, GPU, Visio and hold predicates. The temporary tables are owned by the parameterised batch. The existing scope retains ownership of its job and GPU facts, connection, and caller-owned transaction.

Keep the legacy fenced SQL and independent GPU task SQL on their existing routes. Preserve the five-second deadline, snapshot publication rules, fallback and page interaction. A focused materialisation fixes the expensive SQL operator without a permanent schema change. Query Store plan forcing was considered as reversible containment. The user approved the durable fix. Increasing the deadline or persisting a stale cache would leave the expensive read in place.

## Verification and rollout

Prove exact classifications, distinct evidence, conflicting evidence failure, cancellation recovery, and isolation using the existing SQL fixtures. Compare cold and fresh Overview reads in isolated staging with representative removed inputs and noncompleted jobs, using a controlled writer for the busy shape. Require every qualification read to publish within five seconds, p95 at or below 3.5 seconds, and five successful cold host starts. Measure the source-summary query and address it if required for headroom. Verify the actual populated Overview and existing Refresh status interaction. Use independent Astra reviews at design/plan, implementation/pre-staging and pre-production. Use only the routine incremental updater for the user-approved production rollout and its built-in rollback. Preserve the installed predecessor and verify new snapshots, health and SQL work live. Skip feature closeout.
