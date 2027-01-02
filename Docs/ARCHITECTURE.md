# Legate Architecture

Legate is an agent harness: a durable Akka.NET runtime for tool-using AI
agents, packaged as a set of .NET libraries a host registers with
`AddLegate(...)`. This document is the normative description of the model,
the package boundaries, and the rules that keep them apart. It describes the
target: `Docs/known-limitations.md` lists what the current version does not do
yet. Implementation conventions live in `Docs/agents/code-rules.md`.

## Core model

| Concept | Meaning |
|---|---|
| **Agent** | A definition: model config, system prompt, tool set, skills, sub-agents, permission defaults, package source. |
| **Session** | A conversation with one agent (switchable per turn). Has an id, tenant, title, state, transcript, inbox, and a workspace binding. Lives until closed or expired. |
| **UserMessage** | What the user sent: a list of parts (`Microsoft.Extensions.AI.AIContent`: text, file, image). The only thing that starts a turn. Journaled before it is acted on. |
| **Reply** | The host's answer to something the agent is waiting on: a `PermissionDecision` or a `QuestionAnswer`. Resumes a suspended turn; never starts one. |
| **Turn** | One run of the ReAct loop triggered by a `UserMessage`. Ends when the model stops calling tools, the host aborts, or the budget runs out; suspends while waiting on a reply. The lease and claim unit. |
| **SessionEvent** | Fine-grained, ordered, journaled stream out of a session (`TurnStarted`, `TextDelta`, `ToolCallStarted`, `PermissionRequested`, `TurnCompleted`, ...). Hosts render these. |
| **SessionCell** | The coarse transcript (user, assistant, tool call, tool result, system), derived from events, kept for replay and UI. |

Session state machine: `Idle -> Running -> (Idle | WaitingForInput | Closed)`.

### Global session identity and tenant routing

`SessionId` is globally unique in the shared store. It is not allocated from
tenant-local sequences, and no tenant-local session id may be substituted for
it. Relational stores retain tenant-qualified keys, indexes, and migration
history for isolation and query locality, while the session identity remains
globally unique. Existing relational keys and landed migrations are retained;
future changes are additive migrations only.

The cluster entity key is the canonical tenant-qualified address:

```text
s2.<base64url(UTF-8 tenant.Value)>.<canonical ULID SessionId>
```

The `s2` prefix identifies the addressing format. The shard schema stamp is
`2.<hash version>.<shard count>`. The tenant segment uses unpadded
base64url with strict UTF-8, and the session segment is canonical ULID text.
The tenant in this address is trusted host binding metadata, not a
caller-selected routing hint. Authentication and authorization decide whether
the caller may use a tenant; routing does not grant that permission.

A receiving node performs complete admission before actor activation. It
validates the address, carried scope, operation, and corresponding host
binding, then performs a non-activating durable existence probe. A rejected
scope throws `SessionScopeRejectedException` with one stable reason:
`InvalidScope`, `AddressMismatch`, `ScopeUnavailable`, `ResponseMismatch`,
`UnsupportedOperation`, or `NodeStopping`. The probe and all rejection paths
are non-mutating and do not manufacture claim authority. The node must have
the full dependency closure for every declared binding even when it only
receives traffic for that tenant.

### Host-owned execution bindings

`SessionHostBinding` is an immutable, sealed descriptor containing a trusted
`TenantId` and `Func<IServiceProvider, IServiceProvider>`. Register it on the
node root with `AddLegateSessionBinding`. The callback returns an existing,
host-owned, long-lived singleton provider graph exactly once during node
initialization.
It must not call `BuildServiceProvider` or create scopes or resources. An
explicit descriptor may return the node root when that root supplies the
tenant's complete execution graph. Legate borrows external providers and
never disposes them. The callback
runs before actor traffic, and the bound `Client` is published only after
successful startup. Reading `Client` before startup succeeds is a read-only
lazy access that throws. Binding and facade assembly perform no lazy writes.

Each binding provider must register `SessionClientOptions` with the same
tenant, `ILlmProvider`, `ISessionStore` implementing
`ISessionAbortControlStore`, compatible `ISessionSettlementStore` (explicit or
implemented by that store), `ISessionEventStore`, `IWorkspaceRuntime`, and
the tenant's tools, permission policy, model policy, and other execution
dependencies. Without an `IChatClient`, Legate creates one from the providers
for each model that an agent names. A registered `IChatClient` serves every
agent, unless a `Func<ModelReference, IChatClient>` is registered as well. Explicit bindings suppress the default binding. The default
self-binding is used only when there are no explicit bindings and the host
has supplied the complete execution dependency set. A receiving-only node may
therefore have a root container with only routing and cluster dependencies.

The root provider is never an execution fallback for a declared tenant. The
host owns construction and lifetime of each independent tenant provider, and
the tenant option must equal the binding tenant. The context assembler does
not resolve or start unrelated `IHostedService` implementations; other tenant
workers and administrative services remain the host's responsibility.

Bindings and their options are frozen after initialization. A running node
cannot retarget a descriptor, add or remove bindings, replace providers, or
reuse a descriptor on another node lifetime. A restarted node gets fresh
binding descriptors. `SessionHostBinding` is ordinary ownership for the root
self-binding, so shutdown must not double-dispose it.

