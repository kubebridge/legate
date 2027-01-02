# Legate

Legate runs AI agents inside your .NET application and stores what they do. You open a session, send it messages, and read the events it records, and the session outlives both the request that started it and the process that ran it.

Use it when an agent's work takes longer than one HTTP request, needs a person's approval part way through, or must survive a restart. If you need a single model call with no history, call an `IChatClient` directly.

```csharp tab="C#"
var session = await client.OpenSessionAsync("assistant");
var result = await client.PromptAndWaitAsync(
    session.Id, "Summarise this week's incidents.");
Console.WriteLine(result.AssistantText);
```

```fsharp tab="F#"
let! session = client.OpenSessionAsync("assistant")
let! result = client.PromptAndWaitAsync(session.Id, "Summarise this week's incidents.")
printfn $"{result.AssistantText}"
```

## Start here

<!-- cards -->
- [Quickstart](quickstart.md) Go from an empty folder to a stored session, without a model account.
- [Terminal host](getting-started-cli.md) Try an interactive agent in your terminal.
- [Hosted service](getting-started-hosted.md) Add sessions to an ASP.NET Core application.
- [Sessions and turns](sessions-and-turns.md) Learn the model behind every other page.

## How the pieces fit together

![Your application calls SessionClient, Legate runs the turn, and the turn calls your model provider and your tools while every step is written to the session store](images/pieces.svg)

Your application owns the process. It registers Legate with `AddLegate`, chooses the parts below, and talks to sessions through `SessionClient`.

| Part | You choose | Guide |
|---|---|---|
| Model | OpenAI, Anthropic, Google, or any `IChatClient` | [Model providers](model-providers.md) |
| Storage | SQLite, Postgres, or memory | [Storage](storage.md) |
| Tools | Your .NET methods, MCP servers | [Tools](tools.md) |
| Permissions | Which tool calls run, ask, or are refused | [Approvals](approvals.md) |
| Files | Where file and shell tools work | [Workspaces](workspaces.md) |
| Nodes | One process, or a cluster over Postgres | [Clustering](clustering.md) |

Legate runs in your process. There is no separate server to deploy and no hosted service to sign up for.

## What to know before you build

Legate is on the 0.x line and public APIs can change between releases. These pages describe version 0.3.0 as it behaves, which in some places is less than its options suggest. For example, `Agent.ToolSelection` does not limit the tools of an ordinary session. Read [Known limitations](known-limitations.md) before you design around a feature.

The runtime is written in F# and its public API uses .NET tasks, delegates and async streams, so neither language needs special handling.

Every example comes in C# and F#. The switch at the top of the page changes all of them, and your browser remembers your choice. Short F# examples with `let!` or `do!` belong inside a `task { }` expression, just as short C# examples with `await` belong inside an `async` method.
