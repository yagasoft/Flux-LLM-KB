# Source lifecycle and companion recovery implementation plan

**Goal:** Make automatic reconciliation, recovered work and the scheduled companion converge on searchable current content.

**Architecture:** Keep SQL as authority for source and execution ownership. Extend current source recovery, the retained Visio runner, direct journal transport and the current source status projection.

**Tech stack:** .NET 10, EF Core and SQL Server, NTFS/OneDrive on Windows, Blazor, isolated StagingHost.

**Spec:** [Source lifecycle and companion recovery](../specs/2026-12-02-source-lifecycle-recovery-design.md)

## Constraints

- Test first. Keep all staging databases, paths, credentials and task identities isolated. No model acquisition. Preserve native cleanup and publication fences, existing weekly cadence and exact physical scope.
- Keep independent higher-model gates for investigation, design, plan, implementation and both deployments. Review exact production payloads, deployment plan and rollback. No closeout.
- Follow source size and modification time for regular discovery. Limit additional I/O to affected candidates. Prove read cost and no quiet full-content checks.

## Work and verification

### 1. Companion candidate selection and isolation

- [ ] In `VisioScopedPipelineIntegrationTests`, reproduce a cancelled oldest child without a record followed by a pending child, and a race or refusal after selection. In `DesktopHostApplicationTests`, prove that registration and extraction item failures reach Outlook, cancellation stays visible and startup SQL failure retains its existing contract.
- [ ] In `VisioDocumentPipelineRunner`, `SqlRetainedTextRegistrationStore` and `OutlookHost/Program.cs`, share the exact executable input rules, recheck them under the existing claim authority, and add bounded per-item continuation with durable disposition. Keep the expired execution drain path independent.
- [ ] Run focused integration and OutlookHost tests. Prove selection does not repeat a persistent failure or starve the next file.

Companion implementation review found additional gates. Pass exact owner, branch, member, activity and generation through selection, registration and claim. Advance after held or inaccessible items and retry transient refusals within a durable budget. Preserve the historical unlinked registration repair path and exact expired-drain bindings. Stage the companion with independent retained, spool, task and COM lock paths. Verify separate durable outcomes even when Visio is unavailable or Outlook has no work.

### 2. Source presence and indexing continuation

- [ ] Extend `DeletedSourceRecoveryIntegrationTests` to reproduce guarded absence, uncertain absence, return with the same or changed content, derived/unbound work, Normalise, CanonicalIndex, Embed and Publish, already searchable state, checkpoint mismatch, native uncertainty, restart and concurrent/stale delivery.
- [ ] Change `SqlSourceWorkRetirement` and the owning presence transitions to require positive retirement authority and prevent stale cancellation. Extend `SqlSourceWorkRecovery.Rediscovery` and current registration/recovery paths to bind one valid continuation to the current owner and return proof. Reuse stage validators and the existing outbox and GPU ownership fences. Preserve legacy state when proof is missing.
- [ ] Run focused removal, source deletion, Git recovery, checkpoint and publication integration tests. Measure bounded reads with large unrelated history and zero work for a quiet catalogue.

### 3. Direct journal under a staged IIS identity

- [x] Provision and verify the separate stopped `FluxKnowledge.SourceLifecycle.Staging` site and pool on `127.0.0.1:5184`, restricted staging catalogue and independent I: storage. The user enters the existing account credential in IIS Manager.
- [x] Run model-free out-of-process StagingHost under the user-selected LocalSystem staging identity. The worker returned SID S-1-5-18, SQL readiness passed, a synthetic file was registered through the normal API, and search and cited readback passed with zero journal queries and reads.
- [x] Prove bounded direct journal query and read against an isolated disposable VHDX. The IIS worker matched all three synthetic records, refused a mismatched volume binding with HTTP 409 and passed with the correct binding restored. Automatic journal intake stayed off. Production identity selection remains a separate deployment decision.
- [x] Exercise a synthetic inherited ACL under the isolated LocalSystem worker. It published and passed cited readback with the ACL unchanged.
- [x] Enforce the explicit volume allowlist in the direct reader, qualify the held direct transport separately from the existing helper transport, and identify the IIS identity when direct access fails. Focused endpoint, reader and operator checks passed.
- [x] Exercise the composed held direct endpoint through isolated IIS with one validated disposable VHDX and autonomous hosted services suppressed. The endpoint confirmed direct access and disabled repair, refused forwarded and unheld requests, and the original staging settings were restored byte for byte.
- [ ] Add the reviewed incremental transition and rollback before stopping or removing the existing helper. Verify no repair client is configured, the approved production worker identity can read the four paths, and scheduled helper retirement survives restart.
### 4. Reconciliation and status

