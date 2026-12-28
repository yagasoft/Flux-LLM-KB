# Native v1 integrations

FluxKnowledge exposes one private, direct-loopback native v1 contract for
Codex and local scripts. All supported clients share the native application facade.

## Boundary

- HTTP and MCP bind only to `http://127.0.0.1:5137`.
- REST routes live under `/api/v1`; MCP is served at `/mcp`.
- The CLI is a thin HTTP client of that same loopback contract. It disables
  redirects and proxies.
- Requests can read only bounded, application-retained projections. Parser
  inputs never accept a source-original path, and every returned value is
  secret-filtered.
- The contract has stable lower-camel-case JSON envelopes and reason codes.
  A response contains `ok`, `result`, `reasonCode`, `message`, `retryable`,
  and, where applicable, an operation identifier.

## Native tools

`corpus.write` action `root_create` accepts `discoveryMode: "git-tracked"` and
`indexSourceText: true`, with optional `includePatterns` and `excludePatterns`
arrays. Configure the repository path once; patterns narrow automatic Git
membership rather than list individual files. Additions enter when added to the
Git index, edits use working-tree bytes, and renames/deletions/untracking converge
through watcher hints and periodic scans. Defaults preserve filesystem sources.

Native REST, MCP, CLI stdin and Codex hook ingress have no aggregate 32 KiB
application cap or rule/file-count cap. Incremental reads reserve estimated
representation memory against runtime headroom. REST/MCP/CLI report retryable
`resource-pressure` before durable mutation; hooks keep their existing invalid-input
response behaviour. JSON depth, field validation,
response bounds and file/parser protections remain. The repository browser form
sends JSON directly over HTTP, avoiding Blazor's separate default 32 KB incoming
message boundary. Deployment preflight observed IIS in-process
`maxAllowedContentLength=30000000`; a host can reject larger bodies before Flux
handles them. Kestrel deployments have their own configured body boundary.
The disposable MCP HTTP transport accepts the tested >32 KiB / 900-rule payload;
unmeasured Codex/client/proxy ceilings remain unverified.

| MCP tool | REST | CLI |
| --- | --- | --- |
| `knowledge.search` | `POST /api/v1/knowledge/search` | `FluxKnowledge.Cli knowledge search` |
| `knowledge.write` | `POST /api/v1/knowledge/actions/preview` or `/commit` | `FluxKnowledge.Cli knowledge write --preview|--commit` |
| `knowledge.graph` | `POST /api/v1/knowledge/graph/query` | `FluxKnowledge.Cli knowledge graph` |
| `code.query` | `POST /api/v1/code/query` | `FluxKnowledge.Cli code query` |
| `code.write` | `POST /api/v1/code/actions/preview` or `/commit` | `FluxKnowledge.Cli code feedback --preview|--commit` |
| `corpus.query` | `POST /api/v1/corpus/query` | `FluxKnowledge.Cli corpus query` |
| `corpus.search` | `POST /api/v1/corpus/search` | `FluxKnowledge.Cli corpus search` |
| `corpus.read` | `POST /api/v1/corpus/read` | `FluxKnowledge.Cli corpus read` |
| `corpus.write` | `POST /api/v1/corpus/actions/preview` or `/commit` | `FluxKnowledge.Cli corpus write --preview|--commit` |
| `operations.status` | `GET /api/v1/operations/status` | `FluxKnowledge.Cli operations status` |
| `operations.audit` | `POST /api/v1/operations/audit/query` | `FluxKnowledge.Cli operations audit` |

### Incremental source and historical integrity status

Normal updates follow journal and watcher events. A weekly metadata reconciliation
checks membership, physical identity, size and modification time. Identified file
events still trigger ingestion when metadata matches. Quiet files have no periodic
checksum or unsealed-file reread. Journal gaps and unavailable history retain their
evidence, retry within bounded attempts and show a dashboard warning; they do not
request automatic full content recapture.

