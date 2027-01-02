// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.SessionPermissionsTests

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Legate
open Legate.Storage.InMemory
open Legate.Testing
open Legate.Tests.TurnLoopTests
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Options
open Xunit

// Production permission pipeline (issue 62): the live path through
// SessionActor.spawnSuspendFactory plus SessionPermissions.createRunner
// bound to a DI-resolved IPermissionPolicy, with AllowForSession grants on
// the session store row evicted on close. Every fact below drives the real
// suspendable actor spawned by the production factory (never
// behaviorWithSuspend directly) over the real TurnLoop runner and the real
// fenced in-memory journal, so Deny, Ask, resume, restart, eviction, and
// the journaled events are all production-path evidence.

// ──────────────────────────────────────────────────────────────────────────
// Helpers

let tenant = TenantId.Create "permissions-pipeline"

/// An empty store pair over one database: the session store and the fenced
/// journal share claim state, so the drain-claimed token fences for real.
let private createStores (clock: TimeProvider) : ISessionStore * ISessionEventStore =
    let database = InMemoryDatabase(clock)
    InMemorySessionStore(database) :> ISessionStore, InMemorySessionEventStore(database) :> ISessionEventStore

/// A minimal Idle session row with empty grant memory.
let private sampleSession () =
    {
        Id = SessionId.New()
        Tenant = tenant
        AgentId = AgentId.New()
        Title = "pipeline"
        State = SessionState.Idle
        CurrentTurnId = Unchecked.defaultof<Nullable<TurnId>>
        CreatedAt = DateTimeOffset.MinValue
        UpdatedAt = DateTimeOffset.MinValue
        ClosedAt = Unchecked.defaultof<Nullable<DateTimeOffset>>
        WorkspaceBinding = null
        Options = SessionOptions()
        PermissionGrants = ResizeArray<string>() :> IReadOnlyList<string>
    }

/// Creates the session row and returns it.
let private createSession (store: ISessionStore) : Session =
    store.CreateSession(tenant, sampleSession (), CancellationToken.None).GetAwaiter().GetResult()

/// Reads the stored session row, blocking. Tests only read rows they
/// created, so a missing row is a test bug.
let private storedOf (store: ISessionStore) (sessionId: SessionId) : Session =
    match store.GetSession(tenant, sessionId, CancellationToken.None).GetAwaiter().GetResult() with
    | null -> failwith "Expected the session row to exist."
    | session -> session

/// Polls a condition until it holds or the timeout lapses. Sleeps are the
/// poll cadence only: every assertion below is eventual, never timing.
let private waitFor (timeout: TimeSpan) (condition: unit -> bool) : bool =
    let deadline = DateTime.UtcNow + timeout
    let mutable holds = condition ()

    while not holds && DateTime.UtcNow < deadline do
        Thread.Sleep(25)
        holds <- condition ()

    holds

/// Starts the local actor system with the production suspend factory wired
/// as the session child factory: resolving an id spawns the live
/// suspendable actor through spawnSuspendFactory.
let private startService
    (store: ISessionStore)
    (eventStore: ISessionEventStore)
    (runner: SessionActor.SuspendableRunner)
    (leaseDuration: TimeSpan)
    : LocalActorSystemService =
    let options = LegateOptions()

    let service =
        LocalActorSystemService(OptionsWrapper<LegateOptions>(options) :> IOptions<LegateOptions>, TimeProvider.System)

    service.SessionChildFactory <-
        Some(
            SessionActor.spawnSuspendFactory
                store
                tenant
                eventStore
                (NeverDelay() :> ILlmDelay)
                (TimeSpan.FromMinutes 5.0)
                "production"
                leaseDuration
                runner
                (fun _ _ -> None)
                null
                (fun _ _ _ -> Task.FromResult false)
                None
        )

    (service :> IHostedService).StartAsync(CancellationToken.None).GetAwaiter().GetResult()
    service

/// Stops a started service, bounding the drain.
let private stopService (service: LocalActorSystemService) : unit =
    (service :> IHostedService).StopAsync(CancellationToken.None).GetAwaiter().GetResult()

/// Resolves the live session child for a session id through the router.
let private resolveChild (service: LocalActorSystemService) (sessionId: SessionId) =
    service.ResolveSessionAsync(sessionId.Value, CancellationToken.None).GetAwaiter().GetResult()

/// Prompts the live suspendable actor, blocking for the ack.
let private promptLive (store: ISessionStore) (sessionId: SessionId) (child: Akka.Actor.IActorRef) (text: string) =
    let call =
        SessionActor.promptSuspendableAsync store tenant sessionId child (UserMessage.Text text) CancellationToken.None

    call.GetAwaiter().GetResult() |> ignore

