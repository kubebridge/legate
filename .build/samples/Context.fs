// SPDX-License-Identifier: Apache-2.0
// What a reader of the guides already has when they reach a fragment. Only compiled, never run. See .build/Samples.fs.
[<AutoOpen>]
module Context

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.AI
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Legate
open Legate.AspNetCore

let private some<'T> = Unchecked.defaultof<'T>

let args: string array = some
let builder: WebApplicationBuilder = some
let app: WebApplication = some
let host: IHost = some
let services: IServiceCollection = some
let provider: IServiceProvider = some
let configuration: IConfiguration = some
let connectionString: string = some
let logger: ILogger = some
let context: HttpContext = some
let cancellationToken: CancellationToken = some
let ct: CancellationToken = some

let legate: LegateBuilder = some
let client: SessionClient = some
let agentId: AgentId = some
let tenant: TenantId = some
let session: Session = some
let sessionId: SessionId = some
let text: string = some
let receipt: AcceptedOperation = some
let result: TurnResult = some
let evt: SessionEvent = some
let upToSequence: int64 = some
let requestId: string = some
let definitions: IAgentCustomToolStore = some
let workspace: IWorkspace = some
let secret: byte array = some

type RefundService() =
    member _.ExistsAsync(orderId: string, cancellationToken: CancellationToken) = Task.FromResult false

    member _.CreateAsync(orderId: string, idempotencyKey: string, cancellationToken: CancellationToken) =
        Task.CompletedTask

type CustomerTools() =
    interface IToolSource with
        member _.GetTools(_, _) =
            Task.FromResult<IReadOnlyList<AITool>>([])
