// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.ExceptionsTests

open System
open System.Collections.Generic
open FsUnit.Xunit
open Legate
open Xunit

let session = SessionId.New()

[<Fact>]
let ``Every subtype derives from LegateException`` () =
    let assertDerived (ty: Type) =
        ty.IsSubclassOf(typeof<LegateException>) |> should equal true

    assertDerived typeof<SessionNotFoundException>
    assertDerived typeof<InvalidSessionStateException>
    assertDerived typeof<AdmissionRejectedException>
    assertDerived typeof<ProviderException>
    assertDerived typeof<DeadlineExceededException>
    assertDerived typeof<WorkspaceException>
    assertDerived typeof<ToolException>
    assertDerived typeof<ProviderNotRegisteredException>
    assertDerived typeof<InvalidBlobKeyException>
    assertDerived typeof<AgentNotFoundException>
    assertDerived typeof<ReadOnlyAgentStoreException>
    assertDerived typeof<InvalidPackagePathException>
    assertDerived typeof<PackageLeaseException>
    assertDerived typeof<ReplyMismatchException>
    assertDerived typeof<ModelDeniedException>
    assertDerived typeof<PermissionApprovalRequiredException>

[<Fact>]
let ``SessionNotFoundException carries the session id and message`` () =
    let ex = SessionNotFoundException(session, "Session 01ABCD not found.")

    ex.SessionId |> should equal session
    ex.Message |> should equal "Session 01ABCD not found."

[<Fact>]
let ``InvalidSessionStateException carries the session id and state`` () =
    let ex = InvalidSessionStateException(session, "Closed", "Session is closed.")

    ex.SessionId |> should equal session
    ex.CurrentState |> should equal "Closed"
    ex.Message |> should equal "Session is closed."

[<Fact>]
let ``AdmissionRejectedException carries the reason`` () =
    let ex = AdmissionRejectedException("saturated", "Request rejected.")

    ex.Reason |> should equal "saturated"
    ex.Message |> should equal "Request rejected."

[<Fact>]
let ``ProviderException carries provider id, status, and retry-after`` () =
    let ex =
        ProviderException("openai", Nullable 429, Nullable(TimeSpan.FromSeconds 30.), "Rate limited.")

    ex.ProviderId |> should equal "openai"
    ex.Status |> should equal (Nullable 429)
    ex.RetryAfter |> should equal (Nullable(TimeSpan.FromSeconds 30.))
    ex.Message |> should equal "Rate limited."

[<Fact>]
let ``ProviderException status and retry-after are nullable`` () =
    let ex =
        ProviderException("openai", Nullable<int>(), Nullable<TimeSpan>(), "Upstream error.")

    ex.Status |> should equal (Nullable<int>())
    ex.RetryAfter |> should equal (Nullable<TimeSpan>())
    ex.Status.HasValue |> should equal false
    ex.RetryAfter.HasValue |> should equal false

[<Fact>]
let ``DeadlineExceededException carries the operation name`` () =
    let ex = DeadlineExceededException("PromptAndWait", "The wait timed out.")

    ex.OperationName |> should equal "PromptAndWait"
    ex.Message |> should equal "The wait timed out."

[<Fact>]
let ``WorkspaceException carries a nullable workspace path`` () =
    let tied = WorkspaceException("/workspaces/abc", "Bind failed.")
    let untied = WorkspaceException(null |> box |> unbox<string>, "Teardown failed.")

    tied.WorkspacePath |> should equal "/workspaces/abc"
    tied.Message |> should equal "Bind failed."
    untied.WorkspacePath |> should equal null
    untied.Message |> should equal "Teardown failed."

[<Fact>]
let ``ToolException carries the tool name`` () =
    let ex = ToolException("mcp:github", "MCP server failed to start.")

    ex.ToolName |> should equal "mcp:github"
    ex.Message |> should equal "MCP server failed to start."

[<Fact>]
let ``ProviderNotRegisteredException carries the provider id and registered list`` () =
    let registered = [ "anthropic"; "openai" ] :> IReadOnlyList<string>

    let ex =
        ProviderNotRegisteredException("google", registered, "No LLM provider is registered under 'google'.")

    ex.ProviderId |> should equal "google"
    ex.RegisteredProviders |> should equal registered
    ex.Message |> should equal "No LLM provider is registered under 'google'."

[<Fact>]
let ``InvalidBlobKeyException carries the offending key`` () =
    let ex =
        InvalidBlobKeyException("../escape", "A blob key may not contain '..' segments.")

    ex.Key |> should equal "../escape"
    ex.Message |> should equal "A blob key may not contain '..' segments."

[<Fact>]
let ``AgentNotFoundException carries the agent id`` () =
    let agent = AgentId.New()

    let ex = AgentNotFoundException(agent, "Agent 01ABCD not found.")

    ex.AgentId |> should equal agent
    Assert.Null ex.AgentName
    ex.Message |> should equal "Agent 01ABCD not found."

