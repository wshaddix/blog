---
title: Hosting an MCP Server
order: 20
---

# Hosting an MCP Server

The same MCP primitives can run as a local stdio process or as a remote ASP.NET Core endpoint. Choose the transport from who connects and what the server needs to push back.

## stdio

stdio is the simplest local integration. The client launches the server as a child process and exchanges JSON-RPC messages on stdin and stdout. The process exits when the client closes the stream.

Use the generic host and the `ModelContextProtocol` package:

```csharp
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using System.ComponentModel;

var builder = Host.CreateApplicationBuilder(args);

// The MCP protocol owns stdout. Send every log line to stderr instead.
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "BillingMcpStdio", Version = "1.0.0" };
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();

[McpServerToolType]
public static class EchoTools
{
    [McpServerTool(Name = "echo"), Description("Echoes the input message.")]
    public static string Echo([Description("The message to echo.")] string message) => $"Echo: {message}";
}
```

The logging line is not optional. A single console line written to stdout corrupts the JSON-RPC stream and makes the client hang or report a parse error. If you use Serilog instead of `ILogger`, configure it to write to `standardErrorFromLevel` or leave the console sink off.

The `dotnet new mcpserver` template generates this shape with `PackAsTool`, `PackageType` set to `McpServer`, a single-file self-contained executable, and a `.mcp/server.json` manifest. A user can install or run it with `dnx` or `dotnet tool`, and the server keeps the process identity of the local user. There is no login to add for a local server unless the server calls a remote system that needs its own credential.

## Streamable HTTP

Use `ModelContextProtocol.AspNetCore` for a remote server. `AddMcpServer().WithHttpTransport()` and `MapMcp("/mcp")` map the Streamable HTTP endpoint. The transport uses HTTP `POST` requests and keeps the response open as a Server-Sent Events stream when the server sends progress, resource updates, or other messages back.

```csharp
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "BillingMcp", Version = "1.0.0" };
    })
    .WithHttpTransport(options =>
    {
        // Stateless is the right default for most remote servers.
        options.SessionMode = HttpServerSessionMode.Stateless;
    })
    .WithToolsFromAssembly();

var app = builder.Build();

app.MapMcp("/mcp");
app.Run();
```

A custom route works the same way: `app.MapMcp("/billing/mcp")`. The Streamable HTTP client connects directly to that route.

### Stateless, stateful, and hybrid

SDK 2.x defaults to **stateless** Streamable HTTP, which is also the recommended choice for most production servers. Set `SessionMode` explicitly so a future SDK default change does not silently change behavior:

| `SessionMode` | What it does | Use it when |
| --- | --- | --- |
| `HttpServerSessionMode.Stateless` | No `Mcp-Session-Id`, no in-memory session, every request is independent | Tools are request/response; serverless or multi-instance deployments; no unsolicited messages |
| `HttpServerSessionMode.Stateful` | Assigns an `Mcp-Session-Id`, keeps per-session server state in memory | Resource subscriptions, unsolicited notifications, per-client isolation, server-to-client requests against clients that need the `initialize` handshake |
| `HttpServerSessionMode.StatefulForInitializeClients` | Stateful for `initialize` clients, stateless for `2026-07-28` clients | Migrating a stateful server while serving both protocol eras on one endpoint |

Stateless mode works behind any load balancer and has no session-state memory cost. Stateful mode requires session affinity, and its sessions live in memory. The default idle timeout is 2 hours and the default maximum idle session count is 10,000. Tune `IdleTimeout` and `MaxIdleSessionCount` for your traffic, and remember that a restart drops every session. A client with an expired session gets `404 Session not found` and must initialize again.

The `2026-07-28` protocol revision moves away from the `initialize` handshake and `Mcp-Session-Id` on Streamable HTTP. A stateless server handles it directly. A stateful server rejects it with `UnsupportedProtocolVersion` so a dual-era client falls back to the handshake; `StatefulForInitializeClients` serves both paths at once. If you need per-session state on the stateless path, put it in an external store keyed by your own token or tenant id, not in a server field.

For per-session customization (for example, filtering tools by route or role), use `ConfigureSessionOptions` in stateful mode. It receives the session's `HttpContext` and `McpServerOptions`; in stateless mode it runs once per HTTP request instead.

## Server-Sent Events and legacy SSE

