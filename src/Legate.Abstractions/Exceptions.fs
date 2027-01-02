// SPDX-License-Identifier: Apache-2.0
namespace Legate

/// Stable reason a receiving node refused a session scope before execution.
type SessionScopeRejectionReason =
    /// The request supplied no valid current session address or trusted scope.
    | InvalidScope = 0
    /// The addressed session and the carried scope disagree.
    | AddressMismatch = 1
    /// The receiving node has no authorized host binding for the tenant.
    | ScopeUnavailable = 2
    /// A response does not belong to the addressed session.
    | ResponseMismatch = 3
    /// The operation is not an externally admitted session command.
    | UnsupportedOperation = 4
    /// The node is no longer admitting session traffic.
    | NodeStopping = 5

/// A receiving node refused session routing before activation or mutation.
[<Sealed>]
type SessionScopeRejectedException(reason: SessionScopeRejectionReason) =
    inherit LegateException("The receiving node refused the session scope: " + reason.ToString() + ".")

    /// The stable rejection reason. The message contains no session data.
    member _.Reason = reason

open System
open System.Collections.Generic

/// Safe category for a completion destination or persistence-format refusal.
type CompletionRoutingReason =
    /// The destination identifier does not match the supported syntax.
    | Invalid = 0
    /// This tenant has no registration for the destination.
    | Unknown = 1
    /// The registered destination could not be constructed or validated.
    | Unavailable = 2
    /// The options or delivery record requires an unsupported format.
    | UnsupportedFormat = 3

/// A fail-closed routing refusal, without factory exceptions, endpoints or payloads.
/// <param name="tenant">The tenant, when known.</param>
/// <param name="sessionId">The session, when known.</param>
/// <param name="destinationId">A valid bounded logical destination identifier, or null.</param>
/// <param name="reason">The safe refusal category.</param>
[<Sealed>]
type CompletionRoutingException
    (
        tenant: Nullable<TenantId>,
        sessionId: Nullable<SessionId>,
        destinationId: string | null,
        reason: CompletionRoutingReason
    ) =
    inherit
        LegateException(
            $"Completion routing refused ({reason}); configure the tenant destination or use a supported clean-start format."
        )

    /// The tenant, when known.
    member _.Tenant = tenant

    /// The session, when known.
    member _.SessionId = sessionId

    /// The logical identifier, or null. Invalid input is never retained.
    member _.DestinationId =
        match destinationId with
        | null -> null
        | id when System.Text.RegularExpressions.Regex.IsMatch(id, "\\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\z") -> id
        | _ -> null

    /// The safe refusal category.
    member _.Reason = reason

// The typed exception family the public API throws. Control-plane
// precondition failures throw these; anything after a turn is accepted is a
// turn outcome returned through TurnResult. Structured context travels on
// properties, never parsed from messages, and messages never embed secrets
// or tool arguments.

/// Raised when a call references a session that does not exist.
/// <param name="sessionId">The id of the session that could not be found.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type SessionNotFoundException(sessionId: SessionId, message: string) =
    inherit LegateException(message)

    /// The id of the session that could not be found.
    member _.SessionId = sessionId

/// Raised when a call targets a session in a state that does not allow it,
/// for example prompting a closed session.
/// <param name="sessionId">The id of the session that was in the unexpected state.</param>
/// <param name="currentState">The state the session was in when the call was made.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type InvalidSessionStateException(sessionId: SessionId, currentState: string, message: string) =
    inherit LegateException(message)

    /// The id of the session that was in the unexpected state.
    member _.SessionId = sessionId

    /// The state the session was in when the call was made.
    member _.CurrentState = currentState

/// Raised when admission control rejects a request, for example because the
/// coordinator is saturated or the host has exhausted its allowance.
/// <param name="reason">The structured reason admission rejected the request.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type AdmissionRejectedException(reason: string, message: string) =
    inherit LegateException(message)

    /// The structured reason admission rejected the request.
    member _.Reason = reason