- [x] With a controlled clock, cover one non-ancestor gap, repeated signals, restart, a newer generation during a scan, continued weekly scheduling at the original deadline, and file-only access refusals. Add source status/Overview tests for clear completed coverage, outstanding debt and actionable file access.
- [x] Change the owning journal and watcher stores, incremental coordinator and dashboard projection. The normal scanner test reads zero bytes of unchanged content and only the changed file's bytes after a change. The SQL-backed browser test covers desktop and mobile.
- [ ] Compare focused SQL logical reads and representative rendered status latency with the baseline. Release regressions cover paused, disabled and out-of-policy cases. Paired single browser measurements are recorded as observations only.

### 5. Release

- [ ] Get independent implementation review with all red/green and Release evidence. Obtain pre-staging review of the separate database, runtime, ports, identity and task scripts. Run end-to-end fixtures through normal ingestion, publication, search/readback, companion and access workflows.
- [x] Rehearse the additive migration in isolated IIS after an independently reviewed, verified rollback checkpoint. Exercise source removal, same-revision return, scoped search and cited readback through the normal staging APIs.
- [ ] Prepare exact production artifacts and rollback, review incremental updater PlanOnly and supported paired Web, companion and SourceAccess rollout with the higher-model reviewer. Review any migration against the installed schema and bootstrap contracts. Proceed only when all applicable gates pass.
- [ ] Verify installed version and health, reconciliation receipts, companion outcomes, precise ACL refusal or repair, and convergence for the pending cohorts. Update roadmap evidence. Keep the branch and worktree and skip closeout.

The approved live release preflight returned HTTP 200 and found the live IIS pool already running as LocalSystem. Live SQL was at the 86-migration `ScheduleRecursiveOutlookCapture` predecessor. The journal pipe and repair were enabled, with the SourceAccess task running. The typed incremental updater now targets migrations 87–89 and binds the pending application pair to the held journal and scheduled-task transition. The concrete IIS and Task Scheduler rehearsal and the real scheduled desktop workload remain release gates. The preflight made no production changes.

## Remaining release requirements

- [ ] In the source return integration fixture, corrupt the Extract and Normalise receipts separately. Assert one successor under the verified source revision, with the original execution still inspectable and the only new runnable delivery targeting the first invalid stage. Add typed invalid canonical, embedding and publication cases and refusal while native ownership is uncertain.
- [ ] Split current-delivery ownership from stage-output validation in `SqlSourceWorkRecovery.Rediscovery`. On a proven damaged checkpoint, retire only the predecessor under the publication fence, add an immutable successor and copy only the independently verified stage prefix. Admit the one exact successor delivery. Preserve predecessor jobs, attempts, artefacts and receipts, and verify that stale claims, publication and unrelated withdrawals cannot cross the lineage.
- [ ] Migrate source-revision uniqueness to one current execution and audit registration, Visio bindings, projections and retention for historic rows. Verify the upgrade from the 88-migration staging checkpoint and a real successor publication and readback. Obtain independent review of the design, implementation and pre-stage evidence.
- [ ] Qualify the actual `--run-once` desktop entry under a separate interactive Windows test account and accountless Outlook profile against a synthetic PST and document. Bind its independent SQL, source, spool, retained roots and native lock. Verify task invocation, native outputs, durable receipts and failure isolation.
- [ ] Extend the incremental updater with a closed lifecycle-release mode. Bind the exact 86-migration live predecessor, all candidate migrations, both payloads, existing IIS worker identity and helper state. Rehearse transactional schema changes, held direct journal access with unchanged checkpoints, helper retirement and rollback on a separate deployment. Publish only after independent review and live validation of the affected sources.
- [x] Exercise a sealed projection with 34,000 vector rows in disposable SQL. The staged fixture checks root-scoped, bounded comparisons and one eligibility map, the unchanged survivor projection, candidate cleanup, and refusal of a stale or cross-root candidate. Test transient timeout handling separately from index cutover work. The read-only Sophia Knowledge receipt showed `rebuild-index` and a SQL timeout after draining, with no active work remaining. The exact SQL statement was absent from the receipt.
- [x] Check draft authority before source deletion admits a cleanup target. The focused deletion and cutover run passed 40 tests, including foreign and ambiguous empty drafts, foreign unplaced drafts with stale membership, committed replay after staging reclamation, and the 32,001-membership legacy case.
- [x] Qualify source deletion in isolated IIS with a synthetic source.