Streamable HTTP already uses Server-Sent Events for responses: a client `POST` can receive progress notifications and the final response on one SSE stream. That is the supported streaming path, and it works in stateless mode.

The older MCP SSE transport is a different wire protocol. It uses a long-lived `GET /sse` stream for server-to-client messages and a separate `POST /message?sessionId=...` for client-to-server messages. The SDK marks `EnableLegacySse` as obsolete (`MCP9004`) and disables the endpoints by default. It is only for older clients that cannot speak Streamable HTTP.

Legacy SSE always requires stateful mode. Enable it explicitly when you must serve a legacy client:

```csharp
using ModelContextProtocol.AspNetCore;

builder.Services
    .AddMcpServer()
    .WithHttpTransport(options =>
    {
        options.SessionMode = HttpServerSessionMode.Stateful;

#pragma warning disable MCP9004 // Enables the obsolete legacy SSE endpoints for old clients.
        options.EnableLegacySse = true;
#pragma warning restore MCP9004
    })
    .WithToolsFromAssembly();
```

With `MapMcp("/mcp")`, Streamable HTTP remains at `/mcp`, legacy SSE is `/mcp/sse`, and its message endpoint is `/mcp/message`. Do not set `EnableLegacySse` with `SessionMode = Stateless`; it throws at startup because SSE cannot work without a shared session.

Legacy SSE has a security and capacity cost: the `POST /message` returns `202 Accepted` before the handler runs, so a caller can queue work faster than the server completes it. Apply rate limiting and authorization to both routes, keep the legacy period short, and migrate clients to the Streamable HTTP endpoint. Moving a client is usually a change from `https://host/mcp/sse` to `https://host/mcp`; `HttpTransportMode.AutoDetect` tries Streamable HTTP first and falls back to SSE if needed.

## Production middleware and security

An unauthenticated MCP server exposes every registered tool to anyone who can reach the URL. The [authentication page](/csharp/mcp/authentication) covers JWT bearer validation, OAuth protected-resource metadata, and per-tool authorization filters. On the host itself:

### Restrict host names

Kestrel does not validate the `Host` header by default. Set `AllowedHosts` to loopback values for local servers or the exact public hostnames for production. Do not use `*` as a shortcut.

```json
{
  "AllowedHosts": "localhost;127.0.0.1;[::1]"
}
```

If a reverse proxy or load balancer terminates TLS, configure forwarded headers so the scheme and host are correct before authentication or metadata generation.

### CORS only for browser clients

CORS is not a substitute for authentication or host filtering. If a browser application is intentionally a client, add the narrowest policy that works and apply it to `MapMcp`:

```csharp
var allowedOrigins = builder.Configuration.GetSection("Mcp:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("McpBrowserClient", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .WithMethods("POST", "GET", "DELETE")
            .WithHeaders("Content-Type", "Authorization", "MCP-Protocol-Version", "Mcp-Session-Id")
            .WithExposedHeaders("Mcp-Session-Id");
    });
});

var app = builder.Build();

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapMcp("/mcp").RequireAuthorization("McpClient").RequireCors("McpBrowserClient");
```

Allow `Mcp-Session-Id` and `Last-Event-ID` only when you use stateful sessions or resumability. A stateless browser client normally needs only `Content-Type`, `Authorization`, and `MCP-Protocol-Version`. Call `UseCors` before authentication and authorization.

### Health, timeouts, and rate limits

Add a separate health endpoint for container probes and keep it out of the MCP route:

```csharp
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
```

Apply ASP.NET Core request timeouts and rate limiting to `/mcp` when the server is public. Use a limit that matches your plan or caller identity; a per-tenant partition works the same way as the [rate limiting page](/csharp/aspnet-core/web-apis/rate-limiting). Long-running tools should still respect the `CancellationToken` passed to the handler.

### Observability

The SDK emits `Activity` spans under the `Experimental.ModelContextProtocol` source and histograms under the `Experimental.ModelContextProtocol` meter. Tags include `mcp.method.name`, `mcp.protocol.version`, `mcp.session.id`, `jsonrpc.request.id`, and `gen_ai.tool.name`. Tool call spans are child spans of the HTTP request when ASP.NET Core instrumentation is enabled. Add OpenTelemetry with both sources:

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("Experimental.ModelContextProtocol")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation())
    .WithMetrics(metrics => metrics
        .AddMeter("Experimental.ModelContextProtocol")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation())
    .UseOtlpExporter();