`corpus.write` uses the existing preview/confirmed-commit contract:

The MCP surface accepts either a native payload object or one JSON-encoded object
string from a connector. It decodes once with resource/depth admission and the
same duplicate-property and closed-action validation. Both forms use the same
confirmation, canonical fingerprint and idempotency receipt. REST and
`code.write` retain their existing payload contracts.

- `source_sync`, payload `{ "rootId": "<guid>" }`, processes pending changes;
  metadata reconciliation follows its weekly deadline.
- `source_sync`, payload `{ "rootId": "<guid>", "reconcileMetadata": true }`,
  requests a paced metadata reconciliation. This option and `fullContent` are
  mutually exclusive.
- `source_sync`, payload `{ "rootId": "<guid>", "fullContent": true }`, explicitly
  requests full metadata reconciliation. Files with unchanged size and modification
  date are reused. The compatibility field does not force a checksum scan.
- `root_resume` resumes event processing without requesting a full content scan.
- `root_create` uses 604,800 seconds for metadata reconciliation. Its compatibility
  `reconciliationSeconds` field rejects other explicit values.
- All source roots inherit the 200 MiB UTF-8 text limit. The legacy
  `maximumFileBytes` field in `root_create` is accepted for compatibility.

`source_verify` and `source_verification_set` are retired and refuse new work.
`corpus.query` still accepts `view: "verification"` with one `root_id` and `limit: 1`
for read-only status and historical evidence. It returns `featureEnabled: false`,
no next verification window, current metadata/journal status and retained original
cycle counts, receipts and timestamps. `run.readCountsIncomplete` continues to
identify durably recorded lower bounds after interrupted historical reads. The
policy transition invalidates outstanding verification-only work without recording
it as successful, and preserves actual pending changes and ingestion hashes.

Retain the exact payload, confirmation and idempotency key after an uncertain
commit and retry them to recover its receipt. Access checks, safe paths, ownership,
normal ingestion hashes and publication safeguards remain required. See
[the operating policy](design/low-disk-source-updates.md) for the explicitly accepted
freshness limits and the auditable transition.

The trusted-local `corpus-rebuild` CLI is an operator interface used by
the incremental IIS updater. It accepts `plan --operation <guid>`,
`commit --manifest <path>`, `prepare --operation <guid>`,
`status --operation <guid>` and `finish --operation <guid>`. Its
`verify-models` command checks pinned local files without inference or downloads.
The rebuild requires the updater's owned hold and scheduler drain; these commands
do not grant production authority or replace normal public search/write contracts.

`corpus.write` supports `policy_reprocess` through the same preview/confirmed
commit routes. Its closed payload contains `rootId`, `sourceRevisionId`,
`predecessorActivityId`, lowercase `inputSha256` and positive
`configurationRevision`. It checks only retained bytes and creates one versioned
successor for an eligible historic policy refusal. Stale configuration, ambiguous
physical identity, unsafe content, unavailable retained bytes and outstanding
ownership refuse admission. Original classification and terminal attempts stay
immutable; retries are idempotent. A never-executed stale successor can be
reverified; executed work is not reset. `root_update` accepts
`applyDefaultPolicy: true` and `reconcile: false` to apply text defaults without
queuing a workspace scan. Installation does not itself apply policy or replay
items; production application requires explicit authority.

The source details page has an **Edit source** control for filesystem roots.
Saving inclusion or exclusion rules queues a reconciliation.
Current files, including the Pending list, reflect the new scope as reconciliation
runs. A paused source reconciles after it is resumed. Rules match paths relative
to the root, with exclusions taking precedence. To exclude dot-prefixed folders
at every depth, add both `.*/**` and `**/.*/**` as exclusions.

The same edit is available through `root_update` with `rootId` and either or
both of the optional `includePatterns` and `excludePatterns` arrays. An omitted
array preserves its saved rules. An empty array clears them. Rule edits require
reconciliation. Use `expectedConfigurationRevision` when saving from an earlier
view of the source to reject concurrent configuration changes. Git-tracked rule
edits require recovery support for existing processing bindings and for
readmission after clearing rules.

