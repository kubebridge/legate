// SPDX-License-Identifier: Apache-2.0
namespace Legate.Storage.Postgres.Tests

open System
open Legate
open Legate.Storage.Postgres
open Legate.Testing

/// The PostgreSQL settlement store derives the shared conformance suite over
/// the Testcontainers database. The foreign journal is in another schema of the
/// same database. Truncates after every fact, like the session suite.
type PostgresSessionSettlementTests
    private (settlement: ISessionSettlementStore, sessions, events, foreign: ISessionEventStore, clock: TestClock) =
    inherit SessionSettlementStoreConformance(settlement, sessions, events, foreign, clock)

    new() =
        let clock, sessions, events, _ = PostgresTestDatabase.createStores ()
        let options = PostgresTestDatabase.testOptions (PostgresTestDatabase.ensureReady ())
        let elsewhere = PostgresTestDatabase.testOptions options.ConnectionString
        elsewhere.Schema <- "elsewhere"

        new PostgresSessionSettlementTests(
            PostgresSessionSettlementStore(options, clock),
            sessions,
            events,
            PostgresSessionEventStore(elsewhere, clock),
            clock
        )

    interface IDisposable with
        member _.Dispose() = PostgresTestDatabase.truncate ()
