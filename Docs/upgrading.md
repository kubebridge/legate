# Upgrades and migrations

This page shows how to move to a new Legate version and how to create or update the database tables on your own terms.

## Upgrade Legate

Legate is at version 0.1, and its API can still change between releases. Keep all `Legate.*` packages on the same version.

1. Read the [release notes](https://github.com/kubebridge/legate/releases).
2. Back up the database. There is no supported way to go back to an older table layout.
3. Stop all nodes. Nothing in the project promises that two Legate versions can work in one cluster or on one database at the same time.
4. Update the tables, as shown below.
5. Start the new version.

Turns that were interrupted are [recovered](durability.md) by the new version.

## Change code written for 0.1.3

The registration methods became simpler after 0.1.3. The compiler points at every line you have to change:

- Registration methods such as `AddLegate`, `UseLegate`, `AddOpenAI` and `UseSqlite` return nothing. Write one statement per call instead of a chain, and delete `|> ignore` after them in F#.
- `Agents.Add` gives you an `AgentOptions` to set instead of an `Agent` to return. Delete `return agent;` in C#. In F#, replace `{ agent with Id = agentId }` with `agent.Id <- agentId`.
- `AddLegate`, `UseSqlite` and `AddLegateMigrations` take a plain F# function. Delete wrappers such as `Action<LegateBuilder>`, and pass the function itself where you wrote `?configure = Some`.

## How tables are created

By default Legate creates and updates its tables the first time it uses the database. With SQLite this needs no attention.

With Postgres, run this step yourself before you start the application. Several parts of Legate use the database at the same time during start-up, and nothing makes them wait for each other. On an empty database the first requests can fail with an error such as "duplicate key value violates unique constraint" while the tables are created. It passes after a moment, but it is a poor start for a deployment.

## Run migrations as a separate step

This console program creates or updates the tables and exits:

```bash tab="C#"
dotnet new console -o migrate
cd migrate
dotnet add package Legate.Storage.Postgres
```

```bash tab="F#"
dotnet new console -lang "F#" -o migrate
cd migrate
dotnet add package Legate.Storage.Postgres
```

```csharp title="Program.cs" tab="C#"
using FluentMigrator.Runner;
using Legate.Storage.Migrations;
using Microsoft.Extensions.DependencyInjection;

var connectionString = Environment.GetEnvironmentVariable("Legate__Storage__Postgres__ConnectionString")!;

var services = new ServiceCollection();
services.AddLogging(logging => logging.AddFluentMigratorConsole());
services.AddLegateMigrations(options => options.Schema = "legate");
services.ConfigureRunner(runner => runner
    .AddPostgres()
    .WithGlobalConnectionString(connectionString)
    .ScanIn(typeof(MigrationOptions).Assembly).For.Migrations());

using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
```

```fsharp title="Program.fs" tab="F#"
open System
open FluentMigrator.Runner
open Legate.Storage.Migrations
open Microsoft.Extensions.DependencyInjection

[<EntryPoint>]
let main _ =
    let connectionString = Environment.GetEnvironmentVariable "Legate__Storage__Postgres__ConnectionString"
    let services = ServiceCollection()
    services.AddLogging(fun logging -> logging.AddFluentMigratorConsole() |> ignore) |> ignore

    services.AddLegateMigrations(fun options -> options.Schema <- "legate")

    services.ConfigureRunner(fun runner ->
        runner
            .AddPostgres()
            .WithGlobalConnectionString(connectionString)
            .ScanIn(typeof<MigrationOptions>.Assembly)
            .For.Migrations()
        |> ignore)
    |> ignore

    use provider = services.BuildServiceProvider()
    use scope = provider.CreateScope()
    scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp()
    0
```

Run one copy at a time, before the application starts. On Kubernetes, a Job does this well. Running it again when there is nothing to do is safe.

Then turn the automatic step off:

```json title="appsettings.json"
{
  "Legate": {
    "Storage": {
      "Postgres": { "RunMigrations": false }
    }
  }
}
```

The application's database user now only needs to read and write rows. The migration user must be able to create tables in the `legate` schema and in `public`.

If the tables are missing, the application still starts, and requests fail with `relation "legate.sessions" does not exist`.

## Share a database

Legate keeps its tables in the `legate` schema. The list of migrations it has run is in `public."VersionInfo"`, the default table of FluentMigrator. If your application uses FluentMigrator too, both write to that table.

Use one Legate schema per database. A second one, or a second table prefix, is not created: Legate finds the entries of the first and believes the work is done. Use separate databases to keep two installations apart.