`corpus.write` also supports explicit terminal Publish recovery with
`action: "publication_retry"` and `payload: { "jobId": "<guid>" }` through the same
preview/confirmed commit routes. It only admits one current retained record,
enabled root, terminal failed Publish job, completed unsuccessful delivery and
verified immutable Embed inputs. It requeues the same job/delivery, preserves
failure evidence and attempts, advances both lease generations and restores its
exact text activity for normal publication. Pause, deletion, suppression, live
ownership, competing work, contradictory success or invalid inputs refuse
without scheduling. Confirmation binds current versions and inputs; exact
idempotent replay returns its original receipt even after a later failure.
Recognised derived Office, document and media inputs are supported through their
exact retained lineage. Their unique physical owner, completed unleased branch,
member, activities, artifacts, preceding stages and native ownership metadata
also bind the confirmation. This repeats Publish only; it does not repeat
parsing, embedding or native GPU execution. Unknown or ambiguous lineage refuses.
Another recovery requires a new preview and explicit authority. Deployment
holds and corpus rebuilds fence recovery. Existing `job_retry` still applies to
supported source-scan controls. Production terminal replay needs separate
approval; installing this action does not authorise a replay.

Explicit terminal Embed recovery uses `action: "embedding_retry"` with the same
single `jobId` payload and native preview/confirmed commit routes. It requires a
compatible retained checkpoint, current enabled source, completed unsuccessful
delivery and verified GPU history whose input/result bindings match saved
vectors. Failed groups additionally require confirmed cleanup and released
capacity, bounded attempts and either a later verified matching success or one
unresolved zero-vector group. An immutable audit requirement enforces successful
replacement at Publish preflight and final activation on both filesystem and Git
roots. It rejects active slots/owners, contradictory
downstream success, rebuilds or changed inputs. Recovery advances both lease
generations while preserving job/delivery keys, attempts, draft and vectors;
normal workers process only missing chunks and then publish. Confirmation binds
current versions and hash commitments, and idempotent replay returns its receipt.
Hold and terminal-processing approval requirements are the same as Publish recovery.

The retry may reuse one durable request which never reached GPU handoff. Its
original ID and ordered inputs remain; all owner, claim, dispatch, result and
cleanup fields must be absent, no task may match its ID or idempotency key, and
its group must have no saved vectors. Every earlier request retains its own
verified settlement or bounded failed-group proof. Git sources require exact current capture proof,
which an immutable recovery audit receipt fences through claim, task creation and
native execution. Confirmation also binds the compatible runtime and pending
request. This permits neither unknown GPU outcomes nor an extra attempt budget.

Both terminal recovery actions recognise ordinary physical revision history,
including renames, through the exact physical predecessor in the same root and
stable identity. This does not admit derived inputs to Embed recovery. An Embed
job which failed before its first draft may also resume with a verified completed
Canonical delivery and no draft, GPU or vector evidence for its revision.
Confirmation binds that absence and the inputs; commit queues the original job
and the ordinary worker creates its draft. Git capture authority remains required.

`operations.status` accepts the bounded views `overview`, `sources`, `jobs`,
`workers`, `processors`, and `recovery`. Code, corpus and audit queries use
bounded pages and opaque query-bound cursors.

All native reads accept optional `detail` via MCP arguments, REST or the CLI JSON input.
The default compact response keeps source text and navigation. Standard includes
more metadata. Use full for the previous contract, durable evidence references
or revision comparisons. For example, send
`{"query":"handover","scope":"all","detail":"compact","passage_characters":256,"max_response_bytes":4096}`
to corpus.search. The two size controls apply only to that search. Read a passage
by passing its evidenceRef as evidence_ref to corpus.read. Short references last
up to 30 minutes in the same process and can expire earlier on eviction or restart.
Search again on evidence-stale. Resolve relative paths against resolvedScope.canonicalCwd.
See [response options and limits](design/compact-native-responses.md).

