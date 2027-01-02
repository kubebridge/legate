# Limits and tuning

This page lists the limits you are most likely to meet, what happens when you reach them, and how to change them. Every setting with its default is in [Configuration](configuration.md).

## Raise these before production

Two defaults are too low for almost every service:

```json title="appsettings.json"
{
  "Legate": {
    "Dispatcher": { "MaxSessionsPerAgent": 1000000 },
    "Sessions": { "MaxSessionsPerTenant": 1000000 }
  }
}
```

Every few seconds Legate looks for prompts that are stored but not running, for example because the process stopped just after it had accepted them. It skips agents with 4 or more sessions and tenants with 100 or more. In 0.3.0 this counts **all** stored sessions, including closed ones. Once you pass the limit, such prompts wait until somebody sends the next prompt to the same session.

Prompts you send to a running host start at once and are not affected. Neither is the recovery of interrupted turns.

## Limits on a turn

| Limit | Default | Effect |
|---|---|---|
| Model calls | 50 | The turn ends as `Failed`. |
| Duration | 30 minutes | The turn ends as `Failed`. |
| Approval wait | 5 minutes | The turn ends as `Failed`. |
| Tool output | 4,000 characters | The rest is cut off. |
| Sub-agent depth | 1 | The `task` call returns an error. |
| Sub-agent duration | 10 minutes | The `task` call returns an error. |

Set the first two for one session with `SessionOptions.MaxIterations` and `SessionOptions.Timeout`, or for all with `Legate:Turns:DefaultMaxIterations` and `Legate:Turns:DefaultTimeout`. The timeout includes the time spent waiting for the model.

The length of tool output cannot be changed. Let tools return what the model needs, or offer a way to ask for more, such as a page number. [Skills](agent-bundle-spec.md#skills) are not cut.

`SessionClient.PromptAndWaitAsync` has a limit of its own. It waits as long as the session's timeout, or 5 minutes if there is none, and then throws `DeadlineExceededException`. The turn keeps running.

## Long conversations

Each turn sends the whole conversation to the model. When it grows past about 98,000 tokens, Legate asks the model for a summary and continues with that and the last 10 messages. This is called compaction.

- Set `Legate:Llm:CompactionKeepMessages` to keep more or fewer messages.
- Call `SessionClient.CompactAsync` to compact earlier, for example when a user starts a new topic.
- The threshold assumes a context window of 128,000 tokens. If your model has a smaller one, raise `Legate:Pruning:ReservedBufferTokens` by the difference. If it has a larger one, register an `ILlmModelCatalog`.

The number of tokens is estimated from the length of the text.

## Subscribers

| Limit | Default | Effect |
|---|---|---|
| Per session | 512 | `SessionSubscriptionLimitExceededException` |
| Unread events | 128 | `SessionSubscriptionLaggedException` |

The second means that a reader is too slow. It can subscribe again from the last sequence it handled and miss nothing. Change these with `Legate:Sessions:MaxSubscribersPerSession` and `Legate:Sessions:PerSubscriberBufferSize`.

## Text while it is written

Text is grouped into pieces of up to 65,536 bytes before it is stored and sent to subscribers. A small `Legate:Turns:MaxStreamingPendingBytes` gives smoother output and writes more rows. See [Get text as it is written](events-and-journal.md#get-text-as-it-is-written).

## Database growth

Each event is one row, and nothing is deleted by default. [Close idle sessions](storage.md#close-idle-sessions) and [archive old journals](storage.md#archive-old-journals) to keep the database from growing without end.

## What Legate does not limit

There is no built-in limit on concurrent turns, on model calls per minute, or on cost. The settings under `Legate:Llm:Coordination` and the Redis package have no effect on turns in 0.3.0. Limit calls [in your model client](model-providers.md#limit-cost-and-concurrency), and limit prompts in the endpoint that accepts them.
