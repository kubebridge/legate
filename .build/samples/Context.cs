// SPDX-License-Identifier: Apache-2.0
// What a reader of the guides already has when they reach a fragment. Only compiled, never run. See .build/Samples.fs.
using Legate;
using Legate.AspNetCore;
using Microsoft.Extensions.AI;
using System.Text.Json;
using SessionOptions = Legate.SessionOptions;

public abstract class Context
{
    protected static string[] args = default!;
    protected static WebApplicationBuilder builder = default!;
    protected static WebApplication app = default!;
    protected static IHost host = default!;
    protected static IServiceCollection services = default!;
    protected static IServiceProvider provider = default!;
    protected static IConfiguration configuration = default!;
    protected static string connectionString = default!;
    protected static ILogger logger = default!;
    protected static HttpContext context = default!;
    protected static CancellationToken cancellationToken = default!;
    protected static CancellationToken ct = default!;

    protected static LegateBuilder legate = default!;
    protected static SessionClient client = default!;
    protected static AgentId agentId = default!;
    protected static TenantId tenant = default!;
    protected static Session session = default!;
    protected static SessionId sessionId = default!;
    protected static string text = default!;
    protected static AcceptedOperation receipt = default!;
    protected static TurnResult result = default!;
    protected static SessionEvent evt = default!;
    protected static long upToSequence = default!;
    protected static string requestId = default!;
    protected static IAgentCustomToolStore definitions = default!;
    protected static IWorkspace workspace = default!;
    protected static byte[] secret = default!;
}

public sealed class RefundService
{
    public Task<bool> ExistsAsync(string orderId, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task CreateAsync(string orderId, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed class CustomerTools : IToolSource
{
    public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AITool>>([]);
}