/// Replies to the live suspendable actor, blocking for the ack.
let private replyLive (store: ISessionStore) (sessionId: SessionId) (child: Akka.Actor.IActorRef) (reply: Reply) =
    let call =
        SessionActor.replyAsync store tenant sessionId child reply CancellationToken.None

    call.GetAwaiter().GetResult() |> ignore

/// Reads the live actor's snapshot, blocking.
let private liveSnapshot (child: Akka.Actor.IActorRef) : SessionSnapshot =
    let call = SessionActor.getSuspendSnapshotAsync child CancellationToken.None
    call.GetAwaiter().GetResult()

/// Collects the session journal in sequence order, paging from the first
/// event.
let private collectJournal (journal: ISessionEventStore) (sessionId: SessionId) : IReadOnlyList<SessionEvent> =
    let call =
        task {
            let collected = ResizeArray<SessionEvent>()
            let mutable cursor = 0L
            let mutable go = true

            while go do
                let! outcome = journal.Replay(tenant, sessionId, cursor, 100, CancellationToken.None)

                match outcome with
                | :? EventReplayPage as page when not (isNull (box page)) ->
                    if not (isNull (box page.Events)) then
                        collected.AddRange(page.Events)

                    if page.NextCursor.HasValue then
                        cursor <- page.NextCursor.Value
                    else
                        go <- false
                | _ -> go <- false

            return collected :> IReadOnlyList<SessionEvent>
        }

    call.GetAwaiter().GetResult()

/// Builds the production runner over a scripted client and stub tools.
let private productionRunner
    (store: ISessionStore)
    (journal: ISessionEventStore)
    (client: ScriptedChatClient)
    (tools: IReadOnlyDictionary<string, AITool>)
    (policy: IPermissionPolicy | null)
    : SessionActor.SuspendableRunner =
    SessionPermissions.createRunner
        (client :> IChatClient)
        store
        tenant
        (fun _ _ -> Task.FromResult((tools, TurnLoop.TurnLoopOptions.Default)))
        (NeverDelay() :> ILlmDelay)
        policy
        None
        journal
        SessionStreaming.defaultBounds
        None

// ──────────────────────────────────────────────────────────────────────────
// Folded Inject evidence (issue 409)

/// A tool that blocks until released, holding the live turn in flight.
let private gatedTool (calls: string list ref) (release: TaskCompletionSource<string>) : AIFunction =
    let method =
        Func<Task<string>>(fun () ->
            calls.Value <- calls.Value @ [ "gated" ]
            release.Task)

    AIFunctionFactory.Create(
        method,
        "gated",
        Unchecked.defaultof<string>,
        Unchecked.defaultof<System.Text.Json.JsonSerializerOptions>
    )

/// The joined text parts of one user message.
let private userText (message: UserMessage) : string =
    message.Parts
    |> Seq.choose (function
        | :? TextContent as text when not (isNull (box text)) -> Some text.Text
        | _ -> None)
    |> String.concat "\n"

/// The journaled user messages with the given text, in journal order.
let private usersWith (journal: ISessionEventStore) (sessionId: SessionId) (text: string) : UserMessageEvent list =
    let events = collectJournal journal sessionId

    events
    |> Seq.choose (function
        | :? UserMessageEvent as user when not (isNull (box user)) -> Some user
        | _ -> None)
    |> Seq.filter (fun user -> userText user.Message = text)
    |> List.ofSeq

