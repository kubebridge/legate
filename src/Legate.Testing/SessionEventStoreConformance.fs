// SPDX-License-Identifier: Apache-2.0
namespace Legate.Testing

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Legate
open Xunit

/// The shared conformance suite for
/// <see cref="T:Legate.ISessionEventStore" /> implementations: sequences,
/// batch atomicity, the claim fence (a stale token writes nothing), replay
/// outcomes, and the cleanup lease. The suite needs both the event store
/// and the session store over the same backing state, because appends
/// fence on the session store's live claim token.
[<AbstractClass>]
type SessionEventStoreConformance
    (eventStore: ISessionEventStore, sessionStore: ISessionStore, clock: TestClock, tenant: TenantId) =

    do
        if isNull (box eventStore) then
            raise (ArgumentNullException(nameof eventStore))

        if isNull (box sessionStore) then
            raise (ArgumentNullException(nameof sessionStore))

    /// The event store under test.
    member this.EventStore = eventStore

    /// The session store over the same backing state, the fence source.
    member this.SessionStore = sessionStore

    /// The clock the implementation reads.
    member this.Clock = clock

    /// The primary tenant every row belongs to.
    member this.Tenant = tenant

    /// The second tenant proving isolation.
    member this.OtherTenant = TenantId.Create "other"

    /// Constructs the suite over the stores and clock, in the primary
    /// tenant.
    new(eventStore, sessionStore, clock) =
        SessionEventStoreConformance(eventStore, sessionStore, clock, TenantId.Create "conformance")

    /// Creates a session and claims its turn, returning the session id and
    /// the live claim token, the state every append fences on.
    member this.ClaimedSession() =
        task {
            let session =
                {
                    Id = SessionId.New()
                    Tenant = tenant
                    AgentId = AgentId.New()
                    Title = "events"
                    State = SessionState.Idle
                    CurrentTurnId = Nullable()
                    CreatedAt = DateTimeOffset.MinValue
                    UpdatedAt = DateTimeOffset.MinValue
                    ClosedAt = Nullable()
                    WorkspaceBinding = null
                    Options = SessionOptions()
                    PermissionGrants = ResizeArray<string>() :> IReadOnlyList<string>
                }

            let! created = sessionStore.CreateSession(tenant, session, CancellationToken.None)

            let message = UserMessagePayload(UserMessage.Text("journal")) :> InboxPayload

            let! _ =
                sessionStore.AppendInboxMessage(tenant, created.Id, message, DeliveryMode.Queue, CancellationToken.None)

            let! claimed =
                sessionStore.ClaimNextTurn(
                    tenant,
                    created.Id,
                    "event-owner",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            let claim = (claimed :?> TurnLeaseRenewed).Claim
            return (created.Id, claim)
        }

    /// One delta event the suite appends.
    member this.Delta(sessionId: SessionId, turnId: TurnId) =
        TextDeltaEvent(sessionId, turnId, Nullable(), DateTimeOffset.MinValue, "delta") :> SessionEvent

    [<Fact>]
    member this.``Append assigns gap-free per-session sequences``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let first = this.Delta(sessionId, claim.TurnId)

            let second = this.Delta(sessionId, claim.TurnId)

            let! outcome =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    ([ first; second ] :> IReadOnlyList<_>),
                    CancellationToken.None
                )

            match outcome with
            | :? EventAppended as appended ->
                let sequences =
                    appended.Events |> Seq.map (fun event -> event.Sequence.Value) |> Seq.toList

                Assert.Equal<int64 list>([ 1L; 2L ], sequences)
            | _ -> failwith "expected the appended outcome"
        }

    [<Fact>]
    member this.``Appends across batches continue the per-session sequence``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let first =
                ([
                    this.Delta(sessionId, claim.TurnId)
                    this.Delta(sessionId, claim.TurnId)
                ]
                :> IReadOnlyList<_>)

            let! firstOutcome = eventStore.Append(tenant, sessionId, claim.Token, first, CancellationToken.None)

            match firstOutcome with
            | :? EventAppended as appended ->
                let sequences =
                    appended.Events |> Seq.map (fun event -> event.Sequence.Value) |> Seq.toList

                Assert.Equal<int64 list>([ 1L; 2L ], sequences)
            | _ -> failwith "expected the first batch appended"

            let second =
                ([
                    this.Delta(sessionId, claim.TurnId)
                    this.Delta(sessionId, claim.TurnId)
                ]
                :> IReadOnlyList<_>)

            let! secondOutcome = eventStore.Append(tenant, sessionId, claim.Token, second, CancellationToken.None)

            match secondOutcome with
            | :? EventAppended as appended ->
                let sequences =
                    appended.Events |> Seq.map (fun event -> event.Sequence.Value) |> Seq.toList

                Assert.Equal<int64 list>([ 3L; 4L ], sequences)
            | _ -> failwith "expected the second batch appended"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page ->
                let sequences =
                    page.Events |> Seq.map (fun event -> event.Sequence.Value) |> Seq.toList

                Assert.Equal<int64 list>([ 1L; 2L; 3L; 4L ], sequences)
            | _ -> failwith "expected the ordered replay"
        }

    [<Fact>]
    member this.``A stale claim token writes nothing``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let! rejected =
                eventStore.Append(
                    tenant,
                    sessionId,
                    "stale-token",
                    [ this.Delta(sessionId, claim.TurnId) ],
                    CancellationToken.None
                )

            Assert.True(rejected :? EventAppendRejected)

            let! replay = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replay with
            | :? EventReplayEndOfStream -> ()
            | _ -> failwith "expected end of stream after the rejected append"
        }

    [<Fact>]
    member this.``Replay pages by cursor and ends of stream``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let batch =
                ([
                    for _index in 1..3 -> this.Delta(sessionId, claim.TurnId)
                ]
                :> IReadOnlyList<_>)

            let! appended = eventStore.Append(tenant, sessionId, claim.Token, batch, CancellationToken.None)

            let! _stamped = Task.FromResult((appended :?> EventAppended).Events)

            let! first = eventStore.Replay(tenant, sessionId, 0L, 2, CancellationToken.None)

            match first with
            | :? EventReplayPage as page ->
                Assert.Equal(2, page.Events.Count)
                Assert.Equal(2L, page.NextCursor.Value)
            | _ -> failwith "expected the first page"

            let cursor = (first :?> EventReplayPage).NextCursor.Value
            let! second = eventStore.Replay(tenant, sessionId, cursor, 2, CancellationToken.None)

            match second with
            | :? EventReplayPage as page -> Assert.Equal(1, page.Events.Count)
            | :? EventReplayEndOfStream -> ()
            | _ -> failwith "expected the tail"

            let! unknown = eventStore.Replay(this.OtherTenant, sessionId, 0L, 2, CancellationToken.None)

            let unknownOutcome: EventReplayOutcome = unknown
            Assert.True(unknownOutcome :? EventReplayUnknownSession)
        }

    [<Fact>]
    member this.``Replay at the end cursor yields EndOfStream``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let batch = ([ this.Delta(sessionId, claim.TurnId) ] :> IReadOnlyList<_>)

            let! appended = eventStore.Append(tenant, sessionId, claim.Token, batch, CancellationToken.None)

            Assert.True(appended :? EventAppended)

            // The cursor at the last sequence is exhausted: there is
            // nothing strictly greater left to page.
            let! drained = eventStore.Replay(tenant, sessionId, 1L, 10, CancellationToken.None)

            Assert.True(drained :? EventReplayEndOfStream)

            // A cursor past the end resolves the same way: no
            // malformed-cursor branch exists.
            let! beyond = eventStore.Replay(tenant, sessionId, 99L, 10, CancellationToken.None)

            Assert.True(beyond :? EventReplayEndOfStream)
        }

    [<Fact>]
    member this.``Cleanup lease is single-winner and fenced``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let! appended =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    [ this.Delta(sessionId, claim.TurnId) ],
                    CancellationToken.None
                )

            Assert.True(appended :? EventAppended)

            let! granted =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            let lease = (granted :?> EventCleanupClaimed).Claim

            let! second =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker-2",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            Assert.True(second :? EventCleanupNotClaimable)

            let! deferred = eventStore.DeferCleanup(tenant, sessionId, lease.Token, CancellationToken.None)

            Assert.True(
                (deferred :? EventCleanupApplied)
                && not (deferred :?> EventCleanupApplied).Completed
            )

            let! replanted =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            let lease = (replanted :?> EventCleanupClaimed).Claim

            let! completed = eventStore.CompleteCleanup(tenant, sessionId, lease.Token, null, CancellationToken.None)

            Assert.True(
                (completed :? EventCleanupApplied)
                && (completed :?> EventCleanupApplied).Completed
            )

            let! expired = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            Assert.True(expired :? EventReplayJournalExpired)
        }

    /// Completing the cleanup with an archive pointer replays the expired
    /// journal carrying that pointer on every backend, and the journal
    /// stays gone to further claimants.
    [<Fact>]
    member this.``CompleteCleanup with an archive pointer replays Expired carrying the pointer``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let! appended =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    [ this.Delta(sessionId, claim.TurnId) ],
                    CancellationToken.None
                )

            Assert.True(appended :? EventAppended)

            let! granted =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            let lease = (granted :?> EventCleanupClaimed).Claim
            let pointer = "conformance/expired-pointers/events.jsonl"

            let! completed = eventStore.CompleteCleanup(tenant, sessionId, lease.Token, pointer, CancellationToken.None)

            Assert.True(
                (completed :? EventCleanupApplied)
                && (completed :?> EventCleanupApplied).Completed
            )

            let! expired = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match expired with
            | :? EventReplayJournalExpired as gone -> Assert.Equal(pointer, gone.ArchiveLocation)
            | _ -> failwith "expected the expired journal carrying the archive pointer"

            let! gone =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            match gone with
            | :? EventCleanupNotClaimable as refused -> Assert.Equal("journalGone", refused.Reason)
            | _ -> failwith "expected journalGone after the pointed cleanup"
        }

    [<Fact>]
    member this.``DeferCleanup and CompleteCleanup reject a stale token``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let! appended =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    ([ this.Delta(sessionId, claim.TurnId) ] :> IReadOnlyList<_>),
                    CancellationToken.None
                )

            Assert.True(appended :? EventAppended)

            let! granted =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            Assert.True(granted :? EventCleanupClaimed)

            let! deferRejected = eventStore.DeferCleanup(tenant, sessionId, "stale-token", CancellationToken.None)

            Assert.True(deferRejected :? EventCleanupRejected)

            let! completeRejected =
                eventStore.CompleteCleanup(tenant, sessionId, "stale-token", null, CancellationToken.None)

            Assert.True(completeRejected :? EventCleanupRejected)

            // The rejected settlements changed nothing: the journal still
            // replays its event.
            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page -> Assert.Equal(1, page.Events.Count)
            | _ -> failwith "expected the journal intact after rejected settlements"
        }

    [<Fact>]
    member this.``A lapsed cleanup lease re-opens to a second winner``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let! appended =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    ([ this.Delta(sessionId, claim.TurnId) ] :> IReadOnlyList<_>),
                    CancellationToken.None
                )

            Assert.True(appended :? EventAppended)

            // Another tenant sees no journal to lease.
            let! foreign =
                eventStore.TryClaimCleanup(
                    this.OtherTenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            Assert.True(foreign :? EventCleanupNotClaimable)

            let! granted =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            let lease = (granted :?> EventCleanupClaimed).Claim

            // Past the lease with no settlement: a second worker wins.
            this.Clock.Advance(TimeSpan.FromMinutes 6.)

            let! reclaimed =
                eventStore.TryClaimCleanup(
                    tenant,
                    sessionId,
                    "cleanup-worker-2",
                    TimeSpan.FromMinutes 5.,
                    CancellationToken.None
                )

            Assert.True(reclaimed :? EventCleanupClaimed)

            let winner = (reclaimed :?> EventCleanupClaimed).Claim

            // The lapsed token settles nothing.
            let! loserComplete =
                eventStore.CompleteCleanup(tenant, sessionId, lease.Token, null, CancellationToken.None)

            Assert.True(loserComplete :? EventCleanupRejected)

            let! completed = eventStore.CompleteCleanup(tenant, sessionId, winner.Token, null, CancellationToken.None)

            Assert.True(
                (completed :? EventCleanupApplied)
                && (completed :?> EventCleanupApplied).Completed
            )

            let! expired = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            Assert.True(expired :? EventReplayJournalExpired)
        }

    [<Fact>]
    member this.``UserMessageEvent stamps and replays``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let message = UserMessage.Text("injected")

            let injected =
                UserMessageEvent(sessionId, claim.TurnId, Nullable(), DateTimeOffset.MinValue, message) :> SessionEvent

            let! outcome = eventStore.Append(tenant, sessionId, claim.Token, [ injected ], CancellationToken.None)

            match outcome with
            | :? EventAppended as appended ->
                Assert.Equal(1, appended.Events.Count)
                Assert.Equal(1L, appended.Events[0].Sequence.Value)

                let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

                match replayed with
                | :? EventReplayPage as page ->
                    Assert.Equal(1, page.Events.Count)

                    match page.Events[0] with
                    | :? UserMessageEvent as roundTripped ->
                        Assert.Equal(1L, roundTripped.Sequence.Value)
                        Assert.Equal(sessionId, roundTripped.SessionId)
                    | _ -> failwith "expected the user message event"
                | _ -> failwith "expected the replay page"
            | _ -> failwith "expected the appended outcome"
        }

    [<Fact>]
    member this.``ContextPrunedEvent stamps and replays``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let pruned =
                ContextPrunedEvent(sessionId, claim.TurnId, Nullable(), DateTimeOffset.MinValue, 2, 100L, 60L)
                :> SessionEvent

            let! outcome = eventStore.Append(tenant, sessionId, claim.Token, [ pruned ], CancellationToken.None)

            match outcome with
            | :? EventAppended as appended ->
                Assert.Equal(1, appended.Events.Count)
                Assert.Equal(1L, appended.Events[0].Sequence.Value)

                let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

                match replayed with
                | :? EventReplayPage as page ->
                    Assert.Equal(1, page.Events.Count)

                    match page.Events[0] with
                    | :? ContextPrunedEvent as roundTripped ->
                        Assert.Equal(1L, roundTripped.Sequence.Value)
                        Assert.Equal(2, roundTripped.PrunedCount)
                        Assert.Equal(100L, roundTripped.BeforeEstimate)
                        Assert.Equal(60L, roundTripped.AfterEstimate)
                    | _ -> failwith "expected the context pruned event"
                | _ -> failwith "expected the replay page"
            | _ -> failwith "expected the appended outcome"
        }

    [<Fact>]
    member this.``UsageEvent keeps every token count``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let usage =
                UsageEvent(sessionId, claim.TurnId, Nullable(), DateTimeOffset.MinValue, 100L, 20L, 80L, 15L)
                :> SessionEvent

            let! _ = eventStore.Append(tenant, sessionId, claim.Token, [ usage ], CancellationToken.None)
            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page ->
                match Assert.Single page.Events with
                | :? UsageEvent as stored ->
                    Assert.Equal(100L, stored.InputTokens)
                    Assert.Equal(20L, stored.OutputTokens)
                    Assert.Equal(80L, stored.CachedInputTokens)
                    Assert.Equal(15L, stored.CacheWriteInputTokens)
                | _ -> failwith "expected the usage event"
            | _ -> failwith "expected the replay page"
        }

    [<Fact>]
    member this.``SkillInvalidEvent stamps and replays``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let invalid =
                SkillInvalidEvent(
                    sessionId,
                    claim.TurnId,
                    Nullable(),
                    DateTimeOffset.MinValue,
                    "deploy",
                    "the skill frontmatter has no 'name'"
                )
                :> SessionEvent

            let! outcome = eventStore.Append(tenant, sessionId, claim.Token, [ invalid ], CancellationToken.None)

            match outcome with
            | :? EventAppended as appended ->
                Assert.Equal(1, appended.Events.Count)
                Assert.Equal(1L, appended.Events[0].Sequence.Value)

                let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

                match replayed with
                | :? EventReplayPage as page ->
                    Assert.Equal(1, page.Events.Count)

                    match page.Events[0] with
                    | :? SkillInvalidEvent as roundTripped ->
                        Assert.Equal(1L, roundTripped.Sequence.Value)
                        Assert.Equal("deploy", roundTripped.SkillName)
                        Assert.Equal("the skill frontmatter has no 'name'", roundTripped.Reason)
                    | _ -> failwith "expected the skill invalid event"
                | _ -> failwith "expected the replay page"
            | _ -> failwith "expected the appended outcome"
        }

    [<Fact>]
    member this.``AgentInvalidEvent stamps and replays``() =
        task {
            let! sessionId, claim = this.ClaimedSession()

            let invalid =
                AgentInvalidEvent(
                    sessionId,
                    claim.TurnId,
                    Nullable(),
                    DateTimeOffset.MinValue,
                    "deploy-agent",
                    "the agent file has no description"
                )
                :> SessionEvent

            let! outcome = eventStore.Append(tenant, sessionId, claim.Token, [ invalid ], CancellationToken.None)

            match outcome with
            | :? EventAppended as appended ->
                Assert.Equal(1, appended.Events.Count)
                Assert.Equal(1L, appended.Events[0].Sequence.Value)

                let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

                match replayed with
                | :? EventReplayPage as page ->
                    Assert.Equal(1, page.Events.Count)

                    match page.Events[0] with
                    | :? AgentInvalidEvent as roundTripped ->
                        Assert.Equal(1L, roundTripped.Sequence.Value)
                        Assert.Equal("deploy-agent", roundTripped.AgentName)
                        Assert.Equal("the agent file has no description", roundTripped.Reason)
                    | _ -> failwith "expected the agent invalid event"
                | _ -> failwith "expected the replay page"
            | _ -> failwith "expected the appended outcome"
        }

    // ────────────────── Host-append matrix (issue 373) ──────────────────

    /// Reads the session's current UpdatedAt version stamp the host-append
    /// fence compares with exact equality.
    member this.SessionVersion(sessionId: SessionId) =
        task {
            let! session = sessionStore.GetSession(tenant, sessionId, CancellationToken.None)

            match session with
            | null -> return failwith "expected the session row"
            | found -> return found.UpdatedAt
        }

    /// One sentinel host-operation event: the default (unstamped) TurnId
    /// means host operation, mirroring the CellId unstamped precedent.
    member this.HostSentinel(sessionId: SessionId) =
        CompactedEvent(
            sessionId,
            Unchecked.defaultof<TurnId>,
            Nullable(),
            DateTimeOffset.MinValue,
            100L,
            60L,
            "host sentinel",
            ResizeArray<Microsoft.Extensions.AI.ChatMessage>() :> IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>,
            SessionEventContract.CompactedContextVersion
        )
        :> SessionEvent

    [<Fact>]
    member this.``Host append lands with sentinel attribution and bumps UpdatedAt``() =
        task {
            let! sessionId, _claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            this.Clock.Advance(TimeSpan.FromMinutes 1.)

            let! outcome =
                eventStore.AppendHostEvents(
                    tenant,
                    sessionId,
                    expected,
                    [ this.HostSentinel(sessionId) ],
                    CancellationToken.None
                )

            match outcome with
            | :? EventAppended as appended ->
                Assert.Equal(1, appended.Events.Count)
                Assert.Equal(1L, appended.Events[0].Sequence.Value)
                Assert.True(box appended.Events[0].TurnId.Value |> isNull)
            | _ -> failwith "expected the host-appended outcome"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page ->
                Assert.Equal(1, page.Events.Count)
                Assert.True(box page.Events[0].TurnId.Value |> isNull)
            | _ -> failwith "expected the replay page"

            let! bumped = this.SessionVersion(sessionId)
            Assert.True(bumped > expected)
        }

    [<Fact>]
    member this.``Host append accepts preserved history-copy TurnIds``() =
        task {
            let! sessionId, _claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            this.Clock.Advance(TimeSpan.FromMinutes 1.)

            let preserved = TurnId.New()

            let copied =
                AgentSwitchedEvent(
                    sessionId,
                    preserved,
                    Nullable(),
                    DateTimeOffset.MinValue,
                    AgentId.New(),
                    AgentId.New()
                )
                :> SessionEvent

            let! outcome = eventStore.AppendHostEvents(tenant, sessionId, expected, [ copied ], CancellationToken.None)

            match outcome with
            | :? EventAppended as appended -> Assert.Equal(preserved, appended.Events[0].TurnId)
            | _ -> failwith "expected the history-copy host append"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page -> Assert.Equal(preserved, page.Events[0].TurnId)
            | _ -> failwith "expected the replay page"
        }

    [<Fact>]
    member this.``Host append rejects a moved version with zero writes``() =
        task {
            let! sessionId, _claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            this.Clock.Advance(TimeSpan.FromMinutes 1.)

            let! first =
                eventStore.AppendHostEvents(
                    tenant,
                    sessionId,
                    expected,
                    [ this.HostSentinel(sessionId) ],
                    CancellationToken.None
                )

            Assert.True(first :? EventAppended)

            // The winner bumped UpdatedAt: the loser's stale stamp rejects
            // atomically, so its two-event batch leaves nothing behind.
            let! rejected =
                eventStore.AppendHostEvents(
                    tenant,
                    sessionId,
                    expected,
                    [
                        this.HostSentinel(sessionId)
                        this.HostSentinel(sessionId)
                    ],
                    CancellationToken.None
                )

            match rejected with
            | :? EventAppendRejected as refused -> Assert.Equal("staleLifecycle", refused.Reason)
            | _ -> failwith "expected the staleLifecycle rejection"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page -> Assert.Equal(1, page.Events.Count)
            | _ -> failwith "expected exactly the winner's event"
        }

    [<Fact>]
    member this.``Host append rejects a closed session with zero writes``() =
        task {
            let! sessionId, _claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            let! _ = sessionStore.CloseSession(tenant, sessionId, CancellationToken.None)

            let! rejected =
                eventStore.AppendHostEvents(
                    tenant,
                    sessionId,
                    expected,
                    [ this.HostSentinel(sessionId) ],
                    CancellationToken.None
                )

            match rejected with
            | :? EventAppendRejected as refused -> Assert.Equal("sessionClosed", refused.Reason)
            | _ -> failwith "expected the sessionClosed rejection"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayEndOfStream -> ()
            | _ -> failwith "expected end of stream after the closed-session rejection"
        }

    [<Fact>]
    member this.``Host append is tenant-isolated``() =
        task {
            let! sessionId, _claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            try
                let! _ =
                    eventStore.AppendHostEvents(
                        this.OtherTenant,
                        sessionId,
                        expected,
                        [ this.HostSentinel(sessionId) ],
                        CancellationToken.None
                    )

                return failwith "expected SessionNotFoundException across tenants"
            with :? SessionNotFoundException ->
                ()

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayEndOfStream -> ()
            | _ -> failwith "expected end of stream after the isolated refusal"
        }

    [<Fact>]
    member this.``Host and claim appends share gap-free per-session sequences``() =
        task {
            let! sessionId, claim = this.ClaimedSession()
            let! expected = this.SessionVersion(sessionId)

            let! first =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    [ this.Delta(sessionId, claim.TurnId) ],
                    CancellationToken.None
                )

            Assert.True(first :? EventAppended)

            this.Clock.Advance(TimeSpan.FromMinutes 1.)

            let! second =
                eventStore.AppendHostEvents(
                    tenant,
                    sessionId,
                    expected,
                    [ this.HostSentinel(sessionId) ],
                    CancellationToken.None
                )

            match second with
            | :? EventAppended as appended -> Assert.Equal(2L, appended.Events[0].Sequence.Value)
            | _ -> failwith "expected the host event at sequence 2"

            let! third =
                eventStore.Append(
                    tenant,
                    sessionId,
                    claim.Token,
                    [ this.Delta(sessionId, claim.TurnId) ],
                    CancellationToken.None
                )

            match third with
            | :? EventAppended as appended -> Assert.Equal(3L, appended.Events[0].Sequence.Value)
            | _ -> failwith "expected the claim event at sequence 3"

            let! replayed = eventStore.Replay(tenant, sessionId, 0L, 10, CancellationToken.None)

            match replayed with
            | :? EventReplayPage as page ->
                let sequences =
                    page.Events |> Seq.map (fun event -> event.Sequence.Value) |> Seq.toList

                Assert.Equal<int64 list>([ 1L; 2L; 3L ], sequences)
            | _ -> failwith "expected the ordered replay"
        }
