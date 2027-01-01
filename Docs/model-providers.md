# Model providers

Legate calls models through `IChatClient` from `Microsoft.Extensions.AI`. This page shows how to connect OpenAI, Anthropic, Google or a compatible server, choose a model, and retry calls that fail.

## Add a provider

| Provider | Package | Default model |
|---|---|---|
| OpenAI | `Legate.Llm.OpenAI` | `gpt-4o-mini` |
| Anthropic | `Legate.Llm.Anthropic` | `claude-sonnet-5` |
| Google | `Legate.Llm.Google` | `gemini-3.8-flash` |

```csharp tab="OpenAI, C#"
using Legate.Llm.OpenAI;

legate.Llm.AddOpenAI(builder.Configuration);
```

```fsharp tab="OpenAI, F#"
open Legate.Llm.OpenAI

legate.Llm.AddOpenAI(builder.Configuration) |> ignore
```

```csharp tab="Anthropic, C#"
using Legate.Llm;

legate.Llm.AddAnthropic(builder.Configuration);
```

```fsharp tab="Anthropic, F#"
open Legate.Llm

legate.Llm.AddAnthropic(builder.Configuration) |> ignore
```

```csharp tab="Google, C#"
using Legate.Llm;

legate.Services.AddGoogle(builder.Configuration);
```

```fsharp tab="Google, F#"
open Legate.Llm

legate.Services.AddGoogle(builder.Configuration) |> ignore
```

Each reads its section under `Legate:Llm:Providers`:

```json title="appsettings.json"
{
  "Legate": {
    "Llm": {
      "DefaultModel": "openai/gpt-4o-mini",
      "Providers": {
        "openai": { "Timeout": "00:02:00" }
      }
    }
  }
}
```

Keep the key out of this file. Use user secrets in development and an environment variable elsewhere:

```bash
export Legate__Llm__Providers__openai__ApiKey="<your key>"
```

The usual vendor variables, such as `OPENAI_API_KEY`, are not read.

The setting for the default model differs: it is `DefaultModel` for OpenAI and compatible servers, and `Model` for Anthropic and Google.

## Choose the model

A model is written as `provider/model`, for example `anthropic/claude-sonnet-5`.

With `Legate.AspNetCore`, set `Legate:Llm:DefaultModel`. The adapter creates the client.

With the core package you create the client yourself, and that decides the model. `Legate:Llm:DefaultModel` alone does not:

```csharp tab="C#"
services.AddSingleton<IChatClient>(provider =>
    provider.GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse("openai/gpt-4o-mini"), null));
```

```fsharp tab="F#"
services.AddSingleton<IChatClient>(fun (provider: IServiceProvider) ->
    provider
        .GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse "openai/gpt-4o-mini", null))
|> ignore
```

If you register several providers, use `GetServices<ILlmProvider>()` and pick one by `ILlmProvider.Id`. To give each agent its own model, see [Agents](agents.md#choose-a-model-per-agent).

## Use a compatible server

Many servers offer the OpenAI chat API, among them Ollama, vLLM and most gateways:

```csharp tab="C#"
using Legate.Llm.OpenAI;

legate.Llm.AddOpenAICompatible(builder.Configuration, "ollama", "http://localhost:11434/v1");
```

```fsharp tab="F#"
open Legate.Llm.OpenAI

legate.Llm.AddOpenAICompatible(builder.Configuration, "ollama", "http://localhost:11434/v1") |> ignore
```

```json title="appsettings.json"
{
  "Legate": {
    "Llm": {
      "DefaultModel": "ollama/qwen3:8b",
      "Providers": {
        "ollama": { "DefaultModel": "qwen3:8b", "ApiKey": "unused" }
      }
    }
  }
}
```

`DefaultModel` is required for a compatible server. The model must support tool calling if your agent has tools.

## Retry failed calls

> [!NOTE]
> Legate makes one attempt per model call. A rate limit or a brief outage fails the whole turn. The retry settings under `Legate:Llm:Coordination` have no effect in 0.1.3.

Wrap the client to retry. This version tries again only until the first piece of the answer has arrived. The F# file needs the [FSharp.Control.TaskSeq](events-and-journal.md#follow-a-session) package, which adds `taskSeq`:

```csharp title="RetryingChatClient.cs" tab="C#"
using System.Runtime.CompilerServices;
using Legate;
using Microsoft.Extensions.AI;

public sealed class RetryingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private const int MaxAttempts = 3;

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        for (var attempt = 1; ; attempt++)
        {
            var updates = base.GetStreamingResponseAsync(history, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using var _ = updates;
            bool hasNext;
            try
            {
                hasNext = await updates.MoveNextAsync();
            }
            catch (ProviderException error) when (attempt < MaxAttempts && error.Status is 429 or >= 500)
            {
                await Task.Delay(error.RetryAfter ?? TimeSpan.FromSeconds(attempt), cancellationToken);
                continue;
            }

            // Text has started to arrive, so a later failure must not start over.
            for (; hasNext; hasNext = await updates.MoveNextAsync())
                yield return updates.Current;
            yield break;
        }
    }
}
```

```fsharp title="RetryingChatClient.fs" tab="F#"
module RetryingChatClient

open System
open System.Threading.Tasks
open FSharp.Control
open Legate
open Microsoft.Extensions.AI

let private maxAttempts = 3

let private isTemporary (error: ProviderException) =
    let status = error.Status.GetValueOrDefault()
    status = 429 || status >= 500

type RetryingChatClient(inner: IChatClient) =
    inherit DelegatingChatClient(inner)

    override _.GetStreamingResponseAsync(messages, options, cancellationToken) =
        let history = List.ofSeq messages

        taskSeq {
            let mutable attempt = 1
            let mutable finished = false

            while not finished do
                let mutable started = false

                try
                    for update in inner.GetStreamingResponseAsync(history, options, cancellationToken) do
                        started <- true
                        yield update

                    finished <- true
                // Once text has started to arrive, a later failure must not start over.
                with :? ProviderException as error when
                    not started && attempt < maxAttempts && isTemporary error ->
                    let delay = error.RetryAfter.GetValueOrDefault(TimeSpan.FromSeconds(float attempt))
                    do! Task.Delay(delay, cancellationToken)
                    attempt <- attempt + 1
        }
```

```csharp tab="C#"
services.AddSingleton<IChatClient>(provider => new RetryingChatClient(
    provider.GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse("openai/gpt-4o-mini"), null)));
```

```fsharp tab="F#"
services.AddSingleton<IChatClient>(fun (provider: IServiceProvider) ->
    let llm = provider.GetRequiredService<ILlmProvider>()
    let client = llm.CreateChatClient(ModelReference.Parse "openai/gpt-4o-mini", null)
    new RetryingChatClient(client) :> IChatClient)
|> ignore
```

The built-in providers throw `ProviderException`, which carries the HTTP status and any `Retry-After` the server sent. An `IChatClient` you register yourself is used as it is, with `Legate.AspNetCore` too.

## Limit cost and concurrency

Legate does not limit how many model calls run at once, how many tokens you use, or what you spend. The same wrapper is the place to add such a limit, for example with a `SemaphoreSlim` or `System.Threading.RateLimiting`. In a cluster, each node then has its own limit.

To follow usage, read `TurnResult.Usage` after each turn. See [Observability](observability.md).

## Use another client

Any `IChatClient` works, including those from other libraries. Legate still requires one `ILlmProvider` to be registered at start-up. The [Quickstart](quickstart.md#add-a-stand-in-model) shows a class that is both.

Legate calls `GetStreamingResponseAsync` first. If that throws `NotSupportedException` before any output, it uses `GetResponseAsync`.