[<Fact>]
let ``Live stale loser folds nothing after takeover`` () =
    let clock = TestClock()
    let store, journal = createStores clock
    let created = createSession store

    let calls = ref []
    let release = TaskCompletionSource<string>()

    let client =
        new ScriptedChatClient(
            ResizeArray<ScriptStep>(
                [|
                    ScriptStep.ToolCall("t1", "gated")
                    ScriptStep.Text "done"
                |]
            )
        )

    let tools = makeTools [ "gated", gatedTool calls release ]

    let service =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromMinutes 5.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let blocked = waitFor (TimeSpan.FromSeconds 10.0) (fun () -> calls.Value.Length = 1)

        blocked |> should equal true

        SessionActor.injectSuspendableAsync
            store
            tenant
            created.Id
            child
            (UserMessage.Text "steer")
            CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()
        |> ignore

        // The drain lease lapses and the winner renews the running turn
        // through #374 attribution: the loser's fold must journal nothing.
        // (A fresh ClaimNextTurn is refused while the loser's control
        // binding stands; recovery re-fences the same turn instead.)
        clock.Advance(TimeSpan.FromMinutes 6.0)

        let runTurn =
            match usersWith journal created.Id "run" with
            | [ run ] -> run.TurnId
            | _ -> failwith "Expected the initial entry journaled exactly once."

        let control = store :?> ISessionAbortControlStore

        let recovered =
            control.TryRecoverControlTarget(
                tenant,
                created.Id,
                runTurn,
                "winner",
                TimeSpan.FromMinutes 5.0,
                CancellationToken.None
            )
            |> fun task -> task.GetAwaiter().GetResult()

        recovered.Outcome |> should equal ControlOperationOutcome.Applied

        let winnerClaim = unbox<TurnClaim> (box recovered.Claim)

        if isNull (box winnerClaim) then
            failwith "Expected the winner claim."

        release.TrySetResult("ok") |> ignore

        // A snapshot round-trip proves the actor processed the fault: the
        // row still names the winner's live turn, so the session reads
        // Running with nothing settled and nothing observed.
        SessionActor.getSuspendSnapshotAsync child CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()
        |> ignore

        let stored = storedOf store created.Id
        stored.State |> should equal SessionState.Running
        stored.CurrentTurnId.Value |> should equal runTurn

        (PromptWaitHubs.GetOrAddScoped tenant created.Id).Settled.Count
        |> should equal 0

        // Zero loser effects: the folded Inject never journaled...
        let steers = usersWith journal created.Id "steer"
        steers |> should be Empty

        // ...the Inject entry stays pending for a later boundary...
        let pending =
            store.ReadPendingInbox(tenant, created.Id, CancellationToken.None).GetAwaiter().GetResult()

        pending.Count |> should equal 1

        match pending[0].Payload with
        | :? UserMessagePayload as waiting when not (isNull (box waiting)) ->
            userText waiting.Message |> should equal "steer"
        | _ -> failwith "Expected the steer entry to stay pending."

        // ...and the winner's claim survives.
        match
            store.VerifyClaim(tenant, winnerClaim, CancellationToken.None)
            |> fun task -> task.GetAwaiter().GetResult()
        with
        | :? TurnLeaseHeld -> ()
        | other -> failwithf "Expected the winner claim to stay live, got %O." other

        // Once all leases lapse, a restart retries the interrupted entry
        // through #374 attribution: the preserved Inject folds into the
        // retried turn exactly once, so the fault neither lost nor
        // damaged it.
        clock.Advance(TimeSpan.FromMinutes 10.0)
    finally
        stopService service

    let service2 =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromMinutes 5.0)

    try
        let _child2 = resolveChild service2 created.Id

        let drained =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        drained |> should equal true

        let retried = usersWith journal created.Id "steer"
        retried.Length |> should equal 1

        let rerunTurn =
            match usersWith journal created.Id "run" with
            | [ run ] -> run.TurnId
            | _ -> failwith "Expected the initial entry journaled exactly once."

        retried[0].TurnId |> should equal rerunTurn
    finally
        stopService service2

[<Fact>]
let ``Live folded Inject survives crash rebuild journaled exactly once`` () =
    let clock = TestClock()
    let store, journal = createStores clock
    let created = createSession store

    let calls = ref []
    let release = TaskCompletionSource<string>()

    let client =
        new ScriptedChatClient(
            ResizeArray<ScriptStep>(
                [|
                    ScriptStep.ToolCall("t1", "gated")
                    ScriptStep.ToolCall("t2", "gated")
                    ScriptStep.Text "done"
                |]
            )
        )

    let tools = makeTools [ "gated", gatedTool calls release ]

    let service1 =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromMinutes 5.0)

    try
        let child1 = resolveChild service1 created.Id
        promptLive store created.Id child1 "run"

        // The first attempt blocks in the gated tool: inject before
        // the crash so the fold lands on the retried attempt.
        let blocked = waitFor (TimeSpan.FromSeconds 10.0) (fun () -> calls.Value.Length = 1)

        blocked |> should equal true

        SessionActor.injectSuspendableAsync
            store
            tenant
            created.Id
            child1
            (UserMessage.Text "steer")
            CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()
        |> ignore
    finally
        stopService service1

    // The drain lease lapses: the restart renews genuine authority
    // through #374 attribution and retries the interrupted entry.
    clock.Advance(TimeSpan.FromMinutes 6.0)

    let service2 =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromMinutes 5.0)

    try
        let _child2 = resolveChild service2 created.Id

        // The retried attempt blocks in the gated tool again: release
        // it so the boundary folds the Inject and the turn completes.
        let rerun = waitFor (TimeSpan.FromSeconds 10.0) (fun () -> calls.Value.Length = 2)

        rerun |> should equal true

        release.TrySetResult("ok") |> ignore

        // The terminal journal write lands after the row settles, so
        // poll for the evidence rather than asserting it the moment
        // the row reads Idle.
        let finished =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.Idle
                && (usersWith journal created.Id "steer").Length = 1)

        finished |> should equal true

        // The Inject folded exactly once, under the retried turn, after
        // the restart: the rebuild neither lost nor duplicated it, and
        // the initial entry journaled exactly once too.
        let runs = usersWith journal created.Id "run"
        let steers = usersWith journal created.Id "steer"

        runs.Length |> should equal 1
        steers.Length |> should equal 1
        steers[0].TurnId |> should equal runs[0].TurnId

        let terminalSettled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (collectJournal journal created.Id
                 |> Seq.choose (function
                     | :? TurnCompletedEvent as terminal when not (isNull (box terminal)) -> Some terminal
                     | _ -> None)
                 |> List.ofSeq)
                    .Length = 1)

        terminalSettled |> should equal true

        let terminals =
            collectJournal journal created.Id
            |> Seq.choose (function
                | :? TurnCompletedEvent as terminal when not (isNull (box terminal)) -> Some terminal
                | _ -> None)
            |> List.ofSeq

        terminals[0].TurnId |> should equal runs[0].TurnId
    finally
        stopService service2

