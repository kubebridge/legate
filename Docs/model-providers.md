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

legate.Llm.AddOpenAI();
```

```fsharp tab="OpenAI, F#"
open Legate.Llm.OpenAI

legate.Llm.AddOpenAI()
```

```csharp tab="Anthropic, C#"
using Legate.Llm;

legate.Llm.AddAnthropic();
```

```fsharp tab="Anthropic, F#"
open Legate.Llm

legate.Llm.AddAnthropic()
```

```csharp tab="Google, C#"
using Legate.Llm;

legate.Llm.AddGoogle();
```

```fsharp tab="Google, F#"
open Legate.Llm

legate.Llm.AddGoogle()
```

Each reads its section under `Legate:Llm:Providers` from your application's configuration:

```json title="appsettings.json"
{
  "Legate": {
    "Llm": {
      "DefaultModel": "openai/gpt-4o-mini",
      "Providers": {
        "OpenAI": { "Timeout": "00:02:00" }
      }
    }
  }
}
```

Keep the key out of this file. Use user secrets in development and an environment variable elsewhere:

```bash
export Legate__Llm__Providers__OpenAI__ApiKey="<your key>"
```

The usual vendor variables, such as `OPENAI_API_KEY`, are not read.

The setting for the default model differs: it is `DefaultModel` for OpenAI and compatible servers, and `Model` for Anthropic and Google.

Settings can also come from code, which wins over the configuration:

```csharp tab="C#"
legate.Llm.AddOpenAI(options => options.Timeout = TimeSpan.FromMinutes(2));
```

```fsharp tab="F#"
legate.Llm.AddOpenAI(fun options -> options.Timeout <- TimeSpan.FromMinutes 2.0)
```

## Choose the model

A model is written as `provider/model`, with the provider in lower case, for example `anthropic/claude-sonnet-5`. Legate takes the first of these that is set:

1. The agent's own model, as shown in [Agents](agents.md#choose-a-model-per-agent).
2. `Legate:Llm:DefaultModel`.
3. The provider's default model, if you added only one provider.

With several providers and no `Legate:Llm:DefaultModel`, the application does not start.

## Use a compatible server

Many servers offer the OpenAI chat API, among them Ollama, vLLM and most gateways:

```csharp tab="C#"
using Legate.Llm.OpenAI;

legate.Llm.AddOpenAICompatible("Ollama", "http://127.0.0.1:11434/v1");
```

```fsharp tab="F#"
open Legate.Llm.OpenAI

legate.Llm.AddOpenAICompatible("Ollama", "http://127.0.0.1:11434/v1")
```

```json title="appsettings.json"
{
  "Legate": {
    "Llm": {
      "DefaultModel": "ollama/qwen3:8b",
      "Providers": {
        "Ollama": { "DefaultModel": "qwen3:8b", "ApiKey": "unused" }
      }
    }
  }
}
```

The name you give is the name of the settings section. In a model reference it is written in lower case. `DefaultModel` is required for a compatible server. The model must support tool calling if your agent has tools.

## Prompt caching with Anthropic

Every model call sends the whole conversation again. Anthropic can keep the start of a request for five minutes and charge less to read it back, and each use renews the five minutes. `AddAnthropic` does this by default for the tools, the system prompt and the conversation so far.

Reading from the cache costs a tenth of the input price or less, and writing to it costs a quarter more. A turn with one tool call is already cheaper than without the cache. If most of your sessions make a single model call, turn it off:

```csharp tab="C#"
legate.Llm.AddAnthropic(options => options.PromptCaching = false);
```

```fsharp tab="F#"
legate.Llm.AddAnthropic(fun options -> options.PromptCaching <- false)
```

Anthropic does not cache short requests. The smallest size depends on the model and is 1,024 tokens for `claude-sonnet-5`. The cache also starts over when the system prompt or the tools change, so [keep the list of tools the same](tools.md#offer-different-tools-to-different-agents).

To see how much was read and written, [record the token use](observability.md#record-token-use). If you set `cache_control` on tools yourself, your marks stay, and Legate adds only as many as Anthropic's limit of four allows.

## Retry failed calls

> [!NOTE]
> Legate makes one attempt per model call. A rate limit or a brief outage fails the whole turn. The retry settings under `Legate:Llm:Coordination` have no effect in 0.3.0.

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

The built-in providers throw `ProviderException`, which carries the HTTP status and any `Retry-After` the server sent.

## Wrap the client

A wrapper such as `RetryingChatClient` goes around the client that Legate would create. If all agents use one model, register the wrapped client:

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

Legate then uses this client for every agent, and `Agent.Model` has no effect. To keep a model per agent, register a function that creates the client of any model instead:

```csharp tab="C#"
services.AddSingleton<Func<ModelReference, IChatClient>>(provider => model =>
    new RetryingChatClient(provider.GetServices<ILlmProvider>()
        .Single(candidate => candidate.Id == model.Provider)
        .CreateChatClient(model, null)));
```

```fsharp tab="F#"
let clientFor (provider: IServiceProvider) =
    Func<_, _>(fun (model: ModelReference) ->
        provider.GetServices<ILlmProvider>()
        |> Seq.find (fun candidate -> candidate.Id = model.Provider)
        |> _.CreateChatClient(model, null)
        |> fun client -> new RetryingChatClient(client) :> IChatClient)

services.AddSingleton<Func<ModelReference, IChatClient>>(clientFor) |> ignore
```

Legate calls it once per model and keeps the client.

## Limit cost and concurrency

Legate does not limit how many model calls run at once, how many tokens you use, or what you spend. The same wrapper is the place to add such a limit, for example with a `SemaphoreSlim` or `System.Threading.RateLimiting`. In a cluster, each node then has its own limit.

To follow usage, read `TurnResult.Usage` after each turn. See [Observability](observability.md).

## Use another client

Any `IChatClient` works, including those from other libraries. Register it and Legate uses it for every agent. Legate still requires one `ILlmProvider` to be registered at start-up. The [Quickstart](quickstart.md#add-a-stand-in-model) shows a class that is both.

Legate calls `GetStreamingResponseAsync` first. If that throws `NotSupportedException` before any output, it uses `GetResponseAsync`.