```

The SDK also records `mcp.server.operation.duration` and `mcp.server.session.duration` (and client equivalents). In stateful mode you can tag the ASP.NET Core activity with the transport session id so traces and sessions line up:

```csharp
app.MapMcp("/mcp").AddEndpointFilter(async (context, next) =>
{
    if (context.HttpContext.Request.Headers["Mcp-Session-Id"] is { Count: > 0 } sessionId)
        Activity.Current?.AddTag("mcp.transport.session.id", sessionId.ToString());

    return await next(context);
});
```

The tag has to be added before `next` so the tool spans inherit it. The first `initialize` request has no session id yet.

### Filters and audit logging

Filters wrap MCP handlers, not HTTP middleware. Use a request filter to log every tool call with the authenticated user, or a message filter to inspect all raw JSON-RPC messages. Do not log raw argument values by default; they can contain tenant data. A simple call-tool filter looks like:

```csharp
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .WithToolsFromAssembly()
    .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
    {
        var logger = context.Services?.GetService<ILogger<Program>>();
        logger?.LogInformation("MCP tool call from {User}", context.User?.Identity?.Name ?? "anonymous");
        return await next(context, cancellationToken);
    }));
```

For authorization filters that hide and reject tools per user, see [MCP authentication](/csharp/mcp/authentication).

## Docker deployment

Publish a self-contained runtime image with the SDK's container support or a multi-stage Dockerfile. Keep secrets in environment variables or the platform's secret store, not in the image.

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore
RUN dotnet publish -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "BillingMcp.dll"]
```

Run it with `docker run --rm -p 3001:8080 -e ASPNETCORE_ENVIRONMENT=Production billing-mcp:latest`; clients connect to `http://localhost:3001/mcp`. Put a readiness probe on `/health`, not on `/mcp`, and configure forwarded headers behind ingress. The SDK's [Docker deployment guide](https://csharp.sdk.modelcontextprotocol.io/concepts/deployment/docker.html) covers the same pattern.

### Called by a hosted agent service

A hosted agent service is a remote client of the HTTP server, not a stdio process this host starts. It connects to the same `/mcp` endpoint with a token from an identity provider. Treat it as a separate caller:

- Register the service identity and accept only tokens whose issuer, audience, and scope match this MCP server.
- Apply authorization filters per tool so the service can call only the tools your product published to it.
- Bind the service to a tenant on the server from its claims; do not trust a tenant id supplied in tool arguments.
- Apply per-service rate limits and audit its tool calls like any other tenant request.