// ──────────────────────────────────────────────────────────────────────────
// Production spawn wiring: Ask suspends the live actor (Tasks 1+3)

[<Fact>]
let ``Ask suspends the live factory-spawned actor with the request journaled store-first`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "never"
            ]

    let policy =
        ScriptPolicy(Map.ofList [ "exec", PermissionVerdict.Ask ]) :> IPermissionPolicy

    let service =
        startService store journal (productionRunner store journal client tools policy) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let suspended =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.WaitingForInput)

        suspended |> should equal true

        // The store moved first: the snapshot carries the pending id.
        let snapshot = liveSnapshot child
        snapshot.State |> should equal SessionState.WaitingForInput
        Assert.NotNull(snapshot.PendingRequestId)

        // The production runner invoked nothing: the Ask parked the call.
        invocations.Value.Length |> should equal 0
        client.Calls |> should equal 1

        // The suspend journaled from the live path, not the harness.
        let asked =
            collectJournal journal created.Id
            |> Seq.choose (fun event ->
                match event with
                | :? PermissionRequestedEvent as requested when not (isNull (box requested)) -> Some requested
                | _ -> None)
            |> List.ofSeq

        asked.Length |> should equal 1
        asked[0].RequestId |> should equal snapshot.PendingRequestId
        asked[0].ToolName |> should equal "exec"
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// Production runner: Deny continues, AllowOnce resumes (Task 2)

[<Fact>]
let ``Deny on the live path skips the tool effect and continues the turn`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "done"
            ]

    let policy =
        ScriptPolicy(
            Map.ofList
                [
                    "exec", PermissionVerdict.Deny("no writes")
                ]
        )
        :> IPermissionPolicy

    let service =
        startService store journal (productionRunner store journal client tools policy) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true

        // The denied call never ran, but the turn continued to the next
        // provider step instead of failing.
        invocations.Value.Length |> should equal 0
        client.Calls |> should equal 2
        Assert.Null((liveSnapshot child).PendingRequestId)
    finally
        stopService service