[<Fact>]
let ``AgentNotFoundException carries the name the call used`` () =
    let ex = AgentNotFoundException("support", "No agent is named support.")

    ex.AgentName |> should equal "support"
    ex.AgentId |> should equal Unchecked.defaultof<AgentId>
    ex.Message |> should equal "No agent is named support."

[<Fact>]
let ``ReadOnlyAgentStoreException carries the refused operation`` () =
    let ex = ReadOnlyAgentStoreException("UpsertCustomTool", "The store is read-only.")

    ex.Operation |> should equal "UpsertCustomTool"
    ex.Message |> should equal "The store is read-only."

[<Fact>]
let ``InvalidPackagePathException carries the offending path`` () =
    let ex =
        InvalidPackagePathException("..\\escape", "A package path must not contain '..' segments.")

    ex.Path |> should equal "..\\escape"
    ex.Message |> should equal "A package path must not contain '..' segments."

[<Fact>]
let ``PackageLeaseException carries the agent id, owner, and operation`` () =
    let agent = AgentId.New()

    let ex =
        PackageLeaseException(agent, "sync-worker-1", "renew", "The lease was lost.")

    ex.AgentId |> should equal agent
    ex.Owner |> should equal "sync-worker-1"
    ex.Operation |> should equal "renew"
    ex.Message |> should equal "The lease was lost."

[<Fact>]
let ``ReplyMismatchException carries the session id and request id`` () =
    let ex =
        ReplyMismatchException(session, "req-9", "The reply answered no pending request.")

    ex.SessionId |> should equal session
    ex.RequestId |> should equal "req-9"
    ex.Message |> should equal "The reply answered no pending request."

[<Fact>]
let ``ModelDeniedException carries the provider id, model, and client-safe message`` () =
    let ex =
        ModelDeniedException("anthropic", "claude-sonnet", "Model is not on your plan.")

    ex.ProviderId |> should equal "anthropic"
    ex.Model |> should equal "claude-sonnet"
    ex.Message |> should equal "Model is not on your plan."

[<Fact>]
let ``PermissionApprovalRequiredException carries session, turn, request, and tool`` () =
    let turn = TurnId.New()

    let ex =
        PermissionApprovalRequiredException(
            session,
            turn,
            "req-7",
            "exec",
            "The turn needs approval for tool 'exec' (request req-7)."
        )

    ex.SessionId |> should equal session
    ex.TurnId |> should equal turn
    ex.RequestId |> should equal "req-7"
    ex.ToolName |> should equal "exec"

    ex.Message
    |> should equal "The turn needs approval for tool 'exec' (request req-7)."

[<Fact>]
let ``PermissionApprovalRequiredException exposes only the four correlation properties`` () =
    let names =
        typeof<PermissionApprovalRequiredException>
            .GetProperties(
                System.Reflection.BindingFlags.DeclaredOnly
                ||| System.Reflection.BindingFlags.Instance
                ||| System.Reflection.BindingFlags.Public
            )
        |> Seq.map (fun property -> property.Name)
        |> Set.ofSeq

    names
    |> should
        equal
        (Set.ofList
            [
                "SessionId"
                "TurnId"
                "RequestId"
                "ToolName"
            ])

[<Fact>]
let ``Messages are returned exactly as given without appended data`` () =
    let exs: exn list =
        [
            SessionNotFoundException(session, "msg-a")
            InvalidSessionStateException(session, "Running", "msg-b")
            AdmissionRejectedException("saturated", "msg-c")
            ProviderException("openai", Nullable 429, Nullable(TimeSpan.FromSeconds 30.), "msg-d")
            DeadlineExceededException("PromptAndWait", "msg-e")
            WorkspaceException("/workspaces/abc", "msg-f")
            ToolException("mcp:github", "msg-g")
            ProviderNotRegisteredException(
                "google",
                ([ "anthropic" ] :> System.Collections.Generic.IReadOnlyList<string>),
                "msg-h"
            )
            InvalidBlobKeyException("../escape", "msg-i")
            AgentNotFoundException(AgentId.New(), "msg-j")
            ReadOnlyAgentStoreException("DeleteAgent", "msg-k")
            InvalidPackagePathException("../escape", "msg-l")
            PackageLeaseException(AgentId.New(), "sync-worker-1", "acquire", "msg-m")
            ReplyMismatchException(session, "req-1", "msg-n")
            ModelDeniedException("anthropic", "claude-sonnet", "msg-o")
            PermissionApprovalRequiredException(session, TurnId.New(), "req-2", "exec", "msg-p")
        ]

    exs
    |> List.map (fun e -> e.Message)
    |> should
        equal
        [
            "msg-a"
            "msg-b"
            "msg-c"
            "msg-d"
            "msg-e"
            "msg-f"
            "msg-g"
            "msg-h"
            "msg-i"
            "msg-j"
            "msg-k"
            "msg-l"
            "msg-m"
            "msg-n"
            "msg-o"
            "msg-p"
        ]

[<Fact>]
let ``Exceptions are catchable as LegateException`` () =
    (fun () ->
        try
            raise (InvalidSessionStateException(session, "Closed", "Session is closed."))
        with :? LegateException as e ->
            box e |> ignore)
    |> should not' (throw typeof<LegateException>)
