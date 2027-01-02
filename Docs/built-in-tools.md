# Built-in tools

Legate comes with a few tools. Some appear by themselves when you use a feature, and others you add to a tool source. This page lists both kinds, with the arguments the model sees.

## Tools that appear by themselves

| Tool | Arguments | Appears when |
|---|---|---|
| `task` | `subagent`, `task`, `model` | The agent can [call other agents](agents.md#let-an-agent-delegate). |
| `skill` | `name`, `file` | The agent comes from a bundle that contains [skills](agent-bundle-spec.md#skills). |
| `finish` | `summary`, `output_files` | The session uses `SessionOutcomeMode.Structured`. |
| `fail` | `error` | The session uses `SessionOutcomeMode.Structured`. |

`finish` and `fail` end the turn at once. The values of `output_files` are accepted but not passed on.

A sub-agent runs on its own model. The `model` argument of `task` only works if you register a function that [creates the client of any model](model-providers.md#wrap-the-client), so that the model cannot choose one you did not plan for.

`skill` returns the instructions of a skill and a list of its other files. With `file`, it returns one of those files.

These four, and `ask_user` below, are never sent to your permission policy. The tools that a sub-agent calls are.

## Tools you add

Return them from an `IToolSource`, as shown in [Give an agent tools](tools.md#use-your-own-services):

| Tool | Create with | Purpose |
|---|---|---|
| `ask_user` | `AskUserTool.Create` | Asks the user a question. |
| `edit_file` | `BuiltinEditTools.CreateEditFileTool` | Replaces text in a file. |
| `glob` | `BuiltinSearchTools.CreateGlobTool` | Finds files by name. |
| `grep` | `BuiltinSearchTools.CreateGrepTool` | Searches inside files. |
| `get_download_url` | `DownloadUrlTool.Create` | Creates a link to a stored file. |

The three file tools need an `IWorkspace`. [Workspaces](workspaces.md#give-the-agent-file-tools) has a complete source, including tools to read and write files and to run commands, which Legate does not offer as public classes. `glob` and `grep` return 100 results unless the model asks for more, up to 1,000.

A tool of yours with the same name as a built-in one can hide it, because the first tool with a name is used.

## Ask the user

`ask_user` does not wait for a person in 0.3.0. By default it fails the turn. You can give it a fixed answer instead, which keeps an unattended session going:

```csharp tab="C#"
var session = await client.OpenSessionAsync("assistant", new SessionOptions
{
    AskUser = new AskUserOptions
    {
        Mode = AskUserMode.AnswerWith,
        CannedAnswer = "Nobody is available. Use your best judgement.",
    },
});
```

```fsharp tab="F#"
let askUser =
    AskUserOptions(
        Mode = AskUserMode.AnswerWith,
        CannedAnswer = "Nobody is available. Use your best judgement."
    )

let! session = client.OpenSessionAsync("assistant", SessionOptions(AskUser = askUser))
```

In a chat you do not need this tool. The model asks its question as an ordinary answer, and the user's reply is the next prompt.

## Offer download links

`get_download_url` gives the model a temporary link to a file in the [blob store](storage.md#files). It needs a store that can create links, which means S3, or a file system store with `FileSystemStorageOptions.PresignedBaseUrl` and `FileSystemStorageOptions.PresignedSigningKey`:

```csharp tab="C#"
public sealed class DownloadTools(IBlobStore blobs) : IToolSource
{
    public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AITool>>(
            [DownloadUrlTool.Create(blobs, context.Tenant, context.SessionId)]);
}
```

```fsharp tab="F#"
type DownloadTools(blobs: IBlobStore) =
    interface IToolSource with
        member _.GetTools(context, _) =
            let tool = DownloadUrlTool.Create(blobs, context.Tenant, context.SessionId)
            Task.FromResult<IReadOnlyList<AITool>>([ tool :> AITool ])
```

Links are valid for 60 minutes unless the model asks for a different time. Anyone who has the link can open the file until then.
