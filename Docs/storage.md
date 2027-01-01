# Store sessions

This page helps you pick where sessions and their journals are kept, set it up, and clean up old data. The choice decides whether sessions survive a restart and whether more than one server can use them.

## Choose a store

| Store | Survives restart | Servers | Use for |
|---|---|---|---|
| Memory | No | One | Tests and demos. |
| SQLite | Yes | One | Desktop tools and single servers. |
| Postgres | Yes | Many | Services and clusters. |

## SQLite

```bash
dotnet add package Legate.Storage.Sqlite
```

```csharp tab="C#"
using Legate.Storage.Sqlite;

services.UseSqlite("legate.db");
```

```fsharp tab="F#"
open Legate.Storage.Sqlite

services.UseSqlite "legate.db" |> ignore
```

`UseSqlite` is called on the service collection, not on the Legate builder. With `Legate.AspNetCore`, call it before `AddLegate`. It creates the file and its tables and stores sessions, events, agents and files.

One process may use the file at a time. A second one fails to start. Keep the file on a local disk, because SQLite locking is not reliable on network shares.

## Postgres

```bash
dotnet add package Legate.Storage.Postgres
```

```csharp tab="C#"
using Legate.Storage;

legate.UsePostgres(builder.Configuration);
```

```fsharp tab="F#"
open Legate.Storage

legate.UsePostgres(builder.Configuration) |> ignore
```

```json title="appsettings.json"
{
  "Legate": {
    "Storage": {
      "Postgres": {
        "ConnectionString": "Host=db;Database=app;Username=legate",
        "Schema": "legate"
      }
    }
  }
}
```

Supply the password through a secret, for example the environment variable `Legate__Storage__Postgres__ConnectionString`.

Tables go into their own schema, so Legate can share a database with your application. They are created on first use. For anything but a trial, [create them before you start the application](upgrading.md#run-migrations-as-a-separate-step), because the first requests can fail while that happens. A database can hold only one Legate schema.

Postgres stores sessions, events and agents. It does not store files.

## Memory

`Legate.AspNetCore` uses memory when you register nothing else. In a console application, register both stores over one database object:

```csharp tab="C#"
using Legate.Storage.InMemory;

var database = new InMemoryDatabase();
services.AddSingleton<ISessionStore>(new InMemorySessionStore(database));
services.AddSingleton<ISessionEventStore>(new InMemorySessionEventStore(database));
```

```fsharp tab="F#"
open Legate.Storage.InMemory

let database = InMemoryDatabase()
services.AddSingleton<ISessionStore>(InMemorySessionStore database) |> ignore
services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore database) |> ignore
```

The two must share the `InMemoryDatabase`. Legate refuses to start with a session store and an event store that do not belong together.

## Files

Some features need an `IBlobStore`: idle expiry, session artifacts and the [download tool](built-in-tools.md#offer-download-links). SQLite includes one. With Postgres, add S3 or a folder.

```bash
dotnet add package Legate.Storage.S3
```

```csharp tab="C#"
using Legate.Storage;

legate.UseS3(builder.Configuration);
```

```fsharp tab="F#"
open Legate.Storage

legate.UseS3(builder.Configuration) |> ignore
```

```json title="appsettings.json"
{
  "Legate": {
    "Storage": {
      "S3": { "Bucket": "my-legate-files", "Region": "eu-west-1" }
    }
  }
}
```

Set `AccessKeyId` and `SecretAccessKey` as well. If you leave them out, requests are sent without a signature. Legate does not use the AWS credential chain, so instance roles and AWS profiles have no effect. For MinIO and similar services, set `ServiceUrl` and `ForcePathStyle`.

To use a folder instead:

```csharp tab="C#"
using Legate.Storage.FileSystem;

services.AddSingleton<IBlobStore>(new FileSystemBlobStore(
    new FileSystemStorageOptions { RootDirectory = "/var/lib/legate/files" }));
```

```fsharp tab="F#"
open Legate.Storage.FileSystem

let options = FileSystemStorageOptions(RootDirectory = "/var/lib/legate/files")
services.AddSingleton<IBlobStore>(FileSystemBlobStore options) |> ignore
```

## Close idle sessions

Sessions stay open for ever unless you say otherwise. To close those that have been idle for a while:

```json title="appsettings.json"
{
  "Legate": {
    "Sessions": { "Expiry": "30d" }
  }
}
```

Only `Idle` sessions are closed. Their history stays readable. Start-up fails if expiry is on and there is no lasting blob store.

## Archive old journals

Journals are never deleted by default. Name a folder to move the journals of closed sessions out of the database:

```json title="appsettings.json"
{
  "Legate": {
    "Archive": {
      "ArchiveDirectory": "/var/lib/legate/archive",
      "RetentionDelay": "7.00:00:00"
    }
  }
}
```

After the delay, Legate writes each journal to `<tenant>_<session>/events.jsonl`, checks the file, and deletes the rows. Durations in this section use the `days.hours:minutes:seconds` form. `7d` is not accepted here.

> [!WARNING]
> Archiving removes the events from the database. Reading or subscribing to an archived session throws `SessionJournalExpiredException`, and Legate has no way to load the file back. Keep the folder on storage that is backed up.

Only sessions that are closed are archived, so this does nothing unless sessions close through `AutoClose` or idle expiry. Sessions of [additional tenants](tenants.md) are not archived.

## Limit journal size

With Postgres you can cap what one session may store, using `MaxEventBytes`, `MaxEventsPerSession` and `MaxJournalBytesPerSession` in `Legate:Storage:Postgres`. Each is unlimited by default. A turn that goes over a limit fails.