`ISessionClientFactory.GetClient(tenant)` reads the initialized registry without
building providers or scopes. It fails before startup, for undeclared tenants and
once admission closes. ASP.NET Core middleware uses this factory to install an
immutable request feature for scoped `SessionClient`. Runtime dispatcher/schedule
workers use initialized graph-local context clients and private frozen inputs,
not request services or a receiving-only node's root execution defaults.

Preparation copies runtime/client options before validation, finalizing default
model priority as facade, Llm, usable sole-provider default, then legacy fallback.
Host-owned options are never normalized in place. Composition validators registered
with `AddExecutionValidation` run read-only once per graph with actual node mode,
before any assembly/publication. Compatibility is atomic wiring, not evidence of
backend sharing or durability. The ASP.NET adapter refuses its implicit ephemeral
pair/workspace in cluster mode but accepts explicitly chosen compatible providers.

The authoritative dispatcher independently discovers Running/current-turn keys
with finite keyset continuation, retaining progress between bounded wake passes so
front-of-list live owners cannot starve later candidates. Existing Running slots
do not consume new-work admission twice. Discovery validates tenant/lifecycle/
control/completion routing and sends the existing check-inbox command. Only the
execution factory and `TryRecoverControlTarget` mint fresh authority for the exact
unstopped target after expiry. No recovery reset, bootstrap takeover, protocol or
schema change grants authority; losing owners remain fenced. Stops and
terminal-pending barriers remain refused and early lease refusals retry later.

This is the intended C# composition shape. The host constructs the independent
providers before registering the node bindings, and keeps ownership of them:

```csharp
static async Task<IHost> StartNodeAsync(
    IServiceProvider tenantAProvider,
    IServiceProvider tenantBProvider)
{
    var tenantA = TenantId.Create("tenant-a");
    var tenantB = TenantId.Create("tenant-b");

    var descriptorA = new SessionHostBinding(
        tenantA,
        new Func<IServiceProvider, IServiceProvider>(_ => tenantAProvider));
    var descriptorB = new SessionHostBinding(
        tenantB,
        new Func<IServiceProvider, IServiceProvider>(_ => tenantBProvider));

    var builder = Host.CreateApplicationBuilder();
    builder.Services.AddLegate();
    builder.Services.AddLegateSessionBinding(descriptorA);
    builder.Services.AddLegateSessionBinding(descriptorB);

    // The host builds the node from node plus its cluster and routing
    // services. The tenant providers were already built by the host and
    // contain the complete dependency closure described above.
    var host = builder.Build();
    await host.StartAsync();
    SessionClient tenantAClient = descriptorA.Client;
    // The caller retains host and the borrowed providers, stops host before
    // disposing the providers, and can use tenantAClient while host is live.
    return host;
}
```

The host must stop and drain the node, quiesce actors and subscriptions, and
only then dispose each borrowed provider exactly once. A stop timeout is not
quiescence: retain providers until completion or process exit. Stop closes
admission and detaches node subscriptions. The host later disposes each
provider-owned event bus; its static journal hook detaches idempotently. Do not
re-register borrowed disposables in the node container.

There is no job type. A headless run is a session opened with `AutoClose`,
an `AllowAll` permission policy, an optional completion destination id
registered on every participating host, and optionally
`Outcome = Structured` (which gives the agent `finish`/`fail` tools).
Settlement snapshots the destination id into the completion outbox; a
durable redriver resolves the row's snapshot on the delivery host, awaits
receiver acknowledgement, then marks delivered under the same fenced
owner. At-least-once delivery: receivers deduplicate on the stable
idempotency key.

### Client API

| Area | Members |
|---|---|
| Sessions | `OpenSession`, `ResumeSession`, `GetSession`, `ListSessions`, `Close`, `Fork`, `SetAgent` |
| Prompting | `Prompt(sessionId, UserMessage, DeliveryMode)` where `DeliveryMode` is `Queue`, `Inject`, or `Interrupt`, returning `AcceptedOperation` |
| Replying | `Reply(sessionId, Reply)` returning `AcceptedOperation` |
| Observation | `GetOperationResultAsync(AcceptedOperation)` returning `OperationResult` with `OperationStatus`, `WaitForOperationAsync(AcceptedOperation, bound)` waiting for the committed terminal observation |
| Control | `Abort`, `Compact` |
| Reading | `ReadTranscript`, `ReadEvents(fromSequence)`, `Subscribe(sessionId, fromSequence)` as `IAsyncEnumerable<SessionEvent>` |
| Sugar | `PromptAndWait` extension returning `TurnResult` |

### Accepted-operation receipts and authoritative result lookup

Every accepted `Prompt` (all `DeliveryMode`) and `Reply` returns an
`AcceptedOperation` receipt: the session id, the immutable per-session
inbox `Position`, the durable `OperationId` (`InboxEntry.TurnId` stamped
at accept for user messages; the default sentinel for reply entries and
legacy rows), the `OperationKind` (`Queue`, `Inject`, `Interrupt`,
`Reply`), and the accept timestamp. Rejected input throws and returns
nothing claiming acceptance. Concurrent accepted inputs carry distinct
positions and are distinguishable.

Correlation semantics: `Queue` acts on the message once the running turn
finishes; `Inject` folds into the running turn at its next iteration
boundary and never promises an independent turn; `Interrupt` pre-empts
the running turn (settled as `Aborted` under `ExplicitAbort`) and is
never confused with the displaced turn or following queued work; `Reply`
resumes the suspended real turn with attempt+1 and never starts one.
Acceptance is not execution: it promises neither start nor success.