/// Raised when an LLM provider call fails before a turn outcome can carry the
/// failure, such as rate limiting or an upstream error the host may act on.
/// <param name="providerId">The id of the provider that failed.</param>
/// <param name="status">The HTTP status the provider returned, when the failure has one.</param>
/// <param name="retryAfter">The delay the provider asked callers to respect before retrying, when it advertises one.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ProviderException(providerId: string, status: Nullable<int>, retryAfter: Nullable<TimeSpan>, message: string) =
    inherit LegateException(message)

    /// The id of the provider that failed.
    member _.ProviderId = providerId

    /// The HTTP status the provider returned, when the failure has one.
    member _.Status = status

    /// The delay the provider asked callers to respect before retrying, when it advertises one.
    member _.RetryAfter = retryAfter

/// Raised when a bounded operation exceeds its deadline, such as a wait on
/// PromptAndWait or a bounded control-plane call.
/// <param name="operationName">The name of the operation that exceeded its deadline.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type DeadlineExceededException(operationName: string, message: string) =
    inherit LegateException(message)

    /// The name of the operation that exceeded its deadline.
    member _.OperationName = operationName

/// Raised when a workspace operation fails, such as binding or tearing down
/// the sandbox a turn runs in.
/// <param name="workspacePath">The workspace path the failing operation bound to, or null when the failure is not tied to a specific path.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type WorkspaceException(workspacePath: string, message: string) =
    inherit LegateException(message)

    /// The workspace path the failing operation bound to, or null when the
    /// failure is not tied to a specific path.
    member _.WorkspacePath = workspacePath

/// Raised when a tool fails at the infrastructure level, such as an MCP
/// server that cannot be started or a tool source that fails to load.
/// <param name="toolName">The name of the tool that failed.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ToolException(toolName: string, message: string) =
    inherit LegateException(message)

    /// The name of the tool that failed.
    member _.ToolName = toolName

/// Raised when a call resolves a model through a provider that no
/// <see cref="T:Legate.ILlmProviderRegistry" /> has registered. Control-plane
/// precondition failure: nothing was sent to the provider. The message lists
/// the registered provider ids; it never embeds secrets.
/// <param name="providerId">The id of the provider that was not registered.</param>
/// <param name="registeredProviders">The ids of the registered providers.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ProviderNotRegisteredException(providerId: string, registeredProviders: IReadOnlyList<string>, message: string) =
    inherit LegateException(message)

    /// The id of the provider that was not registered.
    member _.ProviderId = providerId

    /// The ids of the providers the registry knows about.
    member _.RegisteredProviders: IReadOnlyList<string> = registeredProviders

/// Raised when a blob key or prefix fails contract validation, such as a
/// rooted path, a <c>..</c> segment, a backslash, or a NUL character. The
/// offending key travels on a property so hosts can report it without
/// parsing messages.
/// <param name="key">The offending key or prefix exactly as passed.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type InvalidBlobKeyException(key: string, message: string) =
    inherit LegateException(message)

    /// The offending key or prefix exactly as passed.
    member _.Key = key

/// Raised when an event-journal write breaches one of the runtime's
/// configured limits: the per-event byte limit, the per-session event-count
/// limit, the per-session byte limit, or the append batch-size limit. The
/// store reports the breach before any part of the batch lands, so a
/// rejected append never leaves a partial write. The limit values
/// themselves are runtime options the host configures; only the reporting
/// shape is contractual.
/// <param name="limitKind">Which limit was breached: "perEventBytes", "perSessionCount", "perSessionBytes", or "batchSize".</param>
/// <param name="limit">The configured limit that was breached.</param>
/// <param name="observed">The observed size or count that breached the limit.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type EventLimitExceededException(limitKind: string, limit: int64, observed: int64, message: string) =
    inherit LegateException(message)

    /// Which limit was breached: "perEventBytes", "perSessionCount",
    /// "perSessionBytes", or "batchSize". Never contains secrets or tool
    /// arguments.
    member _.LimitKind = limitKind

    /// The configured limit that was breached.
    member _.Limit = limit

    /// The observed size or count that breached the limit.
    member _.Observed = observed