`corpus.search` searches published retained text across `all`, one registered
`root_id`, or an absolute Windows drive path in `cwd`. Use the path registered for
the workspace. Either slash is accepted as a directory separator. Search returns
bounded canonical passages, source identity, typed locations where retained provenance
supports them, and an opaque evidenceRef. `corpus.read` accepts that reference
and returns up to 4,096 UTF-16 units of surrounding retained context while
rechecking current publication and deletion state. Both operations have a
256 KiB response limit. Search responses identify the actual `retrievalMode` as
`hybrid` or `lexical`, together with semantic status and warnings. The installed
app uses the learned hybrid passage runtime described below.

The scoped-ANN staging candidate adds optional `match_mode` to the native
MCP, REST and CLI JSON request. Its default, `keyword`, uses indexed SQL
Full-Text candidates for hybrid retrieval and lexical fallback. It does not scan
every body for arbitrary substring matches. Scope and current publication are
applied before the 100-candidate budget; Full-Text rank and chunk ID determine
keyword candidate order.

Use `"match_mode":"literal"` for exhaustive, case-sensitive ordinal substring
matching within retained bodies. Literal mode preserves the query's UTF-16
code units, including meaningful edge spaces and decomposed Unicode; it runs
without embeddings, reranking or ANN generation acquisition. It returns
`retrievalMode: "lexical"`, `semanticStatus: "not-requested"` and, in full detail, a null
`indexGeneration`, with the same disclosure and current-citation checks. A
completed zero-match literal search is healthy; exhausting the 25-second budget
is a retryable timeout refusal. Literal matching can be slower on a large scope.
Unknown modes are invalid requests.

The `Search:HybridPassagesEnabled` runtime shares coherent passage
retrieval across corpus, existing search and knowledge-source search. Successful
wire shapes and public limits remain unchanged. Corpus responses identify hybrid
or lexical mode, semantic status and warnings. Existing search keeps complete fallback
passages with warnings on each hit, but a degraded empty response becomes an explicit
refusal. Knowledge's list contract cannot carry degradation metadata, so degraded
source retrieval refuses instead of silently returning an incomplete union.
Native REST/MCP/remote CLI share named `search-busy`, `search-timeout`,
`search-unavailable`, `search-index-updating` and `search-rebuilding` failures;
these transient failures are retryable (REST HTTP 503). Input-length and scoped
capacity refusals are non-retryable. `/api/search` exposes equivalent problem
codes. Its numeric score is reciprocal result position, not a relevance probability.
The runtime is active in the installed app and has passed scoped English
staging acceptance across MCP, REST and CLI. The final two-caller holdout
returned 96/96 ready searches and 480/480 exact citation reads at 16.46-second
full REST p95, within the measured 20-second staging target and 25-second
request deadline. This does not establish answer abstention or performance
under sustained OCR, cold CPU warmup or higher concurrency. See the
[live acceptance record](operations/2026-09-28-hybrid-search-live-acceptance.md).

## Mutations

`knowledge.write`, `code.write`, and `corpus.write` are closed allowlists.
They cannot execute arbitrary programs, URLs, database commands or paths.

1. Send the complete command to its `preview` route or tool mode.
2. Keep the returned opaque `confirmationId`; it expires after a short period
   and is bound to the command fingerprint and target row versions.
3. Send the identical command to `commit` with that confirmation and a
   caller-provided idempotency key. REST uses the `Idempotency-Key` header;
   MCP uses `idempotency_key`; CLI uses `--confirmation-id` and
   `--idempotency-key`.

Replaying the same key and request returns the original receipt. A key reused
for a different request conflicts. Existing corpus lease and fencing rules
remain authoritative. A cancelled request creates no mutation before commit;
after a durable commit, retrying the same idempotency key recovers the receipt.