`GetOperationResultAsync` observes one receipt behind a tenant-scoped
lookup over the single authoritative `execution_settlements` row for
`(tenant, session, position)`. `Pending` means accepted with no
committed winner yet (with the associated real turn when known);
`Terminal` carries the committed winning `TurnResult` (success, failure,
or abort, including setup failure after acceptance); `Unknown` means the
session entry is missing or mismatched in this tenant; `Unavailable`
means storage failed and is never terminal. Unknown sessions (including
other-tenant sessions) throw `SessionNotFoundException`, so receipt
possession grants neither access nor turn ownership. Stale or losing
reports never replace the committed winner.

Availability and retention: committed success, failure, and abort
outcomes stay available to late and separate-process readers after
restart for the documented bounded retention window, including sinkless
sessions. Completion delivery or outbox cleanup never destroys the
observation record early. Retention is bounded, never permanent, and no
outcome is reconstructed from incomplete journal history. Unsupported
providers fail fast before accepting work that needs durable
observation, with no process-local or unfenced fallback. Unsupported old
formats reject with `CompletionRoutingException`
(`UnsupportedFormat`) and a clean-start requirement.

### Receipt-bound waits

Every wait identifies its operation by the receipt's immutable inbox
position and resolves from the same authoritative
`execution_settlements` row as `GetOperationResultAsync`, so concurrent
observers cannot steal one another's results and multiple observers of
one operation obtain the same committed outcome. `WaitForOperationAsync`
takes the receipt and a bound and returns the terminal `OperationResult`;
`PromptAndWait` prompts over `Queue` delivery and then observes that
prompt's receipt the same way, returning the winning `TurnResult`.

No registration before prompting is required: completion before
subscription resolves on the first durable read, completion racing
subscription converges on a live settlement hint plus re-read, and late,
reconnected, restarted, and separate-process observers poll the same
durable truth within the retention window. The live hint only wakes the
observer; it never carries a verdict, and waits never manufacture
settlement.

Cancelling a wait or lapsing its bound abandons only that observation:
the turn keeps running, the result is never consumed, another observer is
never cancelled, and a later wait for the same receipt remains valid. A
settlement that already won still returns after cancellation. Suspension
on a permission request surfaces as the typed approval exception instead
of settling. Explicit abort stays on `Abort`. The legacy
`WaitForSettleAsync` companion (wait for the next settle without a
receipt) remains for interactive hosts that queue the wait before
prompting; prefer receipt-bound waits everywhere else.

### Turn lifecycle

Targeted host abort is a durable control-intent API, not terminal settlement.
See [Stop a turn](aborting.md) for how a host uses it.

1. The host prompts. The message is appended to the session inbox in
   `ISessionStore` and the dispatcher wakes the session entity (a sharded
   entity in cluster mode, a local child actor in single-node mode).
2. The session actor claims the turn under a lease, renews it on a heartbeat,
   and fences every side effect with the claim token. On restart it replays
   the journal and resumes or fails the interrupted turn according to policy.
3. It binds the workspace through `IWorkspaceRuntime`, loads the agent
   package (`AGENTS.md`, `.agents/skills/*/SKILL.md`, `.agents/agents/*/AGENT.md`),
   and builds an `IChatClient` wrapped by the LLM coordinator (rate limiting,
   queueing, cooldowns, optional distributed admission) and the model policy.
4. It assembles tools: built-ins (file, exec, skill, task, `ask_user`), custom
   HTTP tools, and every `IToolSource`. Each call passes `IPermissionPolicy`.
5. It runs the ReAct loop, emitting events to the journal and live subscribers,
   folding injected messages in at iteration boundaries.
6. It checkpoints usage, settles the turn, and returns the session to `Idle`
   or `WaitingForInput`; `AutoClose` sessions close and notify the completion
   sink with at-least-once delivery.

### Unsupported old data versus supported crash recovery

`SessionOptions.FormatVersion` (current: `1`) is the single supported-format
gate. `SessionOptionsPersistence.Deserialize`/`ValidatePersistence` reject
anything else with `CompletionRoutingException` carrying
`CompletionRoutingReason.UnsupportedFormat`, whose message is secret-free and
points at a clean start. The gate runs before execution or further work on
every open/resume/recovery path: the session client (`OpenSession`, `Prompt`,
`Reply`, `SetAgent`, `Compact`, `Fork`, `PromptAndWait`), the dispatcher
sweeps (unsupported sessions are skipped, never dispatched), the actor
activation chain (which mints no claim), and the store deserializers.

Rejection is fail-closed and non-destructive: it consumes no inbox input,
rebinds no sink or agent, manufactures no turn identities, conversation,
usage, or results, and writes nothing to the journal. Repeated rejection and
competing opens leave the old rows untouched, and the losing side of a claim
race observes zero effects. Clean start is an explicit host/user choice made
with fresh supported persistence; the runtime never deletes or resets local
databases and never rewrites old records into the new format. New shared
schema migrations stay additive and UTC-versioned; schema evolution does not
imply support for old session payloads.