See [MCP authentication](/csharp/mcp/authentication) for the JWT and policy setup and [Hosted agent services as callers](/building-a-saas/06-api-development/overview#hosted-agent-services-as-callers) for the product boundary.

## Complete HTTP server sample

The sample below is the full server used throughout this section. It combines:

- Streamable HTTP at `/mcp` and legacy SSE at `/mcp/sse` and `/mcp/message` for older clients.
- A singleton product catalogue and a resource-subscription store.
- Tools with structured output, a tool error, a long-running tool with progress notifications, and a mutating tool that notifies resource subscribers.
- A direct resource, a resource template with argument completions, and a prompt with argument completions.
- A health endpoint at `/health`.

It is a file-based app, so `#:property PublishAot=false` keeps reflection-based tool schema generation available. A native AOT deployment can instead provide source-generated JSON metadata for the tool and resource types.

Save it as `mcp-server.cs` and run:

```bash
dotnet run mcp-server.cs
```

The server listens on `http://127.0.0.1:5190`. The [testing page](/csharp/mcp/testing) shows the MCP Inspector, CLI, and C# client commands that exercise it.

```csharp
#:property PublishAot=false
#:sdk Microsoft.NET.Sdk.Web
#:package ModelContextProtocol.AspNetCore@2.5.0

using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// PublishAot=false keeps reflection-based MCP schema generation working in a file-based app.
// A full-featured HTTP MCP server (Streamable HTTP + optional legacy SSE).
// Save as mcp-server.cs and run: dotnet run mcp-server.cs

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5190");
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddSingleton<IProductCatalog, InMemoryProductCatalog>();
builder.Services.AddSingleton<ResourceSubscriptions>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "BillingMcp",
            Version = "1.0.0"
        };
    })
    .WithHttpTransport(options =>
    {
        // Stateful sessions are required for legacy SSE and resource subscriptions.
        // New deployments should prefer Stateless unless they need these features.
        options.SessionMode = HttpServerSessionMode.Stateful;
#pragma warning disable MCP9004 // EnableLegacySse is obsolete by design; opt in only for legacy clients.
        options.EnableLegacySse = true;
#pragma warning restore MCP9004
    })
    .WithTools<ProductTools>()
    .WithResources<BillingResources>()
    .WithPrompts<BillingPrompts>()
    .WithSubscribeToResourcesHandler(async (context, cancellationToken) =>
    {
        if (context.Params.Uri is { Length: > 0 } uri)
            context.Services!.GetRequiredService<ResourceSubscriptions>().Subscribe(context.Server, uri);
        return new EmptyResult();
    })
    .WithUnsubscribeFromResourcesHandler(async (context, cancellationToken) =>
    {
        if (context.Params.Uri is { Length: > 0 } uri)
            context.Services!.GetRequiredService<ResourceSubscriptions>().Unsubscribe(context.Server, uri);
        return new EmptyResult();
    });

var app = builder.Build();
app.MapMcp("/mcp");
app.MapGet("/health", () => Results.Ok(new { status = "ok", server = "BillingMcp" }));
app.Run();

public sealed record Product(string Sku, string Name, decimal Price, int Stock);

public interface IProductCatalog
{
    IReadOnlyList<Product> Search(string? query, int limit);
    Product? Get(string sku);
    Product Restock(string sku, int quantity);
}

public sealed class InMemoryProductCatalog : IProductCatalog
{
    private readonly Lock _gate = new();
    private readonly List<Product> _products =
    [
        new("KBD-001", "Wireless Mechanical Keyboard", 89.99m, 142),
        new("MSE-002", "Ergonomic Optical Mouse", 44.99m, 234),
        new("HUB-003", "7-Port USB-C Hub", 34.99m, 89),
        new("DSK-004", "Anti-Fatigue Standing Mat", 49.99m, 67)
    ];

    public IReadOnlyList<Product> Search(string? query, int limit)
    {
        lock (_gate)
        {
            IEnumerable<Product> matches = _products;
            if (!string.IsNullOrWhiteSpace(query))
            {
                matches = matches.Where(p =>
                    p.Sku.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            return matches.Take(Math.Clamp(limit, 1, 20)).ToArray();
        }
    }

    public Product? Get(string sku)
    {
        lock (_gate)
            return _products.FirstOrDefault(p => p.Sku.Equals(sku, StringComparison.OrdinalIgnoreCase));
    }

    public Product Restock(string sku, int quantity)
    {
        if (quantity <= 0)
            throw new McpException("Quantity must be greater than zero.");

        lock (_gate)
        {
            var index = _products.FindIndex(p => p.Sku.Equals(sku, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new McpException($"Product '{sku}' was not found.");

            var updated = _products[index] with { Stock = _products[index].Stock + quantity };
            _products[index] = updated;
            return updated;
        }
    }
}

public sealed class ResourceSubscriptions
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, McpServer>> _subscriptions = new();

    public void Subscribe(McpServer server, string uri)
    {
        var session = _subscriptions.GetOrAdd(server.SessionId ?? "default", _ => new());
        session[uri] = server;
    }

    public void Unsubscribe(McpServer server, string uri)
    {
        if (_subscriptions.TryGetValue(server.SessionId ?? "default", out var session))
            session.TryRemove(uri, out _);
    }

    public IReadOnlyList<McpServer> Subscribers(string uri) =>
        _subscriptions.Values
            .Where(session => session.ContainsKey(uri))
            .Select(session => session[uri])
            .Distinct()
            .ToArray();
}

[McpServerToolType]
public sealed class ProductTools(IProductCatalog catalog, ResourceSubscriptions subscriptions)
{
    [McpServerTool(Name = "search_products", UseStructuredContent = true)]
    [Description("Search the product catalogue by SKU or name. Returns up to limit matching products. Use get_product to fetch one product by exact SKU.")]
    public Product[] SearchProducts(
        [Description("Keyword matched against SKU and name. Use an empty string to list products.")] string query = "",
        [Description("Maximum number of products to return, from 1 to 20.")] int limit = 5) =>
        [.. catalog.Search(query, limit)];

    [McpServerTool(Name = "get_product", UseStructuredContent = true)]
    [Description("Return one product by its exact SKU code.")]
    public Product GetProduct(
        [Description("Exact SKU code, for example KBD-001.")] string sku) =>
        catalog.Get(sku) ?? throw new McpException($"Product '{sku}' was not found. Use search_products to find a valid SKU.");

    [McpServerTool(Name = "restock_product")]
    [Description("Add stock to a product and notify clients subscribed to its resource.")]
    public async Task<string> RestockProduct(
        [Description("Exact SKU code, for example KBD-001.")] string sku,
        [Description("Number of units to add to stock.")] int quantity,
        CancellationToken cancellationToken = default)
    {
        var updated = catalog.Restock(sku, quantity);
        var uri = $"billing://products/{updated.Sku}";

        foreach (var subscriber in subscriptions.Subscribers(uri))
        {
            await subscriber.SendNotificationAsync(
                NotificationMethods.ResourceUpdatedNotification,
                new ResourceUpdatedNotificationParams { Uri = uri },
                cancellationToken: cancellationToken);
        }

        return $"Restocked {updated.Sku} to {updated.Stock} units.";
    }

    [McpServerTool(Name = "run_inventory_sync")]
    [Description("Simulate a long-running inventory sync and report progress to the client.")]
    public static async Task<string> RunInventorySync(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("Number of steps to run.")] int steps = 3,
        CancellationToken cancellationToken = default)
    {
        steps = Math.Clamp(steps, 1, 10);
        var progressToken = context.Params?.ProgressToken;

        for (var i = 1; i <= steps; i++)
        {
            await Task.Delay(150, cancellationToken);
            if (progressToken is not null)
            {
                await server.SendNotificationAsync(
                    "notifications/progress",
                    new ProgressNotificationParams
                    {
                        ProgressToken = progressToken.Value,
                        Progress = new ProgressNotificationValue
                        {
                            Progress = i,
                            Total = steps,
                            Message = $"Synced step {i} of {steps}."
                        }
                    },
                    cancellationToken: cancellationToken);
            }
        }

        return $"Inventory sync completed in {steps} steps.";
    }
}

[McpServerResourceType]
public sealed class BillingResources(IProductCatalog catalog)
{
    [McpServerResource(
        UriTemplate = "billing://catalog/guidelines",
        Name = "Catalog guidelines",
        MimeType = "text/plain")]
    [Description("The billing catalogue usage guidelines.")]
    public string GetGuidelines() =>
        "SKUs are case-insensitive. Search before fetching by SKU. Restocking is additive and audited.";

    [McpServerResource(
        UriTemplate = "billing://products/{sku}",
        Name = "Product resource",
        MimeType = "application/json")]
    [Description("A product by SKU. Clients can subscribe to receive notifications when stock changes.")]
    public TextResourceContents GetProductResource(
        [AllowedValues("KBD-001", "MSE-002", "HUB-003", "DSK-004")] string sku)
    {
        var product = catalog.Get(sku) ?? throw new McpException($"Product '{sku}' was not found.");
        return new TextResourceContents
        {
            Uri = $"billing://products/{product.Sku}",
            MimeType = "application/json",
            Text = System.Text.Json.JsonSerializer.Serialize(product, McpJsonUtilities.DefaultOptions)
        };
    }
}

[McpServerPromptType]
public sealed class BillingPrompts
{
    [McpServerPrompt(Name = "draft_customer_reply")]
    [Description("Draft a reply about a billing or catalogue issue.")]
    public static ChatMessage DraftCustomerReply(
        [Description("Tone of the reply.")]
        [AllowedValues("friendly", "formal", "concise")] string tone,
        [Description("The customer's issue.")] string issue) =>
        new(ChatRole.User, $"Draft a {tone} customer support reply for this issue:\n\n{issue}");
}
```

## Related

- [MCP overview](/csharp/mcp/overview)
- [Tools, resources, and prompts](/csharp/mcp/tools-resources-and-prompts)
- [MCP authentication](/csharp/mcp/authentication)
- [Testing an MCP server](/csharp/mcp/testing)
- [Generic host](/csharp/platform/generic-host)
- [Building a SaaS: API Development](/building-a-saas/06-api-development/overview) - A tenant MCP endpoint called by a hosted agent service

---

**Next:** [MCP Authentication](/csharp/mcp/authentication)