/// Raised when a call references an agent that does not exist, such as
/// upserting a custom tool onto a missing agent or opening a session with an
/// unknown agent name.
[<Sealed>]
type AgentNotFoundException private (agentId: AgentId, agentName: string | null, message: string) =
    inherit LegateException(message)

    /// Creates the exception for a call that referred to the agent by id.
    /// <param name="agentId">The id of the agent that could not be found.</param>
    /// <param name="message">The exception message, without secrets or tool arguments.</param>
    new(agentId: AgentId, message: string) = AgentNotFoundException(agentId, null, message)

    /// Creates the exception for a call that referred to the agent by name.
    /// <param name="agentName">The name of the agent that could not be found.</param>
    /// <param name="message">The exception message, without secrets or tool arguments.</param>
    new(agentName: string, message: string) = AgentNotFoundException(Unchecked.defaultof<AgentId>, agentName, message)

    /// The id of the agent that could not be found, or the default value when
    /// the call referred to it by name.
    member _.AgentId = agentId

    /// The name of the agent that could not be found, or null when the call
    /// referred to it by id.
    member _.AgentName: string | null = agentName

/// Raised when a call targets an agent that exists but is disabled, such as
/// rebinding a session onto an agent the runtime accepts no new sessions
/// for. Disabled agents keep their existing sessions runnable; only the
/// rebind (or open) onto one is rejected.
/// <param name="agentId">The id of the disabled agent.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type AgentDisabledException(agentId: AgentId, message: string) =
    inherit LegateException(message)

    /// The id of the disabled agent.
    member _.AgentId = agentId

/// Raised when a write is attempted on an agent store that only implements
/// reads, such as a file-based store that loads agents and custom tools
/// from a directory it never writes to. Read-only implementations are
/// documented and supported for both agent store contracts; every write
/// method throws this instead of failing some other way.
/// <param name="operation">The name of the store operation the store refused.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ReadOnlyAgentStoreException(operation: string, message: string) =
    inherit LegateException(message)

    /// The name of the store operation the store refused. Never contains
    /// secrets or tool arguments.
    member _.Operation = operation

/// Raised when a package entry path fails the
/// <see cref="T:Legate.AgentPackagePaths" /> normalisation rules, such as a
/// rooted path, a <c>..</c> segment, or an empty result. The offending path
/// travels on a property so hosts can report it without parsing messages.
/// <param name="path">The offending path exactly as passed.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type InvalidPackagePathException(path: string, message: string) =
    inherit LegateException(message)

    /// The offending path exactly as passed, before normalisation.
    member _.Path = path

/// Raised when a <see cref="T:Legate.Reply" /> answers no pending request:
/// the request id is unknown or was already resolved. The request id travels
/// on a property so hosts can report it without parsing messages; it never
/// embeds secrets or tool arguments.
/// <param name="sessionId">The id of the session the reply targeted.</param>
/// <param name="requestId">The request or question id the reply carried, exactly as passed.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ReplyMismatchException(sessionId: SessionId, requestId: string, message: string) =
    inherit LegateException(message)

    /// The id of the session the reply targeted.
    member _.SessionId = sessionId

    /// The request or question id the reply carried, exactly as passed.
    /// For a <see cref="T:Legate.PermissionDecision" /> this is the
    /// permission request id; for a <see cref="T:Legate.QuestionAnswer" />
    /// it is the question id.
    member _.RequestId = requestId

