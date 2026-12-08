# Overview removed-source read implementation plan

> Implement inline with test-driven development. Separate Astra reviews cover design and plan, implementation and pre-staging, and the exact pre-production plan.

**Goal** Restore reliable Overview snapshots when removed input history is large.

**Architecture** Reuse the Snapshot job-facts batch and SQL read scope. Materialise membership and blockers at the batch boundary and keep all existing classification predicates.

**Tech stack** .NET 10, EF Core, SQL Server, xUnit, Blazor and PowerShell.

**Spec** `docs/superpowers/specs/2026-12-08-overview-removed-inputs-design.md`

## Constraints and review focus

- No change to public counts, UI contracts, consistency mode, query budget, production data shape or model acquisition.
- Empty evidence and unrelated revisions remain distinct from confirmed removals. Both rebuild modes use the same evidence boundary.
- A cancelled or failed batch leaves the surrounding read unable to publish. Later reads start on a fresh scope, including with pooled connections.
- GPU-only callers and legacy reads still use their original SQL. Matching revision ID and job ID remain separate checks.
- Production apply requires passing staging, exact deployment plan and reviewed rollback. User approved the ordinary live deployment and validation. Skip closeout.

## Task 1. Job facts

- [x] Extend `tests/FluxKnowledge.Web.Tests/Components/PipelineActivitySqlTests.JobFacts.cs` with duplicate-evidence cases. Confirm removed history and blocker codes, no repeated job, and no change to the unrelated job or local ingress. Run the focused SQL filter and observe the old job-facts insert fail on repeated input.
- [x] Change `src/FluxKnowledge.Infrastructure.SqlServer/Persistence/SqlPipelineActivityQuery.cs`. Add a distinct materialised-removal mode to `JobsSql` and select it only in `PopulateJobFactsAsync`. Create and load both keyed tables in the same parameterised batch, without changing the independent GPU route or the existing Snapshot validation.
- [x] Run `dotnet test tests/FluxKnowledge.Web.Tests --filter FullyQualifiedName~PipelineActivitySqlTests` with the disposable SQL binding, then Overview coordinator and browser cases. Check cancellation and retry tests still execute after batch preparation. Obtain Astra implementation and pre-staging review.

## Task 2. Stage and release

- [x] Benchmark production-shaped synthetic history in isolated SQL and the normal Overview route. Record 30 fresh reads per busy shape, cold reads across five host starts and old/new SQL work. Compare the same scope and classifications. Inspect the source-summary query and only expand the change if it blocks qualification.
- [x] Verify rendered Overview, live-refresh interaction and health on the isolated target. Record exact candidate and update the Overview progress row in `docs/roadmap.md`.
- [x] Run the routine incremental updater with `-PlanOnly`. Have Astra review that plan, staged evidence, candidate identity and automatic rollback. Apply the same reviewed command with `-Apply`.
- [x] Verify installed version, liveness, readiness, index health and fresh Overview renders. Correlate the new SQL statement and check for new timeouts. Retain the branch and worktree and skip feature closeout.

## Release evidence

- Release `20261208T190111Z-eb1c0316dbcb` applied the routine reviewed payload update with no migration. The validation hold cleared and the predecessor Web and Outlook payloads matched their recorded fingerprints.
- Representative staging used 4,520 current source revisions, 1,400 exact removal witnesses, 63,000 jobs and 49,000 GPU tasks. Thirty fresh reads published with 105 controlled writes. Server p95 was 1.91 seconds and the highest was 2.01 seconds. Five first browser reads completed in 2.16–3.24 seconds. The earlier 22,600-current-file stress tests recorded timeouts and remain a capacity limit.
- The two intermittent LegacyFenced attention cases from the broad SQL run passed individually on both the baseline and the candidate. The four new test cases, 29 coordinator tests and 10 browser checks passed.
- Live health returned HTTP 200. Nine browser refreshes advanced the Overview timestamp in at most 2.41 seconds. Query Store showed the keyed job-facts query without JSON expansion. One cancellation was recorded during rollout. The follow-up window recorded no recurrence.
