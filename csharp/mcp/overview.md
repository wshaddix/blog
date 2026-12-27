---
title: MCP Servers
order: 60
---

# MCP Servers

A Model Context Protocol (MCP) server exposes tools, resources, and prompts to an AI client. In C# it is a hosted process: a local stdio server launched by the client, or a remote HTTP server built on ASP.NET Core.

## How MCP fits together

An MCP client (an IDE assistant, an agent, or your own code) connects to an MCP server and exchanges JSON-RPC 2.0 messages. After the connection is established, the client can discover capabilities and call them:

- **Tools** do something: query a database, call an API, calculate a value, change a record.
- **Resources** are data the client can read by URI: a configuration document, a file, or a product record.
- **Prompts** are reusable message templates with arguments.

The server declares its capabilities during initialization. Tools are listed with `tools/list`, called with `tools/call`, resources with `resources/list` and `resources/read`, and prompts with `prompts/list` and `prompts/get`. Call results and protocol notifications stream back over the same connection.

The official C# SDK is maintained in collaboration with Microsoft at [modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk). It handles JSON-RPC, tool schema generation from C# methods, dependency injection, transports, authorization hooks, cancellation, progress, resources, prompts, and both client and server APIs.

## Packages

| Package | Version in these samples | Use it when |
| --- | --- | --- |
| ModelContextProtocol.Core | 2.5.0 | You only need the client or low-level server APIs with the fewest dependencies |
| ModelContextProtocol | 2.5.0 | You are building a stdio server (or a client) with hosting, DI, and attribute discovery |
| ModelContextProtocol.AspNetCore | 2.5.0 | You are hosting a remote HTTP MCP server in ASP.NET Core |
| ModelContextProtocol.Extensions.Tasks | 2.5.0 | Optional: long-running tool invocations as background tasks (`tasks/*`, protocol `2026-07-28`) |
| ModelContextProtocol.Extensions.Apps | 2.5.0 | Optional, experimental: interactive UI resources for MCP App hosts |
| ModelContextProtocol.Extensions.Skills | 2.5.0 | Optional: serve Agent Skills as MCP primitives |
| Microsoft.Extensions.Hosting | 11.0.1 | Generic host for a stdio server |
| Microsoft.AspNetCore.Authentication.JwtBearer | 11.0.1 | JWT bearer authentication for a remote HTTP server |
| System.IdentityModel.Tokens.Jwt | 8.26.0 | Signing test tokens in the authentication sample; also lifts the older transitive identity model dependency |

The `ModelContextProtocol.AspNetCore` package references `ModelContextProtocol`, which references `ModelContextProtocol.Core`, so an ASP.NET Core server only needs `ModelContextProtocol.AspNetCore`.

`dotnet new mcpserver` creates a stdio server project that is packaged as a `.NET tool` with `PackageType` set to `McpServer`. It is a good starting point for a local server that a client launches with `dnx` or `dotnet tool`. This section builds the same primitives by hand so the registration and transport choices stay visible.

## Transports

| Transport | Process model | Sessions | Best for |
| --- | --- | --- | --- |
| stdio | Client launches a child process | Implicit, one per process | Local tools, IDE integrations, CLI packaging |
| Streamable HTTP (stateless) | Remote HTTP on ASP.NET Core | None; each request stands alone | Production remote servers, serverless, horizontal scaling |
| Streamable HTTP (stateful) | Remote HTTP on ASP.NET Core | `Mcp-Session-Id` tracked in memory | Resource subscriptions, unsolicited notifications, per-client state, server-to-client requests |
| Legacy SSE | Remote HTTP | Required, session id in query string | Legacy clients only; disabled by default and obsolete |

Streamable HTTP is the recommended remote transport. It uses HTTP `POST` requests and keeps each response open as a Server-Sent Events stream when the server needs to send intermediate messages or progress. In stateless mode it also works behind a load balancer with no sticky sessions. Stateful mode keeps a session in memory and requires session affinity.

