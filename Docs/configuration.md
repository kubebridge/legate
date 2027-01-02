# Configuration

This page lists every setting Legate reads, with its default and the values it accepts. All of them live in the `Legate` section of your configuration.

## Set a value

`Legate.AspNetCore` reads the section by itself. With the core package, pass it in:

```csharp tab="C#"
services.AddLegate(legate => legate.UseConfiguration(configuration.GetSection("Legate")));
```

```fsharp tab="F#"
services.AddLegate(fun legate -> legate.UseConfiguration(configuration.GetSection "Legate"))
```

```json title="appsettings.json"
{
  "Legate": {
    "Turns": { "DefaultTimeout": "10m" }
  }
}
```

The same value as an environment variable:

```bash
export Legate__Turns__DefaultTimeout=10m
```

You can also set it in code. Placed after `AddLegate`, this wins over the configuration:

```csharp tab="C#"
services.Configure<LegateOptions>(options => options.Turns.DefaultTimeout = TimeSpan.FromMinutes(10));
```

```fsharp tab="F#"
services.Configure<LegateOptions>(fun (options: LegateOptions) ->
    options.Turns.DefaultTimeout <- TimeSpan.FromMinutes 10.0)
|> ignore
```

If you do not pass the section in, the core package reads only `Legate:Llm:DefaultModel` and the settings of the providers you add, straight from your application's configuration.

An invalid value stops the application at start-up and names the setting. A setting that is **misspelled** is ignored without a message.

### Durations

Durations are written as `500ms`, `30s`, `15m`, `1h` or `30d`, or as `00:00:30`. Always write a unit: a plain `30` means 30 days.

The sections marked "TimeSpan only" accept just the `00:00:30` form. That is also true for `Legate:Completion:AttemptTimeout`.

## Sessions

`Legate:Sessions`

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Expiry` | none | above 0 | [Closes sessions](storage.md#close-idle-sessions) that have been idle this long. |
| `AutoTitle` | `false` | | Asks the model for a title after the first prompt of an untitled session. Costs one model call. |
| `SubAgents:MaxDepth` | `1` | 1 or more | How many levels deep sub-agents can start others. |
| `SubAgents:Timeout` | `10m` | above 0 | Time limit for one sub-agent. |
| `LeaseDuration` | `1m` | above 0 | How long a renewed claim lasts. The first claim is set by `SessionClientOptions.LeaseDuration`. |
| `LeaseRenewalInterval` | `15s` | below half of `LeaseDuration` | How often a running turn renews its claim. |
| `MaxSessionsPerTenant` | `100` | 1 or more | See [Limits](limits-and-tuning.md#raise-these-before-production). |
| `Capacity` | `4` | 1 or more | Running turns at which Legate stops picking up stored prompts by itself. |
| `MaxSubscribersPerSession` | `512` | 1 or more | Subscribers on one session. |
| `PerSubscriberBufferSize` | `128` | 1 or more | Unread events before a slow subscriber is dropped. |
| `SubscriptionReplayCacheSize` | `256` | 1 or more | Recent events kept in memory for reconnecting subscribers. |
| `SubscriptionMaxEventPayloadBytes` | `1048576` | 1 or more | Largest event sent to a subscriber on another node. |

These bound the memory used for waiting callers. There is rarely a reason to change them:

| Key | Default | Allowed |
|---|---|---|
| `MaxWaitHubs` | `16384` | 1 or more |
| `MaxSettledResultsPerHub` | `8` | 1 or more |
| `MaxSettleWaitersPerHub` | `64` | 1 or more |
| `MaxPositionHints` | `16384` | 1 or more |
| `MaxPositionHintObservers` | `128` | 1 or more |
| `MaxSyncSessionsPerClient` | `2048` | 1 or more |
| `MaxAutoTitleSessions` | `1024` | 1 or more |
| `WaitPollInterval` | `50ms` | above 0 |

## Dispatcher

`Legate:Dispatcher` controls the search for stored prompts that are not running.

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `PollInterval` | `5s` | above 0 | Time between searches. |
| `MaxBatchSize` | `50` | 1 or more | Sessions looked at in one step. |
| `MaxSessionsPerAgent` | `4` | 1 or more | See [Limits](limits-and-tuning.md#raise-these-before-production). |

## Turns

`Legate:Turns`

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `DefaultMaxIterations` | `50` | 1 or more | Model calls per turn, unless the session sets its own number. |
| `DefaultTimeout` | `30m` | above 0 | Duration of a turn, unless the session sets its own. |
| `MaxStreamingPendingBytes` | `65536` | 1 or more | Text collected before it is stored and sent. |
| `MaxStreamingPendingEvents` | `64` | 1 or more | Pieces of text collected before they are stored and sent. |
| `MaxStreamingAppendBatchEvents` | `8` | 1 or more | Events written in one database call. |
| `MaxStreamingAppendBatchChars` | `8192` | 1 or more | Characters written in one database call. |

## Permissions

`Legate:Permissions`

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `AskTimeout` | `5m` | above 0 | How long a turn waits for approval before it fails. |
| `DefaultDecision` | `Deny` | `AllowOnce`, `AllowForSession`, `Deny` | For tools that no rule matches. |
| `Rules:0:ToolPattern` | none | not empty | Tool name, with `*` as a wildcard. |
| `Rules:0:Decision` | `Deny` | as above | What to do with matching tools. |

> [!WARNING]
> `DefaultDecision` and `Rules` do nothing by themselves. Without a registered policy, every tool runs. See [Permissions and approvals](approvals.md).

## Questions to the user

`Legate:AskUser` sets what the `ask_user` tool does. `SessionOptions.AskUser` overrides it for one session.

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Mode` | `Fail` | `Fail`, `AnswerWith` | Fail the turn, or give a fixed answer. |
| `CannedAnswer` | none | not empty with `AnswerWith` | The fixed answer. |