[<Fact>]
let ``AllowOnce reply resumes the live turn and journals the resolve`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "finished"
            ]

    let policy =
        ScriptPolicy(Map.ofList [ "exec", PermissionVerdict.Ask ]) :> IPermissionPolicy

    let service =
        startService store journal (productionRunner store journal client tools policy) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let suspended =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.WaitingForInput)

        suspended |> should equal true

        let requestId =
            match (liveSnapshot child).PendingRequestId with
            | null -> failwith "Expected a pending permission request."
            | id -> id

        replyLive store created.Id child (PermissionDecision(requestId, PermissionDecisionKind.AllowOnce))

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true

        // The resumed turn executed exactly the parked call, once.
        invocations.Value |> should equal [ "exec" ]
        client.Calls |> should equal 2

        let resolved =
            collectJournal journal created.Id
            |> Seq.choose (fun event ->
                match event with
                | :? PermissionResolvedEvent as resolved when not (isNull (box resolved)) -> Some resolved
                | _ -> None)
            |> List.ofSeq

        resolved.Length |> should equal 1
        resolved[0].RequestId |> should equal requestId
        resolved[0].Decision |> should equal PermissionDecisionKind.AllowOnce
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// Grants: restart survival through the session store (Task 4)

[<Fact>]
let ``AllowForSession grants survive restart through the session store`` () =
    let clock = TestClock()
    let store, journal = createStores clock
    let created = createSession store
    let policy = ScriptPolicy(Map.ofList [ "exec", PermissionVerdict.Ask ])

    let invocations1 = ref []

    let client1 =
        scripted
            [
                callStep "c1" "exec"
                textStep "first-done"
            ]

    let service1 =
        startService
            store
            journal
            (productionRunner
                store
                journal
                client1
                (makeTools
                    [
                        "exec", stubTool "exec" "out" invocations1
                    ])
                policy)
            (TimeSpan.FromMinutes 5.0)

    try
        let child1 = resolveChild service1 created.Id
        promptLive store created.Id child1 "run"

        let suspended =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.WaitingForInput)

        suspended |> should equal true

        let requestId =
            match (liveSnapshot child1).PendingRequestId with
            | null -> failwith "Expected a pending permission request."
            | id -> id

        replyLive store created.Id child1 (PermissionDecision(requestId, PermissionDecisionKind.AllowForSession))

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true
        invocations1.Value |> should equal [ "exec" ]

        // The grant landed on the session row, surviving the actor.
        (storedOf store created.Id).PermissionGrants
        |> List.ofSeq
        |> should equal [ "exec" ]
    finally
        stopService service1

    // Restart past the old lease: the new child claims a fresh token
    // at its drain and reloads the persisted grants instead of re-asking the policy.
    clock.Advance(TimeSpan.FromMinutes 10.0)

    let invocations2 = ref []

    let client2 =
        scripted
            [
                callStep "c2" "exec"
                textStep "second-done"
            ]

    let service2 =
        startService
            store
            journal
            (productionRunner
                store
                journal
                client2
                (makeTools
                    [
                        "exec", stubTool "exec" "out" invocations2
                    ])
                policy)
            (TimeSpan.FromMinutes 5.0)

    try
        let child2 = resolveChild service2 created.Id
        promptLive store created.Id child2 "again"

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true

        // The remembered tool executed with no new policy evaluation.
        invocations2.Value |> should equal [ "exec" ]
        client2.Calls |> should equal 2
        policy.Evaluations |> should equal 1
    finally
        stopService service2

[<Fact>]
let ``Closing the live session evicts the grant memory`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "done"
            ]

    let policy =
        ScriptPolicy(Map.ofList [ "exec", PermissionVerdict.Ask ]) :> IPermissionPolicy

    let service =
        startService store journal (productionRunner store journal client tools policy) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let suspended =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.WaitingForInput)

        suspended |> should equal true

        let requestId =
            match (liveSnapshot child).PendingRequestId with
            | null -> failwith "Expected a pending permission request."
            | id -> id

        replyLive store created.Id child (PermissionDecision(requestId, PermissionDecisionKind.AllowForSession))

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true

        (storedOf store created.Id).PermissionGrants
        |> List.ofSeq
        |> should equal [ "exec" ]

        let closed =
            let call =
                SessionActor.closeSuspendableAsync store tenant created.Id child CancellationToken.None

            call.GetAwaiter().GetResult()

        closed.State |> should equal SessionState.Closed
        closed.PermissionGrants.Count |> should equal 0
        (storedOf store created.Id).PermissionGrants.Count |> should equal 0
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// Events and cells from the live path (Task 5)