The migration 89 IIS package was published offline. The rehearsal stopped the isolated staging worker, then automatic approval blocked the combined backup, migration and payload-swap command before execution. The previous app was restarted. Staging returned HTTP 200 for liveness, readiness and its staging endpoint on the migration-88 predecessor. The production database, tasks and app payload were not changed.

The focused Release run passed 35 recovery tests. It covered same-content return, recomputed embedding checksums, digest and record binding for foreign drafts with equal vector counts, exact ownership of zero-vector drafts, actual OOXML-produced UTF-8 text, and safe distinction between confirmed native success and an uncertain historical outcome. Five focused deletion-status render tests passed. The scheduled desktop adapter suite has 117 passing tests. Read-only inspection confirmed an exception in the installed Visio path before Outlook, but does not qualify the candidate under a real scheduled Office session.

After the user renewed approval, the supported StagingHost migration entry upgraded the isolated IIS catalogue from 88 to 89. SQL Server verified the copy-only backup with checksums. IIS switched only the staging root to the new candidate directory, preserving the prior app. The new SQL assembly SHA-256 is `5CC3425EF7C66BEA87AF16E5390583C3AC975014C9ABC99FFD5D6244B46FF68B`. Liveness, readiness and the staging endpoint all returned HTTP 200. A synthetic document published and appeared in scoped search. The ordinary deletion preview and commit reached a terminal success receipt in 2,137 ms, the withdrawn workspace became unavailable for search, and the original file hash was unchanged. An independent staged source remained searchable, and readiness returned HTTP 200 after deletion. The production-bound native cutover still needs its own rehearsal, as does the real scheduled Office companion. No production mutations ran.

The Windows Task Scheduler probe used an on-demand LocalSystem staging task. It observed two explicit starts, disabled and stopped the first run, and confirmed that re-enabling the task did not launch it. The temporary task was then unregistered. A read-only COM probe attached to the running classic Outlook instance and counted six stores without opening any mail item or changing its profile. Higher-model review confirmed the full release rehearsal needs a separate Windows machine or VM with isolated IIS and SQL at migration 86. The shipping updater and companion bind the production port, task names, storage and Visio coordination on the current machine. The real scheduled Outlook workload additionally needs a synthetic profile in a signed-in test session. No separate host or profile is available.

The current interactive Windows account ran two temporary Visio-only tasks using synthetic `.vsdx` files, private staging paths and disposable SQL. The first passed the native COM fixture, explicit command and replay, and registration refusal tests. The second passed the actual scheduled Visio runner test and its non-COM control. It recorded the older item's refusal, selected the next item, extracted it with installed Visio, and queued normalisation. A separate interactive Windows task repeated the scope-limited Outlook session probe and independently returned six stores and zero mail items opened. The temporary tasks were removed after their result receipts. The shipping combined desktop task was outside this qualification.

The user accepted the remaining native rehearsal risks and approved applying the reviewed plan. The production web and companion payloads both use `ed2aaf6b`. SQL reached migration 89 and the updater held the candidate after rejecting a valid lower-camel-case response from the journal probe. The independently reviewed recovery tool `bf288a51` corrected the parser and resumed the original release without changing its plan, payloads or migration. The held live probe returned HTTP 200 and proved direct journal query and read on both approved volumes under LocalSystem. The release reached `Complete`, removed the hold, retired both legacy scheduled helpers, and restored the original companion enablement. Live liveness and readiness returned HTTP 200. Scoped hybrid search returned results in both target sources. The deployment did not resume the previously parked source deletion. Closeout remains deferred.

The first normal post-deployment companion ran at 04:47 Cairo time and exited with result zero. The same invocation recorded `visio-cleanup-unproven` and Outlook `Completed`, proving that the Visio refusal no longer aborts Outlook. The Visio result leaves its existing extraction work fenced and requires native cleanup evidence before replay. Following this run, the dashboard continued to report files pending in both target sources. The deployed release validation did not resume, replay or clear any of those individual items.