Legacy SSE (`/sse` and `/message`) is opt-in in SDK 2.x and marked obsolete because its `POST` endpoint returns `202 Accepted` before the handler runs, so it has no natural backpressure. Prefer Streamable HTTP for new clients. The [hosting page](/csharp/mcp/hosting#server-sent-events-and-legacy-sse) shows how to enable legacy SSE while migrating older clients.

## Minimal servers

A stateless Streamable HTTP server on ASP.NET Core takes one package and one `MapMcp` call:

```csharp
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using System.ComponentModel;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<EchoTools>();

var app = builder.Build();

app.MapMcp("/mcp");
app.Run("http://localhost:3001");

[McpServerToolType]
public static class EchoTools
{
    [McpServerTool(Name = "echo"), Description("Echoes the supplied message.")]
    public static string Echo([Description("The message to echo.")] string message) => $"Echo: {message}";
}
```

A stdio server uses the generic host instead. Send all logging to stderr because stdout is the JSON-RPC transport:

```csharp
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using System.ComponentModel;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<EchoTools>();

await builder.Build().RunAsync();
```

## What production quality means

A server that works on your machine is not yet ready for a shared environment. Before exposing tools to other people or agents:

1. **Write descriptions for the model, not for a compiler.** Say what the tool returns, when to call it instead of a sibling tool, and what its limits are. Put `[Description]` on the method and on every parameter.
2. **Validate inputs and bound outputs.** Treat tool arguments as untrusted request data. Cap list sizes, reject unknown values, and never return an unbounded table or document to the model context.
3. **Use the right error type.** Throw `McpException` for an expected tool failure the model can recover from; throw `McpProtocolException` only for protocol-level invalid requests. Let cancellation flow through the `CancellationToken`.
4. **Protect remote endpoints.** Add authentication and authorization to `MapMcp()`, pass `ClaimsPrincipal` into tools instead of trusting tenant ids in arguments, and scope every query to the authenticated tenant.
5. **Choose stateless or stateful deliberately.** Set `SessionMode` explicitly. Stay stateless unless you need subscriptions, unsolicited notifications, or per-client state.
6. **Configure hostnames and CORS.** Keep `AllowedHosts` to known names. Enable browser CORS only when a browser client needs it, with an explicit origin allowlist.
7. **Make it observable.** The SDK emits activities under the `Experimental.ModelContextProtocol` source and metrics under the same meter. Add a health endpoint, structured logs, and OpenTelemetry export.
8. **Test at three levels.** MCP Inspector for interactive exploration, a C# `McpClient` test for the tool contract, and in-memory or `WebApplicationFactory` tests in CI.
9. **Deploy with secrets outside the image.** Use configuration or a secret store for tokens and connection strings, a container health check, and forwarded headers when behind a proxy.

## In this section

- [Tools, resources, and prompts](/csharp/mcp/tools-resources-and-prompts) - Attributes, schemas, structured content, errors, progress, resources, and prompts.
- [Hosting an MCP server](/csharp/mcp/hosting) - stdio, Streamable HTTP, legacy SSE, middleware, OpenTelemetry, Docker, and the full HTTP server sample.
- [MCP authentication](/csharp/mcp/authentication) - JWT bearer, protected resource metadata, tenant-bound authorization filters, and the protected server sample.
- [Testing an MCP server](/csharp/mcp/testing) - MCP Inspector web and CLI, VS Code, C# client checks, in-memory tests, and integration tests.
- [Clients and agents](/csharp/mcp/clients-and-agents) - The client side of the same protocol, `IChatClient`, and the tool loop.

## Related

- [Tools, resources, and prompts](/csharp/mcp/tools-resources-and-prompts)
- [Hosting an MCP server](/csharp/mcp/hosting)
- [Testing an MCP server](/csharp/mcp/testing)
- [Using MCP from an assistant](/ai-assisted-development/using-mcp)
- [MCP specification](https://modelcontextprotocol.io/specification/)
- [MCP C# SDK documentation](https://csharp.sdk.modelcontextprotocol.io/)

---

**Next:** [MCP Clients and Agents](/csharp/mcp/clients-and-agents)