[<Fact>]
let ``Permission events from the live path derive system cells`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "done"
            ]

    let policy =
        ScriptPolicy(Map.ofList [ "exec", PermissionVerdict.Ask ]) :> IPermissionPolicy

    let service =
        startService store journal (productionRunner store journal client tools policy) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let suspended =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () ->
                (storedOf store created.Id).State = SessionState.WaitingForInput)

        suspended |> should equal true

        // The host denies: the turn continues without the effect, and both
        // the request and the decision journal from the live path.
        let requestId =
            match (liveSnapshot child).PendingRequestId with
            | null -> failwith "Expected a pending permission request."
            | id -> id

        replyLive store created.Id child (PermissionDecision(requestId, PermissionDecisionKind.Deny))

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true
        invocations.Value.Length |> should equal 0

        let events = collectJournal journal created.Id

        let requested =
            events
            |> Seq.choose (fun event ->
                match event with
                | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                | _ -> None)
            |> List.ofSeq

        let resolved =
            events
            |> Seq.choose (fun event ->
                match event with
                | :? PermissionResolvedEvent as resolved when not (isNull (box resolved)) -> Some resolved
                | _ -> None)
            |> List.ofSeq

        requested.Length |> should equal 1
        resolved.Length |> should equal 1
        resolved[0].Decision |> should equal PermissionDecisionKind.Deny

        // Each permission event folds to one system cell carrying the tool
        // name and the decision, with the request id in metadata.
        let requestCells =
            SessionCellDeriver.Fold(
                created.Id,
                requested[0].TurnId,
                null,
                requested[0].Timestamp,
                (ResizeArray<SessionEvent>([| requested[0] :> SessionEvent |]) :> IReadOnlyList<SessionEvent>)
            )

        requestCells.Count |> should equal 1
        requestCells[0].Kind |> should equal SessionCellKind.System
        requestCells[0].Content |> should equal "exec"

        match requestCells[0].Metadata with
        | null -> failwith "Expected request metadata on the permission cell."
        | metadata -> metadata["requestId"] |> should equal requestId

        let resolveCells =
            SessionCellDeriver.Fold(
                created.Id,
                resolved[0].TurnId,
                null,
                resolved[0].Timestamp,
                (ResizeArray<SessionEvent>([| resolved[0] :> SessionEvent |]) :> IReadOnlyList<SessionEvent>)
            )

        resolveCells.Count |> should equal 1
        resolveCells[0].Kind |> should equal SessionCellKind.System
        resolveCells[0].Content |> should equal "Deny"

        match resolveCells[0].Metadata with
        | null -> failwith "Expected decision metadata on the resolve cell."
        | metadata -> metadata["decision"] |> should equal "Deny"
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// DI policy resolution and the no-gate fallback

[<Fact>]
let ``Null policy runs the live turn with no gate`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let client =
        scripted
            [
                callStep "c1" "exec"
                textStep "done"
            ]

    let service =
        startService
            store
            journal
            (productionRunner store journal client tools Unchecked.defaultof<IPermissionPolicy>)
            (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true
        invocations.Value |> should equal [ "exec" ]
        client.Calls |> should equal 2
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// Crash-resume seed: the rehydrated note reaches the runner history input

[<Fact>]
let ``Crash seed carries the resumption note into the runner history input`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let client = scripted [ textStep "done" ]

    let runner =
        productionRunner store journal client (makeTools []) Unchecked.defaultof<IPermissionPolicy>

    let entry: InboxEntry =
        {
            SessionId = created.Id
            Position = 0L
            Payload = UserMessagePayload(UserMessage.Text "run") :> InboxPayload
            Delivery = DeliveryMode.Queue
            Consumed = false
            AppendedAt = DateTimeOffset.UtcNow
            TurnId = TurnId.New()
        }

    let seed =
        ResizeArray<ChatMessage>(
            [|
                ChatMessage(ChatRole.User, "run")
                ChatMessage(ChatRole.System, SessionActor.CrashResumptionNote)
            |]
        )
        :> IList<ChatMessage>

    let fresh =
        runner entry 1 (HashSet<string>()) None None (Some seed) CancellationToken.None None None None (TurnId.New())
        |> fun task -> task.GetAwaiter().GetResult()

    fresh.Result.AssistantText |> should equal "done"

    let rebuildClient = scripted [ textStep "done" ]

    let rebuildRunner =
        productionRunner store journal rebuildClient (makeTools []) Unchecked.defaultof<IPermissionPolicy>

    let rebuild =
        rebuildRunner
            entry
            2
            (HashSet<string>())
            None
            (Some(PermissionDecision("req-1", PermissionDecisionKind.AllowOnce) :> Reply))
            (Some seed)
            CancellationToken.None
            None
            None
            None
            (TurnId.New())
        |> fun task -> task.GetAwaiter().GetResult()

    rebuild.Result.AssistantText |> should equal "done"

    for received in
        [
            client.ReceivedMessages
            rebuildClient.ReceivedMessages
        ] do
        received
        |> Seq.exists (fun message -> not (isNull (box message)) && message.Text = SessionActor.CrashResumptionNote)
        |> should equal true

[<Fact>]
let ``resolvePolicy resolves the container policy or null when none is registered`` () =
    let expected = ScriptPolicy(Map.empty) :> IPermissionPolicy
    let services = ServiceCollection()
    services.AddSingleton<IPermissionPolicy>(expected) |> ignore

    let resolved = SessionPermissions.resolvePolicy (services.BuildServiceProvider())
    Object.ReferenceEquals(resolved, expected) |> should equal true

    let empty = ServiceCollection().BuildServiceProvider()
    Assert.Null(SessionPermissions.resolvePolicy empty)

// ──────────────────────────────────────────────────────────────────────────
// Factory validation

[<Fact>]
let ``spawnSuspendFactory rejects invalid wiring`` () =
    let _, journal = createStores TimeProvider.System

    let runner: SessionActor.SuspendableRunner =
        fun _ _ _ _ _ _ _ _ _ _ _ -> Task.FromResult(Unchecked.defaultof<TurnLoop.TurnLoopCompletion>)

    let store = InMemorySessionStore(InMemoryDatabase()) :> ISessionStore

    let eraMarked: TenantId -> SessionId -> CancellationToken -> Task<bool> =
        fun _ _ _ -> Task.FromResult false

    (fun () ->
        SessionActor.spawnSuspendFactory
            Unchecked.defaultof<ISessionStore>
            tenant
            journal
            (NeverDelay() :> ILlmDelay)
            (TimeSpan.FromMinutes 5.0)
            "production"
            (TimeSpan.FromHours 1.0)
            runner
            (fun _ _ -> None)
            null
            eraMarked
            None
        |> ignore)
    |> should throw typeof<ArgumentNullException>

    (fun () ->
        SessionActor.spawnSuspendFactory
            store
            tenant
            journal
            (NeverDelay() :> ILlmDelay)
            (TimeSpan.FromMinutes 5.0)
            "  "
            (TimeSpan.FromHours 1.0)
            runner
            (fun _ _ -> None)
            null
            eraMarked
            None
        |> ignore)
    |> should throw typeof<ArgumentException>

    (fun () ->
        SessionActor.spawnSuspendFactory
            store
            tenant
            journal
            (NeverDelay() :> ILlmDelay)
            TimeSpan.Zero
            "production"
            (TimeSpan.FromHours 1.0)
            runner
            (fun _ _ -> None)
            null
            eraMarked
            None
        |> ignore)
    |> should throw typeof<ArgumentOutOfRangeException>

    (fun () ->
        SessionActor.spawnSuspendFactory
            store
            tenant
            journal
            (NeverDelay() :> ILlmDelay)
            (TimeSpan.FromMinutes 5.0)
            "production"
            (TimeSpan.FromHours 1.0)
            runner
            Unchecked.defaultof<SessionId -> string -> CompactDeps option>
            null
            eraMarked
            None
        |> ignore)
    |> should throw typeof<ArgumentNullException>

    (fun () ->
        SessionActor.spawnSuspendFactory
            store
            tenant
            journal
            (NeverDelay() :> ILlmDelay)
            (TimeSpan.FromMinutes 5.0)
            "production"
            (TimeSpan.FromHours 1.0)
            runner
            (fun _ _ -> None)
            null
            Unchecked.defaultof<TenantId -> SessionId -> CancellationToken -> Task<bool>>
            None
        |> ignore)
    |> should throw typeof<ArgumentNullException>

// ──────────────────────────────────────────────────────────────────────────
// Usage checkpoints (issue 321): facade turns journal cumulative totals

[<Fact>]
let ``Facade turns journal cumulative UsageEvents replayable after resume`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store
    let invocations = ref []

    let tools =
        makeTools
            [
                "exec", stubTool "exec" "out" invocations
            ]

    let firstCalls =
        ResizeArray<ScriptToolCall>([| ScriptToolCall("c1", "exec") |]) :> IReadOnlyList<ScriptToolCall>

    let client =
        scripted
            [
                ScriptStep.ToolCalls(firstCalls, 10L, 5L)
                ScriptStep.Text("done", 3L, 2L)
            ]

    let service =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true
        invocations.Value.Length |> should equal 1
        client.Calls |> should equal 2

        let events = collectJournal journal created.Id

        let usages =
            events
            |> Seq.choose (fun event ->
                match event with
                | :? UsageEvent as usage when not (isNull (box usage)) -> Some usage
                | _ -> None)
            |> List.ofSeq

        // One boundary checkpoint plus one settle checkpoint, cumulative.
        usages.Length |> should equal 2
        (usages[0].InputTokens, usages[0].OutputTokens) |> should equal (10L, 5L)
        (usages[1].InputTokens, usages[1].OutputTokens) |> should equal (13L, 7L)

        // Simulated resume in a fresh reader over the same store: replay
        // alone yields the real totals, with no in-process accumulation.
        let fresh = collectJournal journal created.Id

        let freshUsages =
            fresh
            |> Seq.choose (fun event ->
                match event with
                | :? UsageEvent as usage when not (isNull (box usage)) -> Some usage
                | _ -> None)
            |> List.ofSeq

        freshUsages.Length |> should equal 2

        let last = freshUsages[freshUsages.Length - 1]
        (last.InputTokens, last.OutputTokens) |> should equal (13L, 7L)
    finally
        stopService service

// ──────────────────────────────────────────────────────────────────────────
// Skill loads (issue 321 revision): facade turns journal through rebinding

/// Builds an async package-entry sequence from path/text pairs.
let private packageEntries (pairs: (string * string) list) : IAsyncEnumerable<AgentPackageEntry> =
    let prepared =
        pairs
        |> List.map (fun (path, text) -> AgentPackageEntry(path, new MemoryStream(Encoding.UTF8.GetBytes text)))
        |> List.toArray

    { new IAsyncEnumerable<AgentPackageEntry> with
        member _.GetAsyncEnumerator(_: CancellationToken) =
            let mutable index = -1

            { new IAsyncEnumerator<AgentPackageEntry> with
                member _.MoveNextAsync() =
                    index <- index + 1
                    ValueTask<bool>(index < prepared.Length)

                member _.Current: AgentPackageEntry = prepared[index]

                member _.DisposeAsync() : ValueTask = ValueTask()
            }
    }

[<Fact>]
let ``Facade turns journal SkillLoadedEvents through the rebound skill tool`` () =
    let store, journal = createStores TimeProvider.System
    let created = createSession store

    // One skill package for this session's agent: the pre-built tool binds
    // a stale turn id on purpose, so the journaled event proves the runner
    // re-keyed it under the running turn.
    let packages =
        InMemoryStoreFactory.packageStore (InMemoryDatabase(TimeProvider.System))

    packages
        .UploadPackage(
            tenant,
            created.AgentId,
            "1.0.0",
            "permissions-skill-tests",
            packageEntries
                [
                    ".agents/skills/deploy/SKILL.md", "# Deploy\nDeploys things.\n"
                    ".agents/skills/deploy/refs/api.md", "api"
                ],
            CancellationToken.None
        )
        .GetAwaiter()
        .GetResult()
    |> ignore

    let hostSeen = ResizeArray<SkillLoadedEvent>()

    let hostOnLoaded =
        Func<SkillLoadedEvent, Task>(fun loaded ->
            hostSeen.Add(loaded)
            Task.CompletedTask)

    let staleTurnId = TurnId.New()

    let skillTool =
        SkillTool.Create(packages, tenant, created.AgentId, created.Id, staleTurnId, hostOnLoaded)

    let tools = makeTools [ SkillTool.ToolName, skillTool ]

    let args = Dictionary<string, obj>() :> IDictionary<string, obj>
    args["name"] <- "deploy" :> obj

    let skillCalls =
        ResizeArray<ScriptToolCall>(
            [|
                ScriptToolCall("c1", SkillTool.ToolName, args)
            |]
        )
        :> IReadOnlyList<ScriptToolCall>

    let client =
        scripted
            [
                ScriptStep.ToolCalls(skillCalls)
                ScriptStep.Text("done")
            ]

    let service =
        startService store journal (productionRunner store journal client tools null) (TimeSpan.FromHours 1.0)

    try
        let child = resolveChild service created.Id
        promptLive store created.Id child "run"

        let settled =
            waitFor (TimeSpan.FromSeconds 10.0) (fun () -> (storedOf store created.Id).State = SessionState.Idle)

        settled |> should equal true
        client.Calls |> should equal 2

        // The host callback still ran through the chained rebinding.
        hostSeen.Count |> should equal 1
        hostSeen[0].SkillName |> should equal "deploy"

        let events = collectJournal journal created.Id

        let skills =
            events
            |> Seq.choose (fun event ->
                match event with
                | :? SkillLoadedEvent as skill when not (isNull (box skill)) -> Some skill
                | _ -> None)
            |> List.ofSeq

        skills.Length |> should equal 1
        skills[0].SkillName |> should equal "deploy"
        skills[0].SessionId |> should equal created.Id

        skills[0].Companions
        |> List.ofSeq
        |> should equal [ ".agents/skills/deploy/refs/api.md" ]

        // Re-keyed under the running turn, never the stale tool bind.
        skills[0].TurnId |> should not' (equal staleTurnId)

        let markers =
            events
            |> Seq.choose (fun event ->
                match event with
                | :? TurnStartedEvent as marker when not (isNull (box marker)) -> Some marker
                | _ -> None)
            |> List.ofSeq

        markers.Length |> should equal 1
        skills[0].TurnId |> should equal markers[0].TurnId

        // Fresh reader over the same store (the simulated resume): replay
        // alone surfaces the skill load.
        let fresh = collectJournal journal created.Id

        let freshSkills =
            fresh
            |> Seq.choose (fun event ->
                match event with
                | :? SkillLoadedEvent as skill when not (isNull (box skill)) -> Some skill
                | _ -> None)
            |> List.ofSeq

        freshSkills.Length |> should equal 1
        freshSkills[0].SkillName |> should equal "deploy"
    finally
        stopService service