Supported current-format crash recovery keeps the store-first inbox with
atomic claim-fenced terminal settlement: reopening retains actual accepted
inbox work in order, the recorded turn and ownership identity, suspension,
and committed settlement. Already-settled work is never re-executed or
re-settled, and later accepted work stays durable and ordered. Absent journal
evidence is never treated as proof that an external effect did not happen:
uncertain execution fails closed with an explicit diagnostic (the
`OnCrashResume.FailAttempt` terminal or a fenced return to `Idle`) instead
of automatic unsafe replay or invented historical outcomes. There is no
exactly-once remote-effect guarantee and no new host privilege.

### Idle authority versus execution authority

Idle and host-control writes (on-demand compaction of an `Idle` session,
agent rebinds, fork-prefix copies, and other host operations with no turn
in flight) carry host authority, never a fabricated executing turn.
`ISessionEventStore.AppendHostEvents` appends them under the caller's host
permissions with a store-side lifecycle fence: the write lands only when
the session still carries exactly the `UpdatedAt` version stamp the caller
read and is not `Closed`. A moved version rejects as `staleLifecycle` and
a `Closed` session as `sessionClosed`, both with zero writes; a successful
append bumps `UpdatedAt`, so concurrent idle writers serialize and the
loser observes the rejection. Fresh idle writes carry the default
(unstamped) `TurnId` sentinel on the existing event subtypes (no new
subtypes, no new id field, no `SessionClosedEvent` invention); history
copies (fork prefixes) preserve their original `TurnId`s. The host path
cannot claim a turn, consume inbox input, or settle one, so stale execution
cannot borrow it to consume winner input, alter lifecycle or agent, or
close the session.

Execution writes fence on per-turn drain claims (`Append` under the turn
claim token) while attributing to the real durable turn: every accepted user
message carries a stable `TurnId` stamped at accept on its `InboxEntry`, and
`ClaimNextTurn` claims under that stamped identity (never a fresh synthetic
bootstrap), so distinct queued entries yield distinct durable `TurnId`s.
No ambient claim is minted at activation and no synthetic input exists:
an empty inbox leaves the session suspended, and each drained real entry
claims its own turn at the drain with the token adopted into the journal
cell. `Session.CurrentTurnId` plus the turn row own execution, suspension,
resume, restart, takeover, and settlement through the existing claim-token
fence with the #363 committed outcome; execution journal events carry the
real `TurnId`. Reply entries carry the default sentinel and resume the
suspended real turn with attempt+1, never starting one. Crash-path terminal
writes for interrupted turns stay claim-fenced for the same reason: only
the token proves the writer is no takeover loser. Suspension is not idle
authority: a suspended turn still owns the history, so on-demand compaction
no-ops while waiting for input. Crash recovery renews genuine authority
for the interrupted entry through control-target recovery (#374) instead
of re-priming; an Idle row with an empty inbox and an unterminated marker
stays quiet with the turn preserved until the dispatcher's orphan sweep
settles it.

### Store contracts

`ISessionStore` is the durable store contract the Postgres, SQLite, and
in-memory implementations implement: session CRUD with tenant-scoped list
paging (`SessionPage`), the session inbox in front of the turn queue
(`AppendInboxMessage`, `ReadPendingInbox`, `MarkInboxConsumed`, with the
`InboxEntry` envelope carrying a `UserMessage` or a `Reply` plus its
`DeliveryMode` and its stable real-turn `TurnId`), turn claims under a lease,
dispatch candidates, and the capacity count queries. Every method takes the
`TenantId` the data belongs to; isolation across tenants is enforced in the
stores, not only in the host.

- **Atomicity.** Inbox append, `ClaimNextTurn`, `RenewClaim` /
  `ObserveAndRenewClaim`, `CheckpointUsage`, `SettleTurn`, and
  `UpdateSessionState` must be atomic: each lands in one transaction, so a
  reader never observes a half-applied step. `ClaimNextTurn` in particular
  hands a turn to exactly one caller bound to the accepted entry's durable
  real-turn identity; a loser observes no claimable turn, never a double
  claim, and distinct queued entries never share an identity.
- **Fencing.** The claim token lives on `TurnClaim` (with its owner, expiry,
  and attempt) and nowhere else; it is opaque: stores mint it, callers carry
  it verbatim, nothing parses it. Every side effect on behalf of a turn
  (checkpoint, settle, abort, and every tool call or journal write the
  runtime performs after claiming) verifies the token at the last moment. A
  correlation id is evidence, not authority. A stale token must never
  produce an effect: `CheckpointUsage`, `SettleTurn`, and `AbortTurn`
  return the lost/rejected outcomes instead of acting.
- **Results, not exceptions, for lease states.** Lease states
  (`TurnLeaseState`: held, renewed, lost, expiring, missing) and settlement
  outcomes (`TurnSettlement`: settled, already settled, rejected stale) are
  result objects the caller branches on; they carry stable `$type`
  discriminators on the wire like `Reply` and `TurnOutcome`. Control-plane
  preconditions (an unknown session, a disallowed state) throw the
  `Exceptions.fs` family.
- **Capacity.** The dispatcher enforces per-agent, per-tenant, and
  per-process limits with three count queries
  (`CountSessionsByAgent`, `CountSessionsByTenant`,
  `CountRunningSessions`) and wakes sessions with pending work through
  `GetDispatchCandidates`, a tenant-scoped bounded batch
  (`DispatchBatch`).

`ISessionEventStore` is the durable store contract for the ordered
per-session event journal, kept separate from `ISessionStore`: the journal
is the system-facing audit trail and the source of `Subscribe`. It appends
`SessionEvent` batches under the turn's claim token (the store assigns
per-session monotonic, gap-free 1-based sequences and stamps them on the
returned events; a stale token rejects the whole batch with zero writes),
replays bounded pages by an exclusive int64 cursor (`EventReplayOutcome`:
page with `NextCursor`, end of stream, unknown session, expired journal),
and leases journal cleanup to a background worker
(`TryClaimCleanup` / `CompleteCleanup` / `DeferCleanup` over an opaque
`EventCleanupClaim` token). Limit values (per-event bytes, per-session
count and bytes, batch size) are host-configured runtime options; a breach
throws `EventLimitExceededException` with structured properties before any
part of the batch lands. Sanitisation is a runtime concern applied before
the append; the store persists what it is given and validates only bounds.

