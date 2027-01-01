# Workspaces

A workspace is a folder, and optionally a container, where an agent's file and shell tools work. This page shows how to choose one and how to give an agent tools that use it.

## You must connect it yourself

Legate requires a workspace runtime at start-up, but in 0.1.3 it never uses it for you. No file or shell tools are added to a session automatically. If your agent does not touch files, register the process runtime as in the [Quickstart](quickstart.md) and ignore the rest of this page.

## Choose a runtime

| Runtime | Folder | Isolation |
|---|---|---|
| `ProcessWorkspaceRuntime` | One per session | None. Commands run as your process. |
| `HostDirectoryWorkspaceRuntime` | One shared folder | None. Commands run as your process. |
| `UseDocker` | One shared folder, mounted | A container per session, see [below](#run-commands-in-a-container). |

Each one refuses paths that leave its folder when you use its file methods. That does not restrict commands: a shell command can read and write anything your process can.

> [!WARNING]
> Do not let an agent run commands through the process or host directory runtimes unless you trust everything that can influence it, including web pages and files it reads. Commands also inherit your environment variables, API keys included.

## Give the agent file tools

This source binds a workspace once per session and offers five tools:

```csharp title="WorkspaceTools.cs" tab="C#"
using System.Collections.Concurrent;
using System.Text;
using Legate;
using Microsoft.Extensions.AI;

public sealed class WorkspaceTools(ISessionStore sessions, IWorkspaceRuntime runtime) : IToolSource, IAsyncDisposable
{
    private readonly ConcurrentDictionary<SessionId, IWorkspace> _workspaces = new();

    public async Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken)
    {
        if (!_workspaces.TryGetValue(context.SessionId, out var workspace))
        {
            var session = await sessions.GetSession(context.Tenant, context.SessionId, cancellationToken);
            if (session is null) return [];
            workspace = await runtime.Bind(session, null, cancellationToken);
            _workspaces[context.SessionId] = workspace;
        }

        return
        [
            AIFunctionFactory.Create(
                async (string path, CancellationToken token) =>
                {
                    await using var stream = await workspace.ReadFile(path, token);
                    using var reader = new StreamReader(stream);
                    return await reader.ReadToEndAsync(token);
                }, "read_file", "Reads a text file. The path is relative to the workspace."),
            AIFunctionFactory.Create(
                async (string path, string content, CancellationToken token) =>
                {
                    await workspace.WriteFile(path, Encoding.UTF8.GetBytes(content), token);
                    return $"Wrote {path}.";
                }, "write_file", "Creates or replaces a text file."),
            BuiltinEditTools.CreateEditFileTool(workspace),
            BuiltinSearchTools.CreateGlobTool(workspace),
            BuiltinSearchTools.CreateGrepTool(workspace),
        ];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var workspace in _workspaces.Values)
            await workspace.DisposeAsync();
    }
}
```

```fsharp title="WorkspaceTools.fs" tab="F#"
module WorkspaceTools

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.AI

let private readFile (workspace: IWorkspace) : AITool =
    AIFunctionFactory.Create(
        Func<string, CancellationToken, Task<string>>(fun path cancellationToken ->
            task {
                use! stream = workspace.ReadFile(path, cancellationToken)
                use reader = new StreamReader(stream)
                return! reader.ReadToEndAsync(cancellationToken)
            }),
        "read_file",
        "Reads a text file. The path is relative to the workspace."
    )

let private writeFile (workspace: IWorkspace) : AITool =
    AIFunctionFactory.Create(
        Func<string, string, CancellationToken, Task<string>>(fun path content cancellationToken ->
            task {
                do! workspace.WriteFile(path, Encoding.UTF8.GetBytes content, cancellationToken)
                return $"Wrote {path}."
            }),
        "write_file",
        "Creates or replaces a text file."
    )

let private toolsFor (workspace: IWorkspace) : AITool list =
    [
        readFile workspace
        writeFile workspace
        BuiltinEditTools.CreateEditFileTool workspace
        BuiltinSearchTools.CreateGlobTool workspace
        BuiltinSearchTools.CreateGrepTool workspace
    ]

type WorkspaceTools(sessions: ISessionStore, runtime: IWorkspaceRuntime) =
    let workspaces = ConcurrentDictionary<SessionId, IWorkspace>()

    let find (context: ToolSourceContext) (cancellationToken: CancellationToken) =
        task {
            match workspaces.TryGetValue context.SessionId with
            | true, workspace -> return Some workspace
            | _ ->
                match! sessions.GetSession(context.Tenant, context.SessionId, cancellationToken) with
                | null -> return None
                | session ->
                    let! workspace = runtime.Bind(session, null, cancellationToken)
                    workspaces[context.SessionId] <- workspace
                    return Some workspace
        }

    interface IToolSource with
        member _.GetTools(context, cancellationToken) =
            task {
                let! workspace = find context cancellationToken
                let tools = workspace |> Option.map toolsFor |> Option.defaultValue []
                return tools :> IReadOnlyList<AITool>
            }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            let close =
                task {
                    for workspace in workspaces.Values do
                        do! workspace.DisposeAsync()
                }

            ValueTask close
```

Register it with a runtime and a policy that asks before writing:

```csharp tab="C#"
using Legate.Workspace.Process;

legate.Workspace.UseRuntime(new ProcessWorkspaceRuntime(
    new ProcessWorkspaceRuntimeOptions { Root = Path.GetFullPath("workspaces") }, null, null));
legate.Tools.AddSource<WorkspaceTools>();
legate.Permissions.UsePolicy(new AskForWritesAndExecPermissionPolicy());
```

```fsharp tab="F#"
open Legate.Workspace.Process

let options = ProcessWorkspaceRuntimeOptions(Root = Path.GetFullPath "workspaces")
legate.Workspace.UseRuntime(ProcessWorkspaceRuntime(options, null, null)) |> ignore
legate.Tools.AddSource<WorkspaceTools>() |> ignore
legate.Permissions.UsePolicy(AskForWritesAndExecPermissionPolicy()) |> ignore
```

This example keeps every workspace open until the application stops. In a long-running service, dispose of a workspace when its session is finished.

## Add a shell tool

`IWorkspace.Exec` runs a command in the workspace. Create this tool where `workspace` is in scope and add it to the list above:

```csharp tab="C#"
var exec = AIFunctionFactory.Create(
    async (string command, CancellationToken token) =>
    {
        var result = await workspace.Exec(command, TimeSpan.FromMinutes(2), null, token);
        return $"exit code {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}";
    }, "exec", "Runs a shell command in the workspace.");
```

```fsharp tab="F#"
let exec =
    AIFunctionFactory.Create(
        Func<string, CancellationToken, Task<string>>(fun command cancellationToken ->
            task {
                let! result = workspace.Exec(command, TimeSpan.FromMinutes 2.0, null, cancellationToken)
                return $"exit code {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}"
            }),
        "exec",
        "Runs a shell command in the workspace."
    )
```

On Windows the command runs in `cmd`, and elsewhere in `/bin/sh`. When the time limit passes, `WorkspaceExecResult.TimedOut` is true.

## Work in an existing folder

A tool that runs on a developer's machine usually works on the files that are already there:

```bash
dotnet add package Legate.Workspace.HostDirectory
```

```csharp tab="C#"
using Legate.Workspace.HostDirectory;

legate.Workspace.UseRuntime(new HostDirectoryWorkspaceRuntime(
    new HostDirectoryWorkspaceRuntimeOptions { Root = Directory.GetCurrentDirectory() }, null, null));
```

```fsharp tab="F#"
open Legate.Workspace.HostDirectory

let options = HostDirectoryWorkspaceRuntimeOptions(Root = Directory.GetCurrentDirectory())
legate.Workspace.UseRuntime(HostDirectoryWorkspaceRuntime(options, null, null)) |> ignore
```

All sessions share this folder and can overwrite each other's changes.

## Run commands in a container

```bash
dotnet add package Legate.Workspace.Docker
```

```csharp tab="C#"
using Legate.Workspace.Docker;

legate.UseDocker(builder.Configuration);
```

```fsharp tab="F#"
open Legate.Workspace.Docker

legate.UseDocker(builder.Configuration) |> ignore
```

```json title="appsettings.json"
{
  "Legate": {
    "Workspace": {
      "Mode": "Docker",
      "Docker": {
        "Root": "/srv/legate/workspaces",
        "Image": "python:3.13-slim",
        "Network": "none",
        "CpuLimit": 1,
        "MemoryLimit": "512m",
        "User": "65534:65534"
      }
    }
  }
}
```

Legate runs the `docker` command, so it must be installed and your process must be allowed to use it. The image must contain a shell and `sleep`.

By default every session's container mounts the same `Root` folder, so sessions can read each other's files. Give each session its own folder by adding one line to `WorkspaceTools`, before the call to `Bind`:

```csharp tab="C#"
session.WorkspaceBinding = session.Id.ToString();
```

```fsharp tab="F#"
let session = { session with WorkspaceBinding = string session.Id }
```

Two more things to know before you rely on it:

- **The network is open by default.** Set `Network` to `none`, or to a Docker network you control.
- **Leave out the glob and grep tools.** They search the folder on the host directly and do not run in the container.

Legate removes the container when the workspace is disposed. The files stay in `Root`.