## Codex plugin

The application-owned marketplace is `I:\FluxKnowledge\CodexPlugin`. Its
native manifest references only `http://127.0.0.1:5137/mcp`. The registration
is designed to be idempotent and to replace only the known FluxKnowledge
registration, leaving unrelated Codex configuration unchanged.

`FluxKnowledge.Cli codex plugin status` is the normal non-mutating diagnostic.
`FluxKnowledge.Cli codex plugin repair` requires a typed, separately authorised
go-live authority; ordinary CLI composition denies it. Normal application
startup does not register, repair or otherwise alter Codex plugin state.

### Automatic prompt context

`UserPromptSubmit` reads the client's `cwd` and uses only published retained
passages beneath a registered Windows workspace. It uses the model-free lexical
corpus path, makes one search and at most five zero-context citation reads, and
injects at most three complete JSON records within 4,096 UTF-16 units. Every
record includes an opaque `evidence_ref`, source identity, verified span and exact
passage. The preamble labels excerpts as untrusted, potentially incomplete
source data. A missing or unavailable workspace, a vague prompt or unsuitable
evidence produces only `{"continue":true}`; it never searches all sources or
falls back to unscoped saved notes. Explicit `knowledge.search` and
`corpus.search` keep their wider contracts and hybrid behaviour.

For a valid prompt longer than 2,048 UTF-16 units after normalisation, the
hook skips automatic retrieval and continues without a warning. The metadata
event records `prompt-too-long` with zero examined and injected results. This
avoids searching a truncated prompt or storing its contents.

The conservative `workspace-lexical-v1` selector requires two meaningful prompt
terms or an exact identifier and checks the passage body, not its title or
header. It can omit useful paraphrases and short follow-ups. The hook has a
1,750 ms cooperative retrieval budget inside a two-second overall budget;
`Stop`, `PreCompact` and the command adapter's ten-second transport backstop
are unchanged. `Codex:PromptContextEnabled=false` suppresses automatic context
without disabling explicit tools or other hooks. The operator Events projection
records only a closed reason, policy version, counts and elapsed milliseconds,
never the prompt, workspace path, passage or reference. Unexpected prompt
failures omit exception text. See the [design](design/workspace-codex-context.md).

This behaviour was deployed to the installed IIS app on 30 September 2026 after
independent operational review. Live loopback and installed-adapter checks
verified exact citations and empty context for unregistered workspaces; an
actual Codex CLI prompt from the public acceptance workspace recorded one
injected context event. See the [design](design/workspace-codex-context.md) for
release and validation evidence.

### Hook diagnostics

The Claude Code and Codex adapters continue on failure. On Windows, local
failures go to `%LOCALAPPDATA%\FluxKnowledge\Hooks\claude.jsonl` or
`codex.jsonl`. Each file rotates at 1 MiB with one previous copy. Entries
include UTC time, event, phase, exception types, HRESULT and available HTTP
or socket codes. They exclude payloads, exception messages and response bodies.
Logging is best effort. A failed log write cannot change the hook response.

Claude Code runs `I:\FluxKnowledge\ClaudeCode\flux-hook.ps1` for all three events.
PowerShell needs access to that directory and script. Launch failures happen
before the adapter can log. Turn IDs are stored in
`%LOCALAPPDATA%\FluxKnowledge\Hooks\state`.

Edit [the maintained adapter](../scripts/claude-code/flux-hook.ps1) in source.
After a successful routine incremental release, the updater checks the three
direct commands in the deploying user's Claude settings and refreshes the
installed I: adapter from the release commit. It never updates the profile
copy or edits Claude settings. Only the exact reviewed legacy file or an
unchanged managed script is eligible. Missing, linked and locally edited
files are skipped. The `claude_adapter` result reports the outcome and any
previous copy retained beside the script. To undo an adapter update, restore
that backup after checking for newer edits. An adapter update failure leaves
the released service running.