`ISessionSettlementStore` is the additive atomic settlement capability
beside `ISessionStore`: `AdmitExecution`/`SettleExecution` commit the
single winning terminal settlement per `(tenant, session, position)`, and
`TryReadCommitted`/`TryReadEntry` serve durable observation behind
`GetOperationResultAsync` with no new table, migration, or backfill. Reads
are tenant-scoped and winner-only; correlation is evidence, never claim
authority. Custom providers implement the full capability or fail fast
before accepting work that needs it.

`IAgentStore` and `IAgentCustomToolStore` are the durable store contracts
for agent definitions and the custom HTTP tools enabled per agent. Every
method is tenant-scoped; isolation is enforced in the stores, not only in
the host. The agent upsert is checked: `UpdateIfUnchanged` applies when the
stored row version matches the expected one (0 inserts when absent) and
returns an `AgentUpdateOutcome` result object otherwise, with the conflict
branch carrying the current row to retry against; a conflict is an expected
branch of a concurrently edited definition, never an exception. The
custom-tool upsert is plain last-write-wins with a store-stamped row
version, and the tool name is validated against `ToolNameRules.Pattern` at
upsert; name sanitisation and first-claimant collisions stay with the
invocation epic. A missing agent is a control-plane precondition and throws
`AgentNotFoundException`. Both contracts are safe to implement read-only: a
read-only store serves every read and throws `ReadOnlyAgentStoreException`
from every write (the file-based store relies on this). Schedules ride on
the agent definition as a nullable `Agent.Schedule` field, so saving a
schedule is the store's one write path and `ListAgentsWithEnabledSchedules`
is the query the dispatcher polls; cron and time-zone semantics stay with
the dispatcher epic. Signing secrets are opaque bytes the host has already
protected and must never be logged.

## Package layout

```
Legate.Abstractions         contracts: domain types, store/tool/workspace/policy interfaces
                            deps: FSharp.Core, Microsoft.Extensions.AI.Abstractions (no Akka)
Legate                      runtime: actors, sharding, dispatcher, ReAct loop, built-in tools,
                             local LLM coordinator, hosted services, AddLegate()
Legate.AspNetCore           configuration-aware registration, local profile, tenant request binding
                            deps: Legate, Storage.InMemory, Workspace.Process, ASP.NET Core
Legate.Llm.OpenAI           OpenAI, Ollama Cloud, any compatible base URL
Legate.Llm.Anthropic        Anthropic via the native Messages API
Legate.Llm.Google           Gemini via Google.GenAI
Legate.Storage.Postgres     ISessionStore, ISessionEventStore, IAgentStore (migrations shared, see below)
Legate.Storage.Sqlite       same stores on one SQLite file (CLI harness)
Legate.Storage.Migrations   shared FluentMigrator baseline both relational providers apply
Legate.Storage.S3           IBlobStore, IAgentPackageStore
Legate.Storage.FileSystem   IBlobStore, IAgentPackageStore on local disk
Legate.Storage.InMemory     all stores in memory (tests, samples)
Legate.Coordination.Redis   IDistributedLlmAdmission on StackExchange.Redis (contract in Legate.Abstractions)
Legate.Workspace.Docker     IWorkspaceRuntime over the docker CLI
Legate.Workspace.HostDirectory  IWorkspaceRuntime bound to a host directory (CLI harness)
Legate.Workspace.Process    IWorkspaceRuntime on a scratch directory, no sandbox
Legate.Cluster.Kubernetes   Akka.Management + Akka.Discovery.KubernetesApi bootstrap
Legate.Mcp                  IToolSource over the ModelContextProtocol SDK
Legate.Testing              fakes, clock/delay/random seams, scripted IChatClient
```

Packages are added under `src/<PackageName>/` with a matching test module in
`tests/Legate.Tests` (or their own `tests/<PackageName>.Tests` when they need
external services), registered in `Legate.slnx`, and versioned through
`Directory.Packages.props`.

## Relational schema

One shared FluentMigrator baseline (`Legate.Storage.Migrations`, version
`202609161200`) creates every table both relational providers (Postgres,
SQLite) store into. Providers call `AddLegateMigrations` when their
`RunMigrations` option is true and add their own processor and connection
string; hosts with their own runner reference the package directly.
`MigrationOptions` carries the schema (default `legate`) and the table
prefix (default empty). An empty schema means unqualified DDL: that is how
SQLite applies the migration (one file is one database). Later changes are
additive-only migrations, never baseline edits; versions are UTC
`yyyymmddHHMM` (see `AGENTS.md`).

