// SPDX-License-Identifier: Apache-2.0
namespace Legate.Tests

open System
open Legate
open Legate.Storage.InMemory
open Legate.Storage.Sqlite
open Legate.Testing

/// The in-memory settlement store derives the shared conformance suite. The
/// foreign journal belongs to another in-memory database.
type InMemorySessionSettlementTests private (database: InMemoryDatabase, clock: TestClock) =
    inherit
        SessionSettlementStoreConformance(
            InMemorySessionStore(database) :> ISessionSettlementStore,
            InMemoryStoreFactory.sessionStore database,
            InMemoryStoreFactory.eventStore database,
            InMemoryStoreFactory.eventStore (InMemoryDatabase(clock)),
            clock
        )

    new() =
        let clock = TestClock()
        InMemorySessionSettlementTests(InMemoryDatabase(clock), clock)

/// The SQLite settlement store derives the shared conformance suite over a
/// temp-file database. The foreign journal belongs to another file.
type SqliteSessionSettlementTests
    private (database: SqliteDatabase, path: string, foreign: SqliteDatabase, foreignPath: string, clock: TestClock) =
    inherit
        SessionSettlementStoreConformance(
            SqliteSessionSettlementStore(database),
            SqliteStoreFactory.sessionStore database,
            SqliteStoreFactory.eventStore database,
            SqliteStoreFactory.eventStore foreign,
            clock
        )

    new() =
        let clock = TestClock()
        let database, path = SqliteTestFixture.openTestDatabase clock
        let foreign, foreignPath = SqliteTestFixture.openTestDatabase clock
        new SqliteSessionSettlementTests(database, path, foreign, foreignPath, clock)

    interface IDisposable with
        member _.Dispose() =
            (database :> IDisposable).Dispose()
            (foreign :> IDisposable).Dispose()
            SqliteTestFixture.deleteDatabaseFiles path
            SqliteTestFixture.deleteDatabaseFiles foreignPath