## Models

`Legate:Llm`

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `DefaultModel` | none | `provider/model` | The model for agents that do not [name one](agents.md#choose-a-model-per-agent). Required with several providers. |
| `CompactionKeepMessages` | `10` | 0 or more | Recent messages kept when a [long conversation](limits-and-tuning.md#long-conversations) is summarised. |

`Legate:Pruning:ReservedBufferTokens` (default `10000`, 0 or more) is the room left free in the context window before that happens.

### Providers

`Legate:Llm:Providers:<Name>`. TimeSpan only. The name is `OpenAI`, `Anthropic`, `Google`, or the one you gave to `AddOpenAICompatible`.

| Key | Default | Provider | Meaning |
|---|---|---|---|
| `ApiKey` | none | all | Keep it in a secret store. |
| `Timeout` | `00:01:40` | all | Time limit for one model call. |
| `DefaultModel` | `gpt-4o-mini` | OpenAI, compatible | Model name. No default for compatible servers. |
| `Endpoint` | `https://api.openai.com/v1` | OpenAI, compatible | Base address of the API. |
| `SupportsReasoning` | `false` | OpenAI, compatible | Reported in the provider's capabilities. |
| `Model` | `claude-sonnet-5`, `gemini-3.8-flash` | Anthropic, Google | Model name. |
| `ThinkingMode` | `Adaptive` | Anthropic | A value of `AnthropicThinkingMode`. |
| `MaxOutputTokens` | none | Anthropic | Longest answer. |
| `PromptCaching` | `true` | Anthropic | [Caches the start of each request](model-providers.md#prompt-caching-with-anthropic). |

## MCP

`Legate:Tools:Mcp`. See [MCP servers](mcp.md).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `CollisionPolicy` | `Fail` | `Fail`, `Suffix` | What to do when two tools have the same name. |
| `Servers:0:Name` | none | not empty | Prefix of the tool names. |
| `Servers:0:Command` | none | `Command` or `Url` | Program to start. |
| `Servers:0:Arguments` | empty | list | Arguments for the program. |
| `Servers:0:EnvironmentVariables` | empty | map | Added to the environment of your application. |
| `Servers:0:Url` | none | absolute URL | Address of a remote server. |
| `Servers:0:Headers` | empty | map | Sent with each request to a remote server. |
| `Servers:0:Overrides:DisabledTools` | empty | list | Tools to leave out. |
| `Servers:0:Overrides:DescriptionOverrides` | empty | map | New descriptions by tool name. |

## Postgres

`Legate:Storage:Postgres`. See [Store sessions](storage.md#postgres).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `ConnectionString` | none | not empty | Npgsql connection string. |
| `Schema` | `legate` | letters, digits, `_` | Schema for the tables. |
| `TablePrefix` | empty | letters, digits, `_` | Put before each table name. |
| `RunMigrations` | `true` | | Creates and updates tables on first use. |
| `MaxEventBytes` | `0` | 0 or more | Largest event. 0 means no limit. |
| `MaxEventsPerSession` | `0` | 0 or more | Events per session. 0 means no limit. |
| `MaxJournalBytesPerSession` | `0` | 0 or more | Journal size per session. 0 means no limit. |
| `MaxAppendBatchSize` | `0` | 0 or more | Events per write. 0 means no limit. |

SQLite has no section. Pass a `SqliteStorageOptions` to `UseSqlite` to set `SqliteStorageOptions.BusyTimeout` (5 seconds) or `SqliteStorageOptions.TablePrefix`.

## S3

`Legate:Storage:S3`. TimeSpan only. See [Files](storage.md#files).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Bucket` | none | no slashes | Bucket name. |
| `Region` | `us-east-1` | not empty | Region of the bucket. |
| `ServiceUrl` | empty | HTTP(S) URL | For services other than AWS. |
| `AccessKeyId` | empty | both keys or none | Without keys, requests are not signed. |
| `SecretAccessKey` | empty | both keys or none | Keep it in a secret store. |
| `ForcePathStyle` | `false` | | Needed by MinIO and some others. |
| `PresignExpiry` | `00:15:00` | above 0 | Lifetime of a link when the caller sets none. |

## Archive

`Legate:Archive`. TimeSpan only. See [Archive old journals](storage.md#archive-old-journals).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `ArchiveDirectory` | none | a path | Folder for the files. Archiving is off without it. |
| `RetentionDelay` | `7.00:00:00` | 0 or more | Time between closing and archiving. |
| `PollInterval` | `01:00:00` | above 0 | Time between searches for closed sessions. |
| `LeaseDuration` | `00:10:00` | above 0 | How long one process may work on a journal. |
| `VerifyBackoff` | `00:01:00` | above 0 | Wait after a file could not be verified. |

## Artifacts

`Legate:Artifacts`. TimeSpan only. These limits apply to images and videos that your code stores through `ISessionArtifactService`.

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `MaxEncodedBytes` | `10485760` | 1 or more | Largest file. |
| `MaxDecodedBytes` | `134217728` | 1 or more | Largest image after decoding. |
| `MaxWidth` | `8192` | 1 or more | Pixels. |
| `MaxHeight` | `8192` | 1 or more | Pixels. |
| `MaxPixels` | `16777216` | 1 or more | Width times height. |
| `PreviewThresholdBytes` | `1048576` | 0 or more | Larger images get a preview. |
| `PreviewMaxDimension` | `1024` | 1 or more | Longest side of a preview. |
| `AllowedImageMediaTypes` | PNG, JPEG, GIF, WebP | list | Such as `image/png`. |
| `AllowedVideoMediaTypes` | MP4, QuickTime, WebM, Matroska | list | Such as `video/mp4`. |
| `PresignedExpiry` | `7.00:00:00` | above 0 | Lifetime of links. |
| `ReservationReclaimAfter` | `00:05:00` | above 0 | When an upload that never finished is given up. |

## Workspaces

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Legate:Workspace:RootPath` | `.legate/scratch` in the content root | absolute path | Folder for the process workspace that `Legate.AspNetCore` adds. |

For containers, `Legate:Workspace:Docker`. TimeSpan only. See [Workspaces](workspaces.md).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Image` | none | not empty | Container image. |
| `Root` | none | a path | Folder on the host that is mounted into the container. |
| `Network` | Docker's default | not empty | Docker network. `none` cuts the container off. |
| `CpuLimit` | none | above 0 | Number of CPUs. |
| `MemoryLimit` | none | such as `512m` | Memory. |
| `User` | the image's user | not empty | User inside the container. |
| `DefaultExecTimeout` | none | above 0 | Time limit for a command. |

## Webhooks

`Legate:Completion` controls how [completion messages](headless-sessions.md) are delivered.

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `RedriveInterval` | `30s` | above 0 | Time between delivery rounds. |
| `AttemptTimeout` | `00:00:30` | above 0, TimeSpan only | Time limit for one attempt. |
| `ClaimLeaseDuration` | `1m` | above 0 | How long one process may work on a message. |
| `DeliveredRetention` | `7d` | above 0 | How long delivered messages stay in the database. |

## Schedules

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Legate:Schedules:PollInterval` | `1m` | above 0 | Time between checks for due [schedules](schedules.md). |

## Cluster

`Legate:Cluster`. See [Run on several servers](clustering.md).

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Mode` | `Local` | `Local`, `StaticSeeds`, `Kubernetes` | One server, fixed servers, or pods. |
| `Roles` | empty | list | Must contain `session` for a node that runs sessions. |
| `SessionRole` | `session` | not empty | The role that `Roles` is checked for. |
| `SeedNodes` | empty | `host:port` list | Nodes to join. Needed for `StaticSeeds`. |
| `RemotingHostname` | `127.0.0.1` | not empty | Address the other nodes use for this one. |
| `RemotingPort` | `0` | 0 to 65535 | Port for the other nodes. 0 picks a free one. |
| `MinimumMembers` | `1` | 1 or more | Nodes that must have joined before start-up completes. |
| `JoinTimeout` | `5s` | above 0 | Time limit for joining. See [If the first server does not start](clustering.md#if-the-first-server-does-not-start). |
| `StableAfter` | `20s` | above 0 | Wait before a lost node is removed. |
| `DownRemovalMargin` | `0s` | 0 or more | Extra wait before its sessions move. 0 turns it off. |
| `DownAllWhenUnstable` | on | 0 or more | Stops all nodes if the cluster does not settle. 0 turns it off. |
| `ShutdownGraceSeconds` | `30s` | above 0 | Wait for running turns when stopping. |
| `HostExitDeadline` | `1m` | above 0 | Time limit for the whole stop. |
| `ShardCount` | `128` | 1 or more | Groups that sessions are spread over. Must be the same on all nodes. |
| `ShardHashVersion` | `1` | 1 or more | Must be the same on all nodes. |
| `MaxWirePayloadBytes` | `1048576` | 1 or more | Largest message between nodes. |

`ShutdownGraceSeconds` takes a duration such as `30s`, in spite of its name.

Kubernetes discovery is set in code with `KubernetesOptions`: `KubernetesOptions.PodLabelSelector` (`app=legate`), `KubernetesOptions.ManagementPort` (8558), `KubernetesOptions.PortName` (`management`), `KubernetesOptions.RequiredContactPoints` (2) and `KubernetesOptions.Namespace` (the pod's own).

## Hosting

| Key | Default | Allowed | Meaning |
|---|---|---|---|
| `Legate:Hosting:Tenant` | `default` | a tenant ID | The tenant of the application. Read by `Legate.AspNetCore` only. |

## Client options

`SessionClientOptions` is not part of the configuration. Register an instance in code:

| Property | Default | Meaning |
|---|---|---|
| `Tenant` | `default` | The tenant this client works for. |
| `LeaseDuration` | 1 hour | Length of the [first claim](durability.md#shorten-the-wait-after-a-crash) on a turn. |
| `DefaultWaitBound` | 5 minutes | How long `SessionClient.PromptAndWaitAsync` waits when the session has no timeout. |
| `ClaimOwner` | `legate-session-facade` | Name written on claims. |

With `Legate.AspNetCore`, set `Tenant` here too if you register your own instance.

## Settings without effect

These are accepted in 0.3.0 but change nothing:

- `Legate:Llm:Coordination` and everything in it, `Legate:Llm:DistributedCoordination`
- `Legate:Llm:Compaction`, `Legate:Sessions:AutoTitleModel`
- `Legate:Turns:DefaultDelivery`, `Legate:Turns:CrashResume`
- `Legate:Completion:MaxDeliveryAttempts`, `Legate:Completion:RetryDelay`
- `Legate:Pruning:KeepLastAssistantTurns`, `Legate:Pruning:PrunedMarker`
- `Legate:Workspace:IdleTeardownAfter`
- `Legate:Workspace:Mode`, except that `Legate.AspNetCore` refuses a value other than `Process` if you register no runtime