Conventions: enums as text; ids as text; timestamps as ISO-8601 text on
both engines (stores write UTC, which sorts chronologically, and the full
offset round-trips); payloads as unlimited text carrying System.Text.Json;
signing secrets as opaque bytes inside the JSON, never logged. Single-column
keys are inline `PRIMARY KEY`s; composite keys are unique indexes over
`NOT NULL` columns (SQLite cannot add a PK constraint after creation, so one
DDL path uses unique indexes on both engines). No foreign keys in v1:
retention janitors delete selectively per store contract.

Tables: `sessions`, `inbox`, `turns` (claim token, owner, expiry, and attempt
on the row), `events`, `cleanup_claims`, `agents` (definition JSON plus
extracted `schedule_enabled`/`schedule_cron`/`schedule_timezone`),
`custom_tools` (definition JSON plus row version), plus the three
provisional tables `schedule_occurrences`, `outbox`, and `session_grants`,
which have no consumer yet and may be reshaped additively by their owning
issues.

Every index traces to a store query:

| Index | Query |
|---|---|
| `sessions(tenant, updated_at)` | `ListSessions` newest-first paging |
| `sessions(tenant, agent_id)` | `CountSessionsByAgent` capacity |
| `inbox(session_id, consumed, position)` | `ReadPendingInbox` pending entries in position order |
| `inbox(tenant, consumed)` | `GetDispatchCandidates` sessions-with-pending-work join |
| `turns(session_id)` | per-session turn lookups (claim, checkpoint, settle, abort) |
| `turns(tenant, status)` | `CountRunningSessions` capacity |
| `events(session_id, sequence)` unique | `Replay` pages by exclusive cursor; `Subscribe` resume (no secondary index: the key order serves the cursor) |
| `agents(tenant, agent_id)` unique | `GetAgent` point lookups; optimistic-concurrency reads |
| `agents(tenant, schedule_enabled)` | `ListAgentsWithEnabledSchedules` dispatcher poll |
| `custom_tools(tenant, agent_id, name)` unique | `GetCustomTool` point lookups |
| `custom_tools(tenant, agent_id, enabled)` | `ListCustomTools` enabled-per-agent load |
| `outbox(idempotency_key)` PK | enqueue idempotency; `VerifyCompletionClaim` / `MarkCompletionDelivered` fences |
| `outbox(delivered, created_at)` | `ClaimCompletionOutbox` oldest-first pending batch (anticipated: no consumer yet) |
| `outbox(delivered, delivered_at)` | `PurgeDeliveredCompletions` retention (anticipated: no consumer yet) |
| `inbox(session_id, position)` unique | append-position assignment; consume-by-position (key integrity) |
| `schedule_occurrences(tenant, agent_id, occurrence_utc)` unique | consumed-once schedule firing dedupe (anticipated: provisional) |
| `session_grants(tenant, session_id, tool_name)` unique | grant idempotency; session grant-list load (anticipated: provisional) |

`cleanup_claims(session_id)` needs no secondary index: claim, complete, and
defer are all point lookups by session.

The shared relational store uses one global `SessionId` identity across
tenants. Tenant columns remain on session, inbox, turn, event, and control
records wherever the store contract requires them, so relational isolation
and tenant-qualified indexes are retained. No migration introduces a
tenant-local session id or rewrites landed keys. Schema changes are additive,
versioned UTC `yyyymmddHHMM` migrations only.

## Cluster

`StaticSeeds` mode joins the named seed nodes and shards session entities by
the `s2` tenant-qualified address; `Kubernetes` mode bootstraps through the registered
`IClusterBootstrap` hook (Akka.Management plus Kubernetes discovery, owned
by `Legate.Cluster.Kubernetes`), or runs as a singleton when no hook is
registered. `StartAsync` completes only once `Cluster:MinimumMembers`
members are Up, bounded by `Cluster:JoinTimeout`. Every node stamps its shard
version with the `s2` keyspace, configured shard count and hash version, and
member app-version, and fails closed (leaves first) on a peer stamp mismatch.
A coordinated drain is required for stop, homogeneous upgrade, and clean
restart. Mixed versions, mixed migrations, backfills, legacy adapters, and
database deletion are not supported.

### Split-brain resolution

Bound from `Legate:Cluster`, keep-majority with explicit timings:

| Option | Akka key | Default | Convention |
|---|---|---|---|
| `StableAfter` | `akka.cluster.split-brain-resolver.stable-after` | 20 s | positive duration |
| `DownRemovalMargin` | `akka.cluster.down-removal-margin` | `off` (`TimeSpan.Zero`) | `Zero` emits `off`, positive emits the duration |
| `DownAllWhenUnstable` | `akka.cluster.split-brain-resolver.down-all-when-unstable` | `on` (null) | null emits `on`, `Zero` emits `off`, positive emits the duration |
| `JoinTimeout` | `akka.cluster.seed-node-timeout` | 5 s | positive duration |

`HostExitDeadline` (default 60 s, positive) is a Legate-level total bound
on the cluster hosted service's stop and is explicitly not an Akka key:
it is never rendered into HOCON. Unknown HOCON keys are silently ignored
by Akka, so emitting it would be a silent no-op while operators believe
the deadline applies. Keep it above `ShutdownGraceSeconds` so the cap
never truncates the drain wait; validation enforces positive only.

