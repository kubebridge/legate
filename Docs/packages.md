# Packages

This page helps you choose which NuGet packages to install. All of them target .NET 10 and share one version number.

## Common combinations

| You build | Install |
|---|---|
| A console or desktop tool | `Legate`, `Legate.Storage.Sqlite`, `Legate.Workspace.Process`, a provider |
| A web service on one server | `Legate.AspNetCore`, `Legate.Storage.Sqlite`, a provider |
| A web service on several servers | `Legate.AspNetCore`, `Legate.Storage.Postgres`, `Legate.Workspace.Process`, a provider |
| Tests | `Legate`, `Legate.Storage.InMemory`, `Legate.Workspace.Process` |

## Core

| Package | Contents |
|---|---|
| `Legate` | The runtime. Every application needs it. |
| `Legate.AspNetCore` | Registration for ASP.NET Core. Brings in the core, in-memory storage and the process workspace. |
| `Legate.Abstractions` | Interfaces and data types. Reference it from a library that only defines tools or stores. |
| `Legate.Mcp` | Tools from [MCP servers](mcp.md). |

## Model providers

| Package | Provider |
|---|---|
| `Legate.Llm.OpenAI` | OpenAI, and any server with the same API, such as Ollama. |
| `Legate.Llm.Anthropic` | Anthropic. |
| `Legate.Llm.Google` | Google Gemini. |

See [Model providers](model-providers.md).

## Storage

| Package | Stores |
|---|---|
| `Legate.Storage.InMemory` | Everything, until the process ends. |
| `Legate.Storage.Sqlite` | Everything, in one file, for one process. |
| `Legate.Storage.Postgres` | Sessions, events and agents, for many servers. |
| `Legate.Storage.S3` | Files. |
| `Legate.Storage.FileSystem` | Files, in a folder. |
| `Legate.Storage.Migrations` | The table definitions. Installed with SQLite and Postgres. |
| `Legate.Storage.Packages` | A helper for agent packages. Nothing in these guides needs it. |

See [Store sessions](storage.md).

## Workspaces

| Package | Workspace |
|---|---|
| `Legate.Workspace.Process` | A folder per session. |
| `Legate.Workspace.HostDirectory` | An existing folder. |
| `Legate.Workspace.Docker` | A container per session. |

See [Workspaces](workspaces.md).

## Clusters

| Package | Purpose |
|---|---|
| `Legate.Cluster.Kubernetes` | Lets pods [find each other](kubernetes.md). |
| `Legate.Coordination.Redis` | Meant to share model limits between nodes. In 0.1.3 it only adds a health check, and limits nothing. |

A cluster of fixed servers needs no extra package.