/// Raised when a <see cref="M:Legate.IAgentPackageLeaseService.WithLease*" />
/// precondition fails: the lease could not be acquired, a renewal was lost
/// or timed out, or the lease was lost during the work. The operation
/// context travels on properties so hosts can report it without parsing
/// messages; it never embeds secrets.
/// <param name="agentId">The agent whose package lease failed.</param>
/// <param name="owner">The owner identity that held or wanted the lease.</param>
/// <param name="operation">The lease operation that failed: "acquire", "renew", or "hold".</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type PackageLeaseException(agentId: AgentId, owner: string, operation: string, message: string) =
    inherit LegateException(message)

    /// The agent whose package lease failed.
    member _.AgentId = agentId

    /// The owner identity that held or wanted the lease. Never contains
    /// secrets.
    member _.Owner = owner

    /// The lease operation that failed: "acquire" when the lease could not
    /// be acquired, "renew" when a renewal was lost or timed out, or
    /// "hold" when the lease was lost during the work. Never contains
    /// secrets or tool arguments.
    member _.Operation = operation

/// Raised when a session exists but its event journal no longer does: it
/// was archived or deleted by cleanup before the read. Distinct from end of
/// stream: there are events the caller will never see. The session id
/// travels on a property so hosts can report it without parsing messages.
/// <param name="sessionId">The id of the session whose journal is gone.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type SessionJournalExpiredException(sessionId: SessionId, message: string) =
    inherit LegateException(message)

    /// The id of the session whose journal is gone.
    member _.SessionId = sessionId

/// Raised when a live event subscriber falls behind its bounded channel:
/// the publisher never stalls the turn, so the slow subscriber is
/// disconnected instead. The reason is a stable string, never parsed from
/// messages.
/// <param name="sessionId">The id of the session the subscriber lagged on.</param>
/// <param name="reason">Why the subscriber was disconnected: "slowSubscriber" when its bounded channel overflowed.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type SessionSubscriptionLaggedException(sessionId: SessionId, reason: string, message: string) =
    inherit LegateException(message)

    /// The id of the session the subscriber lagged on.
    member _.SessionId = sessionId

    /// Why the subscriber was disconnected: "slowSubscriber" when its
    /// bounded channel overflowed. Never contains secrets or tool
    /// arguments.
    member _.Reason = reason

/// Raised when a session already holds the maximum live event subscribers:
/// the new subscription is rejected instead of evicting an existing one.
/// The limit travels on a property so hosts can report it without parsing
/// messages.
/// <param name="sessionId">The id of the session that is fully subscribed.</param>
/// <param name="limit">The maximum live subscribers the session holds.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type SessionSubscriptionLimitExceededException(sessionId: SessionId, limit: int, message: string) =
    inherit LegateException(message)

    /// The id of the session that is fully subscribed.
    member _.SessionId = sessionId

    /// The maximum live subscribers the session holds.
    member _.Limit = limit

/// Raised when a host model policy denies a tenant-provider-model call
/// before the runtime contacts the provider. Control-plane precondition
/// failure: nothing was sent to the provider, no key was derived, and no
/// client was built. The message is the policy's client-safe text, so it
/// never contains secrets, keys, or internal topology; hosts never parse
/// it, and the provider and model travel on properties.
/// <param name="providerId">The id of the provider the denied call targeted.</param>
/// <param name="model">The model id the denied call named.</param>
/// <param name="message">The client-safe reason the policy denied the call, without secrets, keys, or internal topology.</param>
[<Sealed>]
type ModelDeniedException(providerId: string, model: string, message: string) =
    inherit LegateException(message)

    /// The id of the provider the denied call targeted.
    member _.ProviderId = providerId

    /// The model id the denied call named.
    member _.Model = model