### Readiness

The `legate-cluster` health check (registered only when the host already
uses health checks) reports whether a node may serve traffic. Local mode
is always ready. The cluster modes are ready exactly when all of these
hold: `BeginDrain` has not run, this member's status is Up, this member
carries the session role, the cluster reports zero unreachable members,
and the reachable set holds a strict majority of the known members.

The `legate-llm-coordination` health check (registered the same way, with
its startup canary always registered) reports whether distributed LLM
admission may serve traffic. It is Healthy when distributed coordination
is off, the mode is Disabled, or the canary is not required at startup;
otherwise it reports the stored startup-canary outcome (a canary that has
not run yet reads Unhealthy). The canary proves the admission scripts
execute with a seam-level acquire and release on a reserved identity, not
a socket ping; per-call admission failures never latch the check (they
stay observable through `AdmissionRejectedException` and the
`legate.provider.fail_open_admissions` counter).

### Drain

`BeginDrain` fails readiness first, then the stop path polls the shared
truth (`ISessionStore.CountRunningSessions`, which works identically in
Local and cluster modes) until no turns run, the grace
(`Cluster:ShutdownGraceSeconds`) elapses, or the deadline
(`Cluster:HostExitDeadline`) measured from the stop start elapses,
whichever comes first. Coordinated shutdown (which leaves the cluster
first) then runs with its wait bounded by the remaining deadline, so the
whole stop never exceeds `HostExitDeadline`.

## Boundaries

- Compile-time references point inward: every package references
  `Legate.Abstractions`; provider and storage packages reference `Legate`
  only when they need runtime helpers; `Legate.Abstractions` references
  nothing else in the solution.
- `Legate` must run with only `Legate.Storage.InMemory` +
  `Legate.Workspace.Process` + one `Legate.Llm.*` package, single node, no
  Redis, no Docker, no Kubernetes. That is the test-suite bar.
- Tenancy: every store call carries a `TenantId`; a single-tenant host uses
  `TenantId.Default`. Isolation across tenants is enforced in the stores, not
  only in the host.
- Host hooks (`ISessionAdmissionPolicy`, `IUsageObserver`, `IModelPolicy`,
  `IToolSource`, `IPermissionPolicy`, `IWorkspaceRuntime`) are the only places
  where a host's business rules enter the runtime. Legate reports tokens; it
  never prices them.

## Wire serialization

Actor, router, and entity protocol messages cross a node boundary only as
token-less DTOs under a versioned envelope. Each wire case owns one
`legate.<family>.<MessageName>.v<version>` manifest, one DTO type, a current
version, and a per-case byte bound. The unchanged 393 abort cases remain
`legate.actor.AbortSession.v2` and
`legate.entity.SuspendableAbortSession.v2`. The structurally changed 395
routing and subscription cases, including `ScopedRequest`, `ScopedResponse`,
and `EventBatch`, are current-only, as are the 378 session-bearing cases
`SessionClosed`, `SetAgentApplied`, and `SetAgentPending`, whose embedded
session options moved to the data-only destination format. `ScopedResponse`
also carries the tenant-scoped completion routing refusal (kind 22) with
its stable reason. Other unchanged cases retain their current-minus-one rule.
The manifest table is the source of truth for the exact current version of
each case, so this document's listing must match that table.

Every refusal (unknown manifest, structurally unsupported version, oversized
payload, corrupt bytes, failed deserialisation, or failed mapping) records
`legate.serialization.rejected` with its reason tag, logs a warning, and
throws so Akka drops the message. Corrupt bytes, malformed manifests, and
byte-bound violations are transport failures and fail closed before typed
decoding. A well-formed envelope that decodes but violates tenant or session
scope is a distinct typed scope failure, also fail closed.
Oversized payloads are refused before deserialising. The global
`Cluster:MaxWirePayloadBytes` (default 1 MiB) caps every manifest on top of
its per-case bound. JSON is field-additive, so minor payload changes cross
versions silently; a structural change bumps the wire-case version. Adding
a wire case means adding a manifest-table row, its DTO, and (with issue
131) its golden file.

Translation rule: `CancellationToken` is never serialised and is
re-attached by the receiver from its own scope (Ask timeouts and
actor-local sources own cancellation cross-node); live `Exception` values
cross as reason strings and rebuild as generic faults (both fault handlers
ignore the payload, so the fault/consume-and-drain path is preserved);
suspension resume delegates never cross (nested resumes are parent-local)
and rebuild as `None`; the typed reply-mismatch error crosses as its
session id, request id, and message. Actor logic is shared: translation
happens at the send/receive serialization boundary, never in the actors.

Small bound is 32,768 bytes (control DTOs); large bound is 1,048,576 bytes
(data-carrying DTOs).

