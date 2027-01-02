// SPDX-License-Identifier: Apache-2.0
namespace Legate.Testing

open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Legate
open Xunit

/// One accepted message and the live claim on its turn: what a settlement needs.
[<NoComparison>]
type SettlementWork =
    {
        /// The session holding the message.
        SessionId: SessionId
        /// The accepted message.
        Entry: InboxEntry
        /// The claim on the message's turn.
        Claim: TurnClaim
    }

/// The shared conformance suite for
/// <see cref="T:Legate.ISessionSettlementStore" /> implementations: the first
/// settlement, retries, stale and expired claims, closed sessions, takeovers,
/// tenancy, and the reads. Every rejection is checked for having changed
/// nothing in the turn, the inbox, the session, the journal and the outbox.
///
/// The providers implement these rules separately, so a rule that is missing
/// here can drift apart without notice.
///
/// The three stores must share their backing state. The foreign journal is one
/// of the same kind over other storage.
[<AbstractClass>]
type SessionSettlementStoreConformance
    (
        settlement: ISessionSettlementStore,
        sessionStore: ISessionStore,
        eventStore: ISessionEventStore,
        foreignEventStore: ISessionEventStore,
        clock: TestClock,
        tenant: TenantId
    ) =

    do
        if isNull (box settlement) then
            raise (ArgumentNullException(nameof settlement))

        if isNull (box sessionStore) then
            raise (ArgumentNullException(nameof sessionStore))

        if isNull (box eventStore) then
            raise (ArgumentNullException(nameof eventStore))

        if isNull (box foreignEventStore) then
            raise (ArgumentNullException(nameof foreignEventStore))

        if isNull (box clock) then
            raise (ArgumentNullException(nameof clock))

    let none = CancellationToken.None
    let lease = TimeSpan.FromMinutes 5.
    let otherTenant = TenantId.Create "other"
    let destination = "receiver-a"

    let newKey () = Guid.NewGuid().ToString("N")
    let json (value: obj | null) = JsonSerializer.Serialize value

    let eventJson (event: SessionEvent) =
        JsonSerializer.Serialize<SessionEvent> event

    let sampleSession (owner: TenantId) (options: SessionOptions) : Session =
        {
            Id = SessionId.New()
            Tenant = owner
            AgentId = AgentId.New()
            Title = "settlement"
            State = SessionState.Idle
            CurrentTurnId = Nullable()
            CreatedAt = DateTimeOffset.MinValue
            UpdatedAt = DateTimeOffset.MinValue
            ClosedAt = Nullable()
            WorkspaceBinding = null
            Options = options
            PermissionGrants = ResizeArray<string>() :> IReadOnlyList<string>
        }

    let claimOf (state: TurnLeaseState) : TurnClaim =
        match state with
        | :? TurnLeaseRenewed as renewed -> renewed.Claim
        | :? TurnLeaseHeld as held -> held.Claim
        | _ -> failwith $"Expected a claim, got {state.GetType().Name}."

    let say (sessionId: SessionId) (text: string) (delivery: DeliveryMode) =
        sessionStore.AppendInboxMessage(tenant, sessionId, UserMessagePayload(UserMessage.Text text), delivery, none)

    let claimNext (sessionId: SessionId) (owner: string) =
        sessionStore.ClaimNextTurn(tenant, sessionId, owner, lease, none)

    /// Opens a running session with one message and a claim on its turn.
    let openWork (configure: SessionOptions -> unit) =
        task {
            let options = SessionOptions()
            options.CompletionDestinationId <- destination
            configure options
            let! session = sessionStore.CreateSession(tenant, sampleSession tenant options, none)
            let! entry = say session.Id "first" DeliveryMode.Queue
            let! state = claimNext session.Id "owner-a"
            let! _ = sessionStore.UpdateSessionState(tenant, session.Id, SessionState.Running, none)

            return
                {
                    SessionId = session.Id
                    Entry = entry
                    Claim = claimOf state
                }
        }

    let resultOf (status: TurnStatus) : TurnResult =
        {
            AssistantText = $"text of {status}"
            Status = status
            Iterations = 3
            Usage =
                {
                    InputTokens = 40L
                    OutputTokens = 30L
                    CachedInputTokens = 20L
                    CacheWriteInputTokens = 10L
                }
            Outcome =
                match status with
                | TurnStatus.Failed -> TurnFailed("broken") :> TurnOutcome
                | TurnStatus.Aborted -> TurnAborted(StopCause.ExplicitAbort, "stopped") :> TurnOutcome
                | _ -> TurnFinished("done") :> TurnOutcome
        }

    let terminalEvent (work: SettlementWork) (status: TurnStatus) : SessionEvent =
        let turn = work.Claim.TurnId

        match status with
        | TurnStatus.Failed -> TurnFailedEvent(work.SessionId, turn, Nullable(), clock.Instant, "broken")
        | TurnStatus.Aborted ->
            TurnAbortedEvent(work.SessionId, turn, Nullable(), clock.Instant, StopCause.ExplicitAbort, "stopped")
        | _ -> TurnCompletedEvent(work.SessionId, turn, Nullable(), clock.Instant)

    let requestWith
        (work: SettlementWork)
        (execution: TurnId)
        (result: TurnResult)
        (key: string)
        (event: SessionEvent)
        =
        SessionSettlementRequest(
            work.SessionId,
            work.Entry.Position,
            work.Claim,
            Nullable execution,
            result,
            key,
            event
        )

    let requestFor (work: SettlementWork) (status: TurnStatus) (key: string) =
        requestWith work work.Claim.TurnId (resultOf status) key (terminalEvent work status)

    let admit (work: SettlementWork) =
        settlement.AdmitExecution(tenant, work.SessionId, work.Entry.Position, work.Claim, none)

    let settle (request: SessionSettlementRequest) =
        settlement.SettleExecution(tenant, request, none)

    /// Admits the work and settles it as completed under a fresh key.
    let finish (work: SettlementWork) =
        task {
            let! admitted = admit work
            Assert.True(admitted, "The live claim was refused.")
            let! applied = settle (requestFor work TurnStatus.Completed (newKey ()))
            Assert.Equal(SessionSettlementStatus.Applied, applied.Status)
            return applied
        }

    let readSession (sessionId: SessionId) =
        task {
            match! sessionStore.GetSession(tenant, sessionId, none) with
            | null -> return failwith "The session is missing."
            | session -> return session
        }

    let holds (claim: TurnClaim) =
        task {
            let! state = sessionStore.VerifyClaim(tenant, claim, none)
            return state :? TurnLeaseHeld
        }

    let journal (sessionId: SessionId) =
        task {
            match! eventStore.Replay(tenant, sessionId, 0L, 1000, none) with
            | :? EventReplayPage as page -> return page.Events |> Seq.map eventJson |> Seq.toList
            | :? EventReplayEndOfStream -> return []
            | outcome -> return [ outcome.GetType().Name ]
        }

    /// The session's undelivered completions. Reading them leases them, so a
    /// second read within the lease finds none.
    let outbox (sessionId: SessionId) =
        task {
            let! rows = sessionStore.ClaimCompletionOutbox("settlement-suite", 1000, lease, none)
            return rows |> Seq.filter (fun row -> row.SessionId = sessionId) |> Seq.toList
        }

    /// Everything the contracts show of the session, the entries and the
    /// claims. The outbox has no read without effects and is checked apart.
    let observe (sessionId: SessionId) (entries: InboxEntry list) (claims: TurnClaim list) =
        task {
            let seen = ResizeArray<string>()
            let! session = readSession sessionId
            seen.Add $"session {json session}"

            for entry in entries do
                let! stored = settlement.TryReadEntry(tenant, sessionId, entry.Position, none)
                let! committed = settlement.TryReadCommitted(tenant, sessionId, entry.Position, none)
                seen.Add $"entry {entry.Position} {json stored}"
                seen.Add $"settlement {entry.Position} {json committed}"

            let! pending = sessionStore.ReadPendingInbox(tenant, sessionId, none)
            seen.Add $"pending {json pending}"

            for claim in claims do
                let! state = sessionStore.VerifyClaim(tenant, claim, none)

                let held =
                    match state with
                    | :? TurnLeaseHeld as held -> json held.Claim
                    | _ -> ""

                seen.Add $"claim {claim.Token} {state.GetType().Name} {held}"

            let! events = journal sessionId

            for event in events do
                seen.Add $"event {event}"

            return String.Join("\n", seen)
        }

    /// Runs a call that must change nothing. Time moves on first, so that even
    /// a rewritten timestamp shows.
    let unchanged (observed: unit -> Task<string>) (call: unit -> Task<'T>) =
        task {
            let! before = observed ()
            clock.Advance(TimeSpan.FromSeconds 1.)
            let! result = call ()
            let! after = observed ()
            Assert.Equal(before, after)
            return result
        }

    let assertRejected (state: SessionState) (outcome: SessionSettlementOutcome) =
        Assert.Equal(SessionSettlementStatus.Rejected, outcome.Status)
        Assert.Equal(state, outcome.State)
        Assert.Null outcome.Result
        Assert.Null outcome.Completion
        Assert.Null outcome.Following
        Assert.Empty outcome.Events

    /// Starts every call at the same moment, each on its own thread.
    let together (calls: (unit -> Task<'T>) list) =
        task {
            use start = new Barrier(calls.Length)

            return!
                calls
                |> List.map (fun call ->
                    Task.Factory.StartNew(
                        (fun () ->
                            start.SignalAndWait()
                            call().GetAwaiter().GetResult()),
                        none,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    ))
                |> Task.WhenAll
        }

    /// The settlement store under test.
    member _.Settlement = settlement

    /// The session store over the same backing state.
    member _.SessionStore = sessionStore

    /// The event store over the same backing state.
    member _.EventStore = eventStore

    /// The clock the implementation reads.
    member _.Clock = clock

    /// The primary tenant every row belongs to.
    member _.Tenant = tenant

    /// Constructs the suite in the primary tenant.
    new(settlement, sessionStore, eventStore, foreignEventStore, clock) =
        SessionSettlementStoreConformance(
            settlement,
            sessionStore,
            eventStore,
            foreignEventStore,
            clock,
            TenantId.Create "conformance"
        )

    // ── The journal ──

    [<Fact>]
    member _.``Only a journal over the same storage is supported``() =
        Assert.True(settlement.SupportsSettlementJournal eventStore)
        Assert.False(settlement.SupportsSettlementJournal foreignEventStore)

    /// A cleaned-up journal reads as expired until something is appended.
    [<Fact>]
    member _.``A terminal event reopens a journal that was cleaned up``() =
        task {
            let! work = openWork ignore

            let first =
                TextDeltaEvent(work.SessionId, work.Claim.TurnId, Nullable(), clock.Instant, "text") :> SessionEvent

            let! _ = eventStore.Append(tenant, work.SessionId, work.Claim.Token, [| first |], none)
            let! cleanup = eventStore.TryClaimCleanup(tenant, work.SessionId, "cleaner", lease, none)
            let token = (cleanup :?> EventCleanupClaimed).Claim.Token
            let! _ = eventStore.CompleteCleanup(tenant, work.SessionId, token, "archive/1", none)
            let! expired = journal work.SessionId
            Assert.Equal<string list>([ nameof EventReplayJournalExpired ], expired)

            let! applied = finish work
            let! events = journal work.SessionId
            Assert.Equal<string list>(applied.Events |> Seq.map eventJson |> Seq.toList, events)
            Assert.Single events |> ignore
        }

    [<Fact>]
    member _.``An event that does not end a turn is left out and does not stop the settlement``() =
        task {
            let! work = openWork ignore
            let! _ = admit work
            let key = newKey ()

            let event =
                TextDeltaEvent(work.SessionId, work.Claim.TurnId, Nullable(), clock.Instant, "text")

            let! applied = settle (requestWith work work.Claim.TurnId (resultOf TurnStatus.Completed) key event)

            Assert.Equal(SessionSettlementStatus.Applied, applied.Status)
            Assert.NotNull applied.JournalReason
            Assert.Empty applied.Events
            let! events = journal work.SessionId
            Assert.Empty events
            let! rows = outbox work.SessionId
            Assert.Equal(key, (Assert.Single rows).IdempotencyKey)
        }

    // ── The first settlement ──

    [<Theory>]
    [<InlineData(TurnStatus.Completed)>]
    [<InlineData(TurnStatus.Failed)>]
    [<InlineData(TurnStatus.Aborted)>]
    member _.``The first settlement commits turn, inbox, session, journal and outbox together``(status: TurnStatus) =
        task {
            let! work = openWork ignore
            let! admitted = admit work
            let! again = admit work
            Assert.True admitted
            Assert.True(again, "The same claim can admit its entry twice.")
            clock.Advance(TimeSpan.FromSeconds 1.)
            let key = newKey ()

            let! applied = settle (requestFor work status key)

            Assert.Equal(SessionSettlementStatus.Applied, applied.Status)
            Assert.Equal(SessionState.Idle, applied.State)
            Assert.Equal(json (resultOf status), json applied.Result)
            Assert.Null applied.Following
            Assert.Null applied.JournalReason

            let! session = readSession work.SessionId
            Assert.Equal(SessionState.Idle, session.State)
            Assert.False session.CurrentTurnId.HasValue
            Assert.False session.ClosedAt.HasValue
            Assert.Equal(clock.Instant, session.UpdatedAt)

            let! held = holds work.Claim
            Assert.False(held, "The claim outlived its turn.")
            let! pending = sessionStore.ReadPendingInbox(tenant, work.SessionId, none)
            Assert.Empty pending

            let event = Assert.Single applied.Events
            Assert.Equal(Nullable 1L, event.Sequence)
            let! events = journal work.SessionId
            Assert.Equal<string list>([ eventJson event ], events)

            let! rows = outbox work.SessionId
            let row = Assert.Single rows
            Assert.Equal(tenant, row.Tenant)
            Assert.Equal(destination, row.DestinationId)
            Assert.Equal(key, row.IdempotencyKey)
            Assert.False row.Delivered
            Assert.Equal(json applied.Completion, json row.Completion)
            Assert.Equal(json (resultOf status), json row.Completion.TurnResult)
        }

    [<Fact>]
    member _.``A session without a destination settles without a completion``() =
        task {
            let! work = openWork (fun options -> options.CompletionDestinationId <- Unchecked.defaultof<string>)
            let! applied = finish work
            Assert.Null applied.Completion
            let! rows = outbox work.SessionId
            Assert.Empty rows
        }

    [<Fact>]
    member _.``Queued work keeps the claim and follows with interrupts first``() =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Queue
            let! urgent = say work.SessionId "urgent" DeliveryMode.Interrupt

            let! first = finish work
            Assert.Equal(SessionState.Running, first.State)
            Assert.Equal(json urgent, json first.Following)
            let! session = readSession work.SessionId
            Assert.Equal(SessionState.Running, session.State)
            Assert.Equal(Nullable work.Claim.TurnId, session.CurrentTurnId)
            let! held = holds work.Claim
            Assert.True(held, "Queued work lost the claim.")

            let! second = finish { work with Entry = urgent }
            Assert.Equal(json queued, json second.Following)

            let! last = finish { work with Entry = queued }
            Assert.Equal(SessionState.Idle, last.State)
            Assert.Null last.Following
            let! held = holds work.Claim
            Assert.False(held, "The claim outlived the last entry.")
            let! rows = outbox work.SessionId
            Assert.Equal(3, rows.Length)
            let! events = journal work.SessionId
            Assert.Equal(3, events.Length)
        }

    /// Closing a session forgets its grants, whoever closes it.
    [<Theory>]
    [<InlineData(TurnStatus.Completed, SessionState.Closed)>]
    [<InlineData(TurnStatus.Failed, SessionState.Idle)>]
    [<InlineData(TurnStatus.Aborted, SessionState.Idle)>]
    member _.``Only a completed turn closes an auto-close session and forgets its grants``
        (status: TurnStatus, state: SessionState)
        =
        task {
            let! work = openWork (fun options -> options.AutoClose <- true)
            let! _ = sessionStore.GrantSessionTool(tenant, work.SessionId, "exec", none)
            let! _ = admit work

            let! applied = settle (requestFor work status (newKey ()))

            Assert.Equal(SessionSettlementStatus.Applied, applied.Status)
            Assert.Equal(state, applied.State)
            let! session = readSession work.SessionId
            Assert.Equal(state, session.State)
            let closed = (state = SessionState.Closed)
            Assert.Equal((if closed then Nullable clock.Instant else Nullable()), session.ClosedAt)
            Assert.Equal<string>((if closed then [||] else [| "exec" |]), session.PermissionGrants)
            let! held = holds work.Claim
            Assert.False held
        }

    /// The decision is retired under the same claim, so it has to survive.
    [<Fact>]
    member _.``A decided control target keeps its claim until it is retired``() =
        task {
            let control = sessionStore :?> ISessionAbortControlStore
            let! work = openWork ignore
            let turn, position = work.Claim.TurnId, work.Entry.Position
            let! _ = control.BindControlTarget(tenant, work.SessionId, turn, position, work.Claim, none)

            let! _ =
                control.TryDecideControlTarget(
                    tenant,
                    work.SessionId,
                    turn,
                    position,
                    work.Claim,
                    "decision",
                    TurnStatus.Completed,
                    Nullable(),
                    null,
                    none
                )

            let! applied = finish work
            Assert.Equal(SessionState.Idle, applied.State)
            let! held = holds work.Claim
            Assert.True(held, "The claim was gone before the decision was retired.")

            let! retired =
                control.RetireControlTarget(tenant, work.SessionId, turn, position, work.Claim, "decision", none)

            Assert.Equal(ControlOperationOutcome.Applied, retired.Outcome)
            let! settled = sessionStore.SettleTurn(tenant, work.Claim, TurnStatus.Completed, null, none)
            Assert.IsType<TurnSettled>(settled) |> ignore
        }

    // ── Retries ──

    [<Fact>]
    member _.``An identical retry returns the first outcome and changes nothing``() =
        task {
            let! work = openWork ignore
            let! _ = admit work
            let key = newKey ()
            let! applied = settle (requestFor work TurnStatus.Completed key)

            let! again =
                unchanged (fun () -> observe work.SessionId [ work.Entry ] [ work.Claim ]) (fun () ->
                    settle (requestFor work TurnStatus.Completed key))

            Assert.Equal(SessionSettlementStatus.AlreadyApplied, again.Status)
            Assert.Equal(applied.State, again.State)
            Assert.Equal(json applied.Result, json again.Result)
            Assert.Equal(json applied.Completion, json again.Completion)
            Assert.Null again.Following
            Assert.Empty again.Events
            let! rows = outbox work.SessionId
            Assert.Equal(key, (Assert.Single rows).IdempotencyKey)
        }

    /// A queued entry keeps the claim alive, so only the conflict can reject.
    [<Theory>]
    [<InlineData("verdict")>]
    [<InlineData("key")>]
    [<InlineData("execution")>]
    member _.``A conflicting retry is rejected and changes nothing``(difference: string) =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Queue
            let! _ = admit work
            let key = newKey ()
            let! _ = settle (requestFor work TurnStatus.Completed key)

            let conflicting =
                match difference with
                | "verdict" -> requestFor work TurnStatus.Failed key
                | "key" -> requestFor work TurnStatus.Completed (newKey ())
                | _ ->
                    requestWith
                        work
                        (TurnId.New())
                        (resultOf TurnStatus.Completed)
                        key
                        (terminalEvent work TurnStatus.Completed)

            let! rejected =
                unchanged (fun () -> observe work.SessionId [ work.Entry; queued ] [ work.Claim ]) (fun () ->
                    settle conflicting)

            assertRejected SessionState.Running rejected
            let! rows = outbox work.SessionId
            Assert.Equal(key, (Assert.Single rows).IdempotencyKey)
        }

    /// The key identifies one completion, so two sessions cannot share it. A
    /// store may keep keys apart by tenant, but never returns the other row.
    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    member _.``A completion key never returns the completion of another session``(acrossTenants: bool) =
        task {
            let owner = if acrossTenants then otherTenant else tenant
            let key = newKey ()
            let! stranger = sessionStore.CreateSession(owner, sampleSession owner (SessionOptions()), none)

            let! _ =
                sessionStore.EnqueueCompletionOutbox(
                    owner,
                    "receiver-b",
                    {
                        SessionId = stranger.Id
                        TurnResult = resultOf TurnStatus.Failed
                        Metadata = null
                        IdempotencyKey = key
                    },
                    none
                )

            let! work = openWork ignore
            let! _ = admit work
            let! before = observe work.SessionId [ work.Entry ] [ work.Claim ]
            clock.Advance(TimeSpan.FromSeconds 1.)
            let! outcome = settle (requestFor work TurnStatus.Completed key)

            if acrossTenants && outcome.Status = SessionSettlementStatus.Applied then
                match outcome.Completion with
                | null -> failwith "The completion is missing."
                | completion -> Assert.Equal(work.SessionId, completion.SessionId)

                let! rows = outbox work.SessionId
                Assert.Equal(tenant, (Assert.Single rows).Tenant)
            else
                assertRejected SessionState.Running outcome
                let! after = observe work.SessionId [ work.Entry ] [ work.Claim ]
                Assert.Equal(before, after)
                let! _ = finish work
                let! rows = outbox work.SessionId
                Assert.Single rows |> ignore
        }

    // ── Authority ──

    [<Theory>]
    [<InlineData("token")>]
    [<InlineData("turn")>]
    member _.``A stale claim admits and settles nothing``(difference: string) =
        task {
            let! work = openWork ignore

            let stale =
                match difference with
                | "token" -> { work.Claim with Token = "stale" }
                | _ ->
                    { work.Claim with
                        TurnId = TurnId.New()
                    }

            let observed () =
                observe work.SessionId [ work.Entry ] [ work.Claim ]

            let! refused = unchanged observed (fun () -> admit { work with Claim = stale })
            Assert.False refused

            // The owner's admission does not authorize anyone else.
            let! admitted = admit work
            Assert.True admitted

            let! rejected =
                unchanged observed (fun () ->
                    settle (requestFor { work with Claim = stale } TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Running rejected
            let! rows = outbox work.SessionId
            Assert.Empty rows
            let! _ = finish work
            ()
        }

    /// Nobody has taken over yet, but the owner can no longer know that.
    [<Fact>]
    member _.``An expired claim admits and settles nothing``() =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Queue
            let! admitted = admit work
            Assert.True admitted
            clock.Advance(lease + lease)

            let observed () =
                observe work.SessionId [ work.Entry; queued ] [ work.Claim ]

            let! refused = unchanged observed (fun () -> admit { work with Entry = queued })
            Assert.False refused

            let! rejected = unchanged observed (fun () -> settle (requestFor work TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Running rejected
            let! rows = outbox work.SessionId
            Assert.Empty rows
        }

    [<Fact>]
    member _.``An execution that was not admitted cannot settle``() =
        task {
            let! work = openWork ignore

            let! rejected =
                unchanged (fun () -> observe work.SessionId [ work.Entry ] [ work.Claim ]) (fun () ->
                    settle (requestFor work TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Running rejected
            let! rows = outbox work.SessionId
            Assert.Empty rows
        }

    [<Fact>]
    member _.``An unknown position cannot be admitted or settled``() =
        task {
            let! work = openWork ignore

            let unknown =
                { work with
                    Entry =
                        { work.Entry with
                            Position = work.Entry.Position + 100L
                        }
                }

            let observed () =
                observe work.SessionId [ work.Entry; unknown.Entry ] [ work.Claim ]

            let! refused = unchanged observed (fun () -> admit unknown)
            Assert.False refused

            let! rejected = unchanged observed (fun () -> settle (requestFor unknown TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Running rejected
        }

    [<Fact>]
    member _.``A closed session admits and settles nothing``() =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Queue
            let! admitted = admit work
            Assert.True admitted
            let! _ = sessionStore.CloseSession(tenant, work.SessionId, none)

            let observed () =
                observe work.SessionId [ work.Entry; queued ] [ work.Claim ]

            let! refused = unchanged observed (fun () -> admit { work with Entry = queued })
            Assert.False refused

            let! rejected = unchanged observed (fun () -> settle (requestFor work TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Closed rejected
            let! rows = outbox work.SessionId
            Assert.Empty rows
        }

    // ── Takeover ──

    /// The reply resumes the same turn under a new claim. What the old owner
    /// had admitted stays closed to the new one.
    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    member _.``After a takeover only the new owner settles``(admittedBefore: bool) =
        task {
            let! work = openWork ignore

            if admittedBefore then
                let! admitted = admit work
                Assert.True admitted

            clock.Advance(lease + lease)

            let! reply =
                sessionStore.AppendInboxMessage(
                    tenant,
                    work.SessionId,
                    ReplyPayload(PermissionDecision("request-1", PermissionDecisionKind.AllowOnce)),
                    DeliveryMode.Queue,
                    none
                )

            let! state = claimNext work.SessionId "owner-b"
            let taken = claimOf state
            Assert.Equal(work.Claim.TurnId, taken.TurnId)

            let observed () =
                observe work.SessionId [ work.Entry; reply ] [ work.Claim; taken ]

            let! refused = unchanged observed (fun () -> admit work)
            Assert.False refused

            let! rejected = unchanged observed (fun () -> settle (requestFor work TurnStatus.Completed (newKey ())))

            assertRejected SessionState.Running rejected

            if admittedBefore then
                let! adopted = unchanged observed (fun () -> admit { work with Claim = taken })
                Assert.False adopted

            let! applied =
                finish
                    { work with
                        Claim = taken
                        Entry = (if admittedBefore then reply else work.Entry)
                    }

            let! late = unchanged observed (fun () -> settle (requestFor work TurnStatus.Failed (newKey ())))

            assertRejected SessionState.Idle late
            let! rows = outbox work.SessionId
            Assert.Equal(json applied.Completion, json (Assert.Single rows).Completion)
            let! events = journal work.SessionId
            Assert.Single events |> ignore
        }

    [<Fact>]
    member _.``A takeover race has one winner and the old owner has no effects``() =
        task {
            for _ in 1..4 do
                let! work = openWork ignore
                let! next = say work.SessionId "next" DeliveryMode.Queue
                let! _ = admit work
                clock.Advance(lease + lease)

                let! outcomes =
                    together
                        [
                            for index in 1..4 do
                                fun () ->
                                    task {
                                        let! outcome = settle (requestFor work TurnStatus.Completed (newKey ()))
                                        return Choice1Of2 outcome
                                    }

                                fun () ->
                                    task {
                                        let! state = claimNext work.SessionId $"owner-{index}"
                                        return Choice2Of2 state
                                    }
                        ]

                let winners = ResizeArray<TurnClaim>()

                for outcome in outcomes do
                    match outcome with
                    | Choice1Of2 settled -> Assert.Equal(SessionSettlementStatus.Rejected, settled.Status)
                    | Choice2Of2(:? TurnLeaseRenewed as renewed) -> winners.Add renewed.Claim
                    | Choice2Of2 _ -> ()

                let winner =
                    { work with
                        Claim = Assert.Single winners
                        Entry = next
                    }

                let! applied = finish winner
                let! lost = settlement.TryReadCommitted(tenant, work.SessionId, work.Entry.Position, none)
                Assert.Null lost
                let! rows = outbox work.SessionId
                Assert.Equal(json applied.Completion, json (Assert.Single rows).Completion)
                let! events = journal work.SessionId
                Assert.Single events |> ignore
        }

    /// The lease ends while the settlement runs, so either side can be first.
    [<Fact>]
    member _.``A settlement that races a takeover commits completely or not at all``() =
        task {
            for _ in 1..8 do
                let! work = openWork ignore
                let! _ = say work.SessionId "next" DeliveryMode.Queue
                let! _ = admit work
                let request = requestFor work TurnStatus.Completed (newKey ())

                let! outcomes =
                    together
                        [
                            fun () ->
                                task {
                                    let! outcome = settle request
                                    return Choice1Of2 outcome
                                }
                            fun () ->
                                task {
                                    clock.Advance(lease + lease)
                                    let! state = claimNext work.SessionId "owner-b"
                                    return Choice2Of2 state
                                }
                        ]

                let! committed = settlement.TryReadCommitted(tenant, work.SessionId, work.Entry.Position, none)
                let! rows = outbox work.SessionId
                let! events = journal work.SessionId

                for outcome in outcomes do
                    match outcome with
                    | Choice1Of2 settled when settled.Status = SessionSettlementStatus.Applied ->
                        Assert.NotNull committed
                        Assert.Equal(request.CompletionKey, (Assert.Single rows).IdempotencyKey)
                        Assert.Single events |> ignore
                    | Choice1Of2 settled ->
                        Assert.Equal(SessionSettlementStatus.Rejected, settled.Status)
                        Assert.Null committed
                        Assert.Empty rows
                        Assert.Empty events
                    | Choice2Of2 state -> Assert.IsType<TurnLeaseRenewed>(state) |> ignore
        }

    [<Fact>]
    member _.``Concurrent settlements of one entry have one winner``() =
        task {
            let! work = openWork ignore
            let! _ = admit work

            let! outcomes =
                together
                    [
                        for index in 1..8 do
                            let status =
                                if index % 2 = 0 then
                                    TurnStatus.Completed
                                else
                                    TurnStatus.Failed

                            let request = requestFor work status (newKey ())
                            fun () -> settle request
                    ]

            let applied, others =
                outcomes
                |> Array.partition (fun outcome -> outcome.Status = SessionSettlementStatus.Applied)

            let winner = Assert.Single applied
            Assert.All(others, assertRejected SessionState.Idle)

            match! settlement.TryReadCommitted(tenant, work.SessionId, work.Entry.Position, none) with
            | null -> failwith "The winning settlement is missing."
            | committed -> Assert.Equal(json winner.Result, json committed.Result)

            let! rows = outbox work.SessionId
            Assert.Equal(json winner.Completion, json (Assert.Single rows).Completion)
            let! events = journal work.SessionId
            Assert.Single events |> ignore
        }

    // ── Tenancy ──

    [<Fact>]
    member _.``Another tenant can neither read, admit nor settle``() =
        task {
            let! work = openWork ignore
            let request = requestFor work TurnStatus.Completed (newKey ())

            let observed () =
                observe work.SessionId [ work.Entry ] [ work.Claim ]

            let! _ =
                unchanged observed (fun () ->
                    Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                        settlement.AdmitExecution(otherTenant, work.SessionId, work.Entry.Position, work.Claim, none)))

            let! _ = admit work

            let! _ =
                unchanged observed (fun () ->
                    Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                        settlement.SettleExecution(otherTenant, request, none)))

            let! _ = finish work
            let! entry = settlement.TryReadEntry(otherTenant, work.SessionId, work.Entry.Position, none)
            Assert.Null entry
            let! committed = settlement.TryReadCommitted(otherTenant, work.SessionId, work.Entry.Position, none)
            Assert.Null committed
        }

    // ── Reads ──

    [<Fact>]
    member _.``Entries are readable while pending and after they are consumed``() =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Inject

            let read (entry: InboxEntry) =
                settlement.TryReadEntry(tenant, work.SessionId, entry.Position, none)

            let! pending = read queued
            Assert.Equal(json queued, json pending)

            let! _ = finish work
            let! _ = finish { work with Entry = queued }

            for entry in [ work.Entry; queued ] do
                let! consumed = read entry
                Assert.Equal(json { entry with Consumed = true }, json consumed)

            let! unknown =
                read
                    { queued with
                        Position = queued.Position + 100L
                    }

            Assert.Null unknown
            let! elsewhere = settlement.TryReadEntry(tenant, SessionId.New(), queued.Position, none)
            Assert.Null elsewhere
        }

    [<Fact>]
    member _.``A position reads as unsettled until its settlement commits``() =
        task {
            let! work = openWork ignore
            let! queued = say work.SessionId "queued" DeliveryMode.Queue

            let read (entry: InboxEntry) =
                settlement.TryReadCommitted(tenant, work.SessionId, entry.Position, none)

            let! before = read work.Entry
            Assert.Null before
            let! _ = admit work
            let! admitted = read work.Entry
            Assert.Null admitted

            let! applied = finish work
            let! _ = finish { work with Entry = queued }

            match! read work.Entry with
            | null -> failwith "The settlement is missing."
            | committed ->
                Assert.Equal(applied.State, committed.State)
                Assert.Equal(json applied.Result, json committed.Result)
                Assert.Equal(json applied.Completion, json committed.Completion)
                Assert.Equal(json applied.Following, json committed.Following)

            let! elsewhere = settlement.TryReadCommitted(tenant, SessionId.New(), work.Entry.Position, none)
            Assert.Null elsewhere
        }

    // ── Arguments ──

    [<Theory>]
    [<InlineData(TurnStatus.Pending)>]
    [<InlineData(TurnStatus.Running)>]
    [<InlineData(TurnStatus.Suspended)>]
    member _.``Only a terminal result settles``(status: TurnStatus) =
        task {
            let! work = openWork ignore
            let! _ = admit work

            let! _ =
                unchanged (fun () -> observe work.SessionId [ work.Entry ] [ work.Claim ]) (fun () ->
                    Assert.ThrowsAsync<ArgumentException>(fun () -> settle (requestFor work status (newKey ()))))

            let! _ = finish work
            ()
        }

    [<Fact>]
    member _.``A blank completion key is refused``() =
        task {
            let! work = openWork ignore
            let! _ = admit work

            let! _ =
                unchanged (fun () -> observe work.SessionId [ work.Entry ] [ work.Claim ]) (fun () ->
                    Assert.ThrowsAsync<ArgumentException>(fun () -> settle (requestFor work TurnStatus.Completed " ")))

            ()
        }
