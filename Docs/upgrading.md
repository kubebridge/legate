# Upgrades and migrations

This page shows how to move to a new Legate version and how to create or update the database tables on your own terms.

## Upgrade Legate

Legate is on the 0.x line, and its API can still change between releases. Keep all `Legate.*` packages on the same version.

1. Read the [release notes](https://github.com/kubebridge/legate/releases).
2. Back up the database. There is no supported way to go back to an older table layout.
3. Stop all nodes. Nothing in the project promises that two Legate versions can work in one cluster or on one database at the same time.
4. Update the tables, as shown below.
5. Start the new version.

Turns that were interrupted are [recovered](durability.md) by the new version.

## Change code written for 0.2.0

Except for the first two points, code written for 0.2.0 still compiles. Check these differences:

- **`Agents.AddFromBundle` replaces `Agents.AddFromDirectory`.** The old method read each `.md` file in a folder as an agent. The new one loads a single agent, with its skills and sub-agents. [Move those files](#move-agent-files-to-folders).
- **`UsageSummary` has two more counts**, `CachedInputTokens` and `CacheWriteInputTokens`. Code that creates a `UsageSummary`, such as a test, has to set them. Turns that are already stored show 0.
- **`AddAnthropic` caches prompts.** Conversations with several model calls cost less. Sessions that make a single call pay up to a quarter more for input, so [turn it off](model-providers.md#prompt-caching-with-anthropic) for those.
- **`Agents.Add` gives an agent the same ID at every start.** Legate makes it from the name. In 0.2.0 an agent without an `Id` got a new one each time. Keep the IDs that you already set, because stored sessions refer to them.
- **`Agent.SystemPrompt` is sent in every session.** In 0.2.0 only sub-agents got it. It comes before the files in `SessionOptions.HostInstructionFiles`. If both contain the same text, remove it from one of them.
- **Agents run on the model they name.** In 0.2.0, `Agent.Model` was ignored unless you registered a function that creates clients. Now it is used, unless you register your own `IChatClient` without such a function. If the agent's provider is not registered, its turns fail.
- **That function gets the default model for an agent that names none.** In 0.2.0 it got `legate/default`.
- **Sub-agents run on their own model** instead of the one of the calling agent. The `model` argument that the calling agent can pass is ignored, unless you register the function.
- **Text keeps its place in the events.** In 0.2.0, text that the model wrote before a tool call was stored after it, and a sub-agent's text was stored as text of the calling agent. Now the text comes first, and a sub-agent's answer is only in the `ToolCallCompletedEvent`. Turns that are already stored keep their order.
- **`Legate:Llm:DefaultModel` also works with the core package**, even if you do not call `UseConfiguration`.
- **Agent packages use the folder `.agents`** instead of `.agent`. If you store packages in an `IAgentPackageStore`, rename the folder in them and upload them again.

You can then delete some code:

- `AddSingleton<IChatClient>`, if it only creates a client from the provider.
- `AddSingleton<Func<ModelReference, IChatClient>>`, if it only finds the provider and creates a client.
- The configuration you pass to `AddOpenAI`, `AddAnthropic` and the other providers. Write `legate.Llm.AddGoogle()` instead of `legate.Services.AddGoogle(configuration)`.
- An `IToolSource` that always returns the same tools. Pass each tool to `Tools.Add`.
- Code that looks up the ID of an agent to open a session. Write `client.OpenSessionAsync("support")`.

The guides now write the settings sections as `OpenAI` and `Anthropic`. Configuration keys ignore case, so names such as `Legate__Llm__Providers__openai__ApiKey` keep working.

### Move agent files to folders

`AddFromBundle` loads an [agent bundle](agent-bundle-spec.md). For each file that `AddFromDirectory` read, such as `agents/support.md`:

1. Move it to a folder of its own: `agents/support/AGENTS.md`.
2. Remove `tools` and `enabled` from it. An agent of its own gets every tool, and `enabled` is no longer read.
3. Call `AddFromBundle("agents/support")`.

If an agent only worked as the sub-agent of another one, move its file into the folder of that agent instead, for example to `agents/support/.agents/agents/reviewer/AGENT.md`. There you can keep `tools`.

Agents from bundles keep their ID when the application restarts. In 0.2.0 they got a new one.

## Change code written for 0.1.3

The registration methods became simpler in 0.2.0. The compiler points at every line you have to change:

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