| Manifest | DTO type | Version | Bound |
|---|---|---|---|
| `legate.router.ScopedRequest.v2` | `WireDtos.ScopedRequestDto` | 2, current-only | large |
| `legate.router.ScopedResponse.v2` | `WireDtos.ScopedResponseDto` | 2, current-only | large |
| `legate.actor.AbortSession.v2` | `WireDtos.AbortSessionDto` | 2 | large |
| `legate.actor.CloseSession.v1` | `WireDtos.CloseSessionDto` | 1 | small |
| `legate.actor.CompactCompleted.v1` | `WireDtos.CompactCompletedDto` | 1 | small |
| `legate.actor.CompactDeferred.v1` | `WireDtos.CompactDeferredDto` | 1 | small |
| `legate.actor.CompactFenced.v1` | `WireDtos.CompactFencedDto` | 1 | small |
| `legate.actor.CompactNotNeeded.v1` | `WireDtos.CompactNotNeededDto` | 1 | small |
| `legate.actor.CompactRejected.v1` | `WireDtos.CompactRejectedDto` | 1 | small |
| `legate.actor.CompactSession.v1` | `WireDtos.CompactSessionDto` | 1 | small |
| `legate.actor.GetSnapshot.v1` | `WireDtos.GetSnapshotDto` | 1 | small |
| `legate.actor.InjectPrompt.v1` | `WireDtos.InjectPromptDto` | 1 | large |
| `legate.actor.InterruptPrompt.v1` | `WireDtos.InterruptPromptDto` | 1 | large |
| `legate.actor.PromptAccepted.v1` | `WireDtos.PromptAcceptedDto` | 1 | large |
| `legate.actor.PromptRejected.v1` | `WireDtos.PromptRejectedDto` | 1 | small |
| `legate.actor.QueuePrompt.v1` | `WireDtos.QueuePromptDto` | 1 | large |
| `legate.actor.SessionClosed.v2` | `WireDtos.SessionClosedDto` | 2, current-only | large |
| `legate.actor.SessionSnapshot.v1` | `WireDtos.SnapshotDto` | 1 | small |
| `legate.actor.TurnFaulted.v1` | `WireDtos.TurnFaultedDto` | 1 | large |
| `legate.actor.TurnSettled.v1` | `WireDtos.TurnSettledDto` | 1 | large |
| `legate.router.ResolveSession.v1` | `WireDtos.ResolveSessionDto` | 1 | small |
| `legate.entity.ReplyAccepted.v1` | `WireDtos.ReplyAcceptedDto` | 1 | large |
| `legate.entity.ReplyEntry.v1` | `WireDtos.ReplyEntryDto` | 1 | large |
| `legate.entity.ReplyRejected.v1` | `WireDtos.ReplyRejectedDto` | 1 | small |
| `legate.entity.SetAgentApplied.v2` | `WireDtos.SetAgentAppliedDto` | 2, current-only | large |
| `legate.entity.SetAgentPending.v2` | `WireDtos.SetAgentPendingDto` | 2, current-only | large |
| `legate.entity.SetAgentRejected.v1` | `WireDtos.SetAgentRejectedDto` | 1 | small |
| `legate.entity.SuspendTimedOut.v1` | `WireDtos.SuspendTimedOutDto` | 1 | small |
| `legate.entity.SuspendableAbortSession.v2` | `WireDtos.SuspendableAbortSessionDto` | 2 | large |
| `legate.entity.SuspendableCheckInbox.v1` | `WireDtos.SuspendableCheckInboxDto` | 1 | small |
| `legate.entity.SuspendableCloseSession.v1` | `WireDtos.SuspendableCloseSessionDto` | 1 | small |
| `legate.entity.SuspendableCompactSession.v1` | `WireDtos.SuspendableCompactSessionDto` | 1 | small |
| `legate.entity.SuspendableFinished.v1` | `WireDtos.SuspendableFinishedDto` | 1 | large |
| `legate.entity.SuspendableFaulted.v1` | `WireDtos.SuspendableFaultedDto` | 1 | large |
| `legate.entity.SuspendableGetSnapshot.v1` | `WireDtos.SuspendableGetSnapshotDto` | 1 | small |
| `legate.entity.SuspendableInjectPrompt.v1` | `WireDtos.SuspendableInjectPromptDto` | 1 | large |
| `legate.entity.SuspendableInterruptPrompt.v1` | `WireDtos.SuspendableInterruptPromptDto` | 1 | large |
| `legate.entity.SuspendableQueuePrompt.v1` | `WireDtos.SuspendableQueuePromptDto` | 1 | large |
| `legate.entity.SuspendableSetAgent.v1` | `WireDtos.SuspendableSetAgentDto` | 1 | small |
| `legate.subscription.Subscribe.v1` | `WireDtos.SubscribeDto` | 1 | small |
| `legate.subscription.Unsubscribe.v1` | `WireDtos.UnsubscribeDto` | 1 | small |
| `legate.subscription.EventBatch.v2` | `WireDtos.EventBatchDto` | 2, current-only | large |
| `legate.event.SessionEvent.v1` | `WireDtos.SessionEventDto` | 1 | large |

No reserved manifests remain: the subscription and event namespaces
promoted to table rows in issue 133, so every `legate.subscription.*` /
`legate.event.*` manifest names a registered wire case.

## Observability

- `ILogger<T>` with structured scopes (`SessionId`, `TurnId`, `AgentId`,
  `TenantId`, `Attempt`, `ClaimOwner`).
- `System.Diagnostics.Metrics` through `Meter("Legate")`.
- `ActivitySource("Legate")` around turns, LLM calls, and tool calls.

## Origin

Legate is extracted from the agent execution runtime of BridgeMCP. The
extraction plan (seams, phases, risks) is tracked in the project's planning
notes and on the issue board; this document describes the target, not the
migration.