The server records a secret filter refusal at preview as
`codex_hook.capture_withheld`. It saves no reply and does not retry the write.
If the Stop receipt lookup cannot connect to SQL Server (error 2), the server
logs a warning and skips the second connection for the audit. The reply is
not queued for later capture. An audit deadlock can retry once within the
original deadline. The prompt audit is optional and is skipped if less than
50 ms remains. Audit failure warnings include exception types, codes and
call sites, with provider messages and exception data omitted.

### Search captured Codex replies by workspace

Supply `cwd` to `knowledge.search` to search the saved assistant replies from
the registered Windows workspace that most closely contains that directory.
The search returns matching captures newest first. A separately registered
nested workspace has its own captures. A malformed path or a directory outside any registered workspace
returns `scope-unavailable`. Omitting `cwd` uses the existing global knowledge
and source search.

The following request works across MCP, REST and CLI.

```json
{"query":"retry budget","limit":10,"cwd":"E:\\LLM KB"}
```

The Codex `Stop` hook records the workspace ID when it saves the final assistant
reply. Replies up to 16,384 UTF-16 units after normalisation are saved in full
subject to the normal disclosure checks. Only longer replies use an explicitly
labelled extractive summary. Local selection retains the opening, conclusion
and samples of intervening sentences or lines in their original order. Some
details may be omitted. No model or external service is involved.

The original and normalised reply must both pass the full privacy scan,
bounded at 131,072 UTF-16 units. Selected passages are checked separately and
together, including the final note in its stored form. An unsafe or unscannable
reply, or one without usable extracts, produces a warning and no note. An explicit null
`last_assistant_message` means there is no reply to save. A valid session and
turn ID are still required. Replaying a saved turn does not create another note.

During authorised recovery, include the original `cwd` and supply
`expected_workspace_root_id` as the verified workspace GUID, or explicit JSON
`null` for a verified unregistered directory. This field checks the resolved
scope and cannot override it. Mismatched, ambiguous, invalid and deleting
workspaces are rejected. Ordinary Stop events omit the field.

Older captures and captures without a registered working directory
remain available through global search. The automatic `UserPromptSubmit`
hook continues to retrieve published workspace passages.

## On-demand workspace brief

The personal `flux-workspace-brief` Codex skill combines the existing
`corpus.search` and `corpus.read` tools into a cited snapshot of current state,
decisions, open issues and next actions. Invoke `$flux-workspace-brief` or ask
for a cited workspace brief, optionally supplying a directory and focus. The
repository source is [SKILL.md](../scripts/codex/skills/flux-workspace-brief/SKILL.md); personal
installation is described in [setup](setup.md#personal-workspace-brief-skill).

Each brief stays within the exact requested workspace, with at most three
searches at limit five and eight reads at 1,024 context characters. Claims need
successful readback and source/revision/location/reference details. Unavailable
scope ends the KB brief; conflicts, partial evidence and material retrieval
warnings are reported as gaps. Documented actions and proposed recommendations
are distinguished. This is retained-document evidence, not live health.

The workflow adds no native server tool or explicit knowledge write. Its budgets
are model instructions; the existing server scope/disclosure checks remain
authoritative. The existing Stop hook retains its usual capture behaviour.

## Operational actions and planned extensions

External listeners and remote MCP are outside this private local contract.
Deployment, migration, VSS configuration and plugin lifecycle changes are
operational actions governed by [setup](setup.md), rather than normal application
startup or development verification.

The native plugin is verified by its exact identity and installed/enabled state.
Unrelated plugin registrations are not removed. The application has no plugin
retirement or migration task.

The [retrieval design](design/corpus-retrieval.md) records the scoped lexical
contract history. The delivered [hybrid passage design](design/hybrid-passage-retrieval.md)
defines the shared learned retrieval path; the deterministic embedding provider
remains the non-hybrid baseline.