/// Raised when a PromptAndWait turn suspends on a permission request the
/// configured policy could not decide alone: the turn waits on a host
/// reply instead of settling, so the wait surfaces the suspension as a
/// typed exception rather than hanging. Properties only, no resume-handle
/// object: the host catches, replies with a PermissionDecision carrying the
/// request id, then calls PromptAndWaitAsync again. The message is
/// secret-free: it names the session, turn, request, and tool, never tool
/// arguments.
/// <param name="sessionId">The id of the session whose turn suspended.</param>
/// <param name="turnId">The id of the turn waiting on the decision.</param>
/// <param name="requestId">The id the host answers a PermissionDecision with.</param>
/// <param name="toolName">The name of the tool awaiting permission.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type PermissionApprovalRequiredException
    (sessionId: SessionId, turnId: TurnId, requestId: string, toolName: string, message: string) =
    inherit LegateException(message)

    /// The id of the session whose turn suspended.
    member _.SessionId = sessionId

    /// The id of the turn waiting on the decision.
    member _.TurnId = turnId

    /// The id the host answers a PermissionDecision with.
    member _.RequestId = requestId

    /// The name of the tool awaiting permission.
    member _.ToolName = toolName

/// Raised when an image or video artifact breaches one of the
/// <see cref="T:Legate.ArtifactOptions" /> caps: the encoded byte limit,
/// the decoded byte limit, the per-side dimension limits, or the pixel
/// count limit. The store reports the breach before any byte lands, so a
/// rejected put never leaves a partial write. The limit values themselves
/// are host options; only the reporting shape is contractual.
/// <param name="limitKind">Which limit was breached: "encodedBytes", "decodedBytes", "width", "height", or "pixels".</param>
/// <param name="limit">The configured limit that was breached.</param>
/// <param name="observed">The observed size, dimension, or count that breached the limit.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ArtifactLimitExceededException(limitKind: string, limit: int64, observed: int64, message: string) =
    inherit LegateException(message)

    /// Which limit was breached: "encodedBytes", "decodedBytes", "width",
    /// "height", or "pixels". Never contains secrets or tool arguments.
    member _.LimitKind = limitKind

    /// The configured limit that was breached.
    member _.Limit = limit

    /// The observed size, dimension, or count that breached the limit.
    member _.Observed = observed

/// Raised when an image or video artifact payload cannot be decoded or
/// recognised: random bytes, a truncated image, or an unknown video
/// container. Caps fail closed, so undecodable payloads are rejected with
/// this instead of stored. The reason is a stable string from a fixed set
/// ("emptyPayload", "undecodableImage", "unrecognizedVideoContainer",
/// "unsupportedMediaType"); hosts never parse the message.
/// <param name="reason">Why the payload was rejected, from the fixed set above.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type ArtifactDecodeException(reason: string, message: string) =
    inherit LegateException(message)

    /// Why the payload was rejected: "emptyPayload", "undecodableImage",
    /// "unrecognizedVideoContainer", or "unsupportedMediaType". Never
    /// contains secrets or tool arguments.
    member _.Reason = reason

/// Raised when an agent is saved with a schedule whose cron expression or
/// time zone is invalid: the cron is not a 5-field standard-form expression
/// or the time zone is unknown to the system and the Windows-name fallback.
/// The offending values travel on properties so hosts can report them
/// without parsing messages; the message never embeds the schedule text
/// beyond naming the failure.
/// <param name="agentId">The id of the agent whose schedule was rejected.</param>
/// <param name="cron">The offending cron expression exactly as passed, or null when none was supplied.</param>
/// <param name="timeZone">The offending time-zone id exactly as passed, or null when none was supplied.</param>
/// <param name="message">The exception message, without secrets or tool arguments.</param>
[<Sealed>]
type InvalidAgentScheduleException(agentId: AgentId, cron: string | null, timeZone: string | null, message: string) =
    inherit LegateException(message)

    /// The id of the agent whose schedule was rejected.
    member _.AgentId = agentId

    /// The offending cron expression exactly as passed, or null when none
    /// was supplied.
    member _.Cron: string | null = cron

    /// The offending time-zone id exactly as passed, or null when none was
    /// supplied.
    member _.TimeZone: string | null = timeZone
