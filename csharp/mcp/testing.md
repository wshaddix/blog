---
title: Testing an MCP Server
order: 5
---

# Testing an MCP Server

MCP is easy to test before you connect a real model. Use the official MCP Inspector for interactive exploration, its CLI for a quick scripted check, and a C# client for assertions you can run in CI.

## MCP Inspector

[MCP Inspector](https://github.com/modelcontextprotocol/inspector) is the official free tool for testing MCP servers. It runs from Node.js with `npx`, needs no installation, and supports stdio, Streamable HTTP, and legacy SSE. Version 2.21 has a web UI, a terminal UI, and a CLI.

Start the sample server from the [hosting page](/csharp/mcp/hosting#complete-http-server-sample):

```bash
dotnet run mcp-server.cs
```

In another terminal, launch the web UI for the Streamable HTTP endpoint:

```bash
npx @modelcontextprotocol/inspector --web \
  --transport http \
  --server-url http://127.0.0.1:5190/mcp
```

The UI opens at `http://127.0.0.1:6274` (set `CLIENT_PORT` to change it). Click **Connect** or use the pre-filled server details, then open the **Tools**, **Resources**, and **Prompts** tabs. You can call `get_product` with `KBD-001`, read `billing://products/KBD-001`, run `draft_customer_reply`, and watch `run_inventory_sync` report progress.

To test the legacy SSE transport, point the same UI at its endpoint:

```bash
npx @modelcontextprotocol/inspector --web \
  --transport sse \
  --server-url http://127.0.0.1:5190/mcp/sse
```

For an authenticated server, pass a header from the command line:

```bash
npx @modelcontextprotocol/inspector --web \
  --transport http \
  --server-url http://127.0.0.1:5191/mcp \
  --header "Authorization: Bearer $TOKEN"
```

You can also paste the header in the UI's **Authentication / Headers** section. Use the [authentication page](/csharp/mcp/authentication) to get a local development token.

## Inspector CLI

`--cli` prints JSON and is convenient for quick checks, scripts, and CI smoke tests. These commands were run against the sample server.

List tools:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method tools/list
```

List resources, resource templates, and prompts:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method resources/list

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method resources/templates/list

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method prompts/list
```

Call a tool and read a resource by URI:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp \
  --method tools/call --tool-name get_product --tool-arg sku=KBD-001

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp \
  --method resources/read --uri billing://products/KBD-001

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp \
  --method prompts/get --prompt-name draft_customer_reply \
  --prompt-args tone=friendly issue="Damaged keyboard"
```

`get_product` returns both text content and `structuredContent`:

```json
{
  "content": [
    { "type": "text", "text": "{\"sku\":\"KBD-001\",\"name\":\"Wireless Mechanical Keyboard\",\"price\":89.99,\"stock\":142}" }
  ],
  "structuredContent": {
    "sku": "KBD-001",
    "name": "Wireless Mechanical Keyboard",
    "price": 89.99,
    "stock": 142
  }
}
```

A tool error is a successful JSON-RPC response with `isError: true`:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp \
  --method tools/call --tool-name get_product --tool-arg sku=BAD-999
```

The body contains `"isError": true` and the `McpException` message. The CLI exits non-zero when a tool returns an error, which is useful in a smoke check.

Check the legacy SSE endpoint:

```bash
npx @modelcontextprotocol/inspector --cli --transport sse \
  --server-url http://127.0.0.1:5190/mcp/sse --method tools/list
```

Check the tool schemas for portability problems with `--strict`:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method tools/list --strict
```

## Testing a protected server

Start `mcp-auth-server.cs` from the [authentication page](/csharp/mcp/authentication), then get a development token:

```bash
TOKEN=$(curl -s -X POST http://127.0.0.1:5191/auth/dev-token \
  -H 'Content-Type: application/json' -d '{"username":"ada"}' \
  | python3 -c "import sys,json; print(json.load(sys.stdin)['token'])")
```

Call a tool and list the tools with the token:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5191/mcp \
  --header "Authorization: Bearer $TOKEN" \
  --method tools/call --tool-name whoami

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5191/mcp \
  --header "Authorization: Bearer $TOKEN" --method tools/list
```

Ada sees `whoami`, `search_products`, and `restock_product` because she has the `admin` role. Bob sees only `whoami` and `search_products`; calling `restock_product` directly returns a tool-not-found / forbidden error. Without the `Authorization` header, the endpoint returns `401 Unauthorized`. The metadata endpoint is public:

```bash
curl -s http://127.0.0.1:5191/.well-known/oauth-protected-resource
```

## Testing from C#

An `McpClient` test checks the same contract as Inspector without a browser. It can assert request shapes, structured content, error flags, progress notifications, completion values, and resource subscriptions. Start `mcp-server.cs`, then run this self-checking client:

```csharp
#:sdk Microsoft.NET.Sdk
#:property PublishAot=false
#:package ModelContextProtocol@2.5.0

using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// PublishAot=false keeps reflection-based MCP schema generation working in a file-based app.
// A self-checking MCP client for the sample server at http://127.0.0.1:5190/mcp.
// Save as mcp-client.cs and run after starting mcp-server.cs: dotnet run mcp-client.cs

var transport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("http://127.0.0.1:5190/mcp"),
    TransportMode = HttpTransportMode.StreamableHttp
});

await using var client = await McpClient.CreateAsync(transport);

var tools = await client.ListToolsAsync();
if (!tools.Any(t => t.Name == "search_products") || !tools.Any(t => t.Name == "get_product"))
    throw new InvalidOperationException("Expected product tools were not listed.");

var found = await client.CallToolAsync("get_product", new Dictionary<string, object?> { ["sku"] = "KBD-001" });
if (found.IsError == true || found.StructuredContent is not { ValueKind: JsonValueKind.Object } structured ||
    structured.GetProperty("sku").GetString() != "KBD-001")
    throw new InvalidOperationException("get_product did not return structured product content.");

var missing = await client.CallToolAsync("get_product", new Dictionary<string, object?> { ["sku"] = "BAD-999" });
if (missing.IsError != true)
    throw new InvalidOperationException("A missing SKU should return a tool error.");

var progressValues = new List<ProgressNotificationValue>();
var sync = await client.CallToolAsync(
    "run_inventory_sync",
    new Dictionary<string, object?> { ["steps"] = 2 },
    progress: new SynchronousProgress(progressValues.Add));
if (progressValues.Count == 0 || sync.IsError == true)
    throw new InvalidOperationException("The long-running tool did not report progress.");

var guidelines = await client.ReadResourceAsync("billing://catalog/guidelines");
if (!guidelines.Contents.OfType<TextResourceContents>().Any(t => t.Text.Contains("SKUs are case-insensitive")))
    throw new InvalidOperationException("The direct resource did not return its text.");

var templates = await client.ListResourceTemplatesAsync();
if (!templates.Any(t => t.UriTemplate == "billing://products/{sku}"))
    throw new InvalidOperationException("The product resource template was not listed.");

var productResource = await client.ReadResourceAsync("billing://products/KBD-001");
if (!productResource.Contents.OfType<TextResourceContents>().Any(t => t.Text.Contains("KBD-001")))
    throw new InvalidOperationException("The template resource did not return the product.");

var prompts = await client.ListPromptsAsync();
if (!prompts.Any(p => p.Name == "draft_customer_reply"))
    throw new InvalidOperationException("The prompt was not listed.");

var prompt = await client.GetPromptAsync(
    "draft_customer_reply",
    new Dictionary<string, object?> { ["tone"] = "friendly", ["issue"] = "Damaged keyboard" });
if (!prompt.Messages.Any(m => m.Content is TextContentBlock { Text: var text } && text.Contains("Damaged keyboard")))
    throw new InvalidOperationException("The prompt did not include the issue.");

var promptCompletions = await client.CompleteAsync(
    new PromptReference { Name = "draft_customer_reply" },
    argumentName: "tone",
    argumentValue: "fr");
if (!promptCompletions.Completion.Values.Contains("friendly"))
    throw new InvalidOperationException("Prompt argument completions did not include friendly.");

var resourceCompletions = await client.CompleteAsync(
    new ResourceTemplateReference { Uri = "billing://products/{sku}" },
    argumentName: "sku",
    argumentValue: "KBD");
if (!resourceCompletions.Completion.Values.Contains("KBD-001"))
    throw new InvalidOperationException("Resource template completions did not include KBD-001.");

var resourceUri = "billing://products/KBD-001";
var notification = new TaskCompletionSource<ResourceUpdatedNotificationParams>(TaskCreationOptions.RunContinuationsAsynchronously);
await using var subscription = await client.SubscribeToResourceAsync(
    resourceUri,
    (update, cancellationToken) =>
    {
        notification.TrySetResult(update);
        return default;
    });

var restock = await client.CallToolAsync(
    "restock_product",
    new Dictionary<string, object?> { ["sku"] = "KBD-001", ["quantity"] = 3 });
if (restock.IsError == true)
    throw new InvalidOperationException("restock_product failed.");

var update = await notification.Task.WaitAsync(TimeSpan.FromSeconds(5));
if (update.Uri != resourceUri)
    throw new InvalidOperationException("The resource update notification had the wrong URI.");

var sseTransport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("http://127.0.0.1:5190/mcp/sse"),
    TransportMode = HttpTransportMode.Sse
});
await using var sseClient = await McpClient.CreateAsync(sseTransport);
var sseTools = await sseClient.ListToolsAsync();
if (!sseTools.Any(t => t.Name == "get_product"))
    throw new InvalidOperationException("Legacy SSE did not expose the tools.");

Console.WriteLine($"mcp client sample passed with {tools.Count} tools, {templates.Count} template(s), and {progressValues.Count} progress update(s)");

sealed class SynchronousProgress(Action<ProgressNotificationValue> report) : IProgress<ProgressNotificationValue>
{
    public void Report(ProgressNotificationValue value) => report(value);
}
```

```text
mcp client sample passed with 4 tools, 1 template(s), and 2 progress update(s)
```

The client verifies:

- `tools/list` returns the expected four tools
- `get_product` returns `structuredContent` and a missing SKU returns `IsError = true`
- `run_inventory_sync` sends progress through `IProgress<ProgressNotificationValue>`
- direct and template resources can be listed, read, and completed
- the prompt can be listed and retrieved with arguments
- subscribing to a resource receives the notification from `restock_product`
- the legacy SSE endpoint exposes the same tools

## Using a client such as VS Code or Copilot

VS Code, GitHub Copilot Agent mode, Cursor, and Claude Desktop can launch or connect to MCP servers. The configuration is small:

```json
{
  "servers": {
    "billing-mcp": {
      "type": "http",
      "url": "http://127.0.0.1:5190/mcp"
    }
  }
}
```

Save that as `.vscode/mcp.json` in the workspace for VS Code. For a local stdio server, use a command and arguments instead:

```json
{
  "servers": {
    "billing-mcp-stdio": {
      "type": "stdio",
      "command": "dotnet",
      "args": [ "run", "path/to/mcp-server.cs" ]
    }
  }
}
```

Use an absolute path or a `.csproj` path that exists on the machine where the client starts the process. For an authenticated HTTP server, provide an `Authorization` header with a token the client obtained from your identity provider; do not paste a long-lived secret into a committed `mcp.json`.

The exact JSON key names vary slightly by host version. If a host cannot connect, use MCP Inspector with the same transport and URL first; that separates a server problem from a host configuration problem.

## Automated tests in C\#

### In-memory transport

For unit tests, connect a server and client with `StreamServerTransport` and `StreamClientTransport` over `System.IO.Pipelines`. No port, HTTP listener, or subprocess is involved:

```csharp
using System.IO.Pipelines;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

Pipe clientToServer = new(), serverToClient = new();

await using var server = McpServer.Create(
    new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()),
    new McpServerOptions
    {
        ToolCollection = [McpServerTool.Create((string message) => $"Echo: {message}", new() { Name = "echo" })]
    });
_ = server.RunAsync();

await using var client = await McpClient.CreateAsync(
    new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()));

var result = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["message"] = "Hello" });
var text = result.Content.OfType<TextContentBlock>().Single().Text;
// Assert.That(text).IsEqualTo("Echo: Hello");
```

The in-memory transport is single-session, so server-to-client features such as sampling and elicitation can also be tested without a network.

### ASP.NET Core integration test

Boot the real ASP.NET Core app in process and give the MCP client the factory's `HttpClient`. In this repo's test projects use the TUnit `TestWebApplicationFactory<Program>` described on [ASP.NET Core tests](/csharp/testing/webapplicationfactory); the official SDK sample uses the same pattern with `WebApplicationFactory<Program>`:

```csharp
using ModelContextProtocol.Client;

using HttpClient httpClient = factory.CreateClient();

await using var transport = new HttpClientTransport(
    new HttpClientTransportOptions
    {
        Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
        TransportMode = HttpTransportMode.StreamableHttp,
    },
    httpClient);

await using var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);

var result = await client.CallToolAsync(
    "echo",
    new Dictionary<string, object?> { ["message"] = "Hello MCP" },
    cancellationToken: cancellationToken);

await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text)
    .IsEqualTo("Echo: Hello MCP");
```

Expose the top-level entry point with `public partial class Program;` in the server project so the factory can reference it. Pass the factory's `HttpClient` into `HttpClientTransport`; creating a new `HttpClient` would try to reach a real port instead of the in-memory test server.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Client hangs on initialize with stdio | Server logs are being written to stdout. Send logging to stderr. |
| `401 Unauthorized` on HTTP | Token missing, expired, wrong audience/issuer, or wrong scheme. Use the Inspector header field. |
| All tools absent for an authenticated user | Authorization filters removed them, or the token claims use different names. Check `MapInboundClaims` and claim types. |
| `404` on `/sse` | Legacy SSE is disabled by default in SDK 2.x. Enable it only for old clients, with stateful mode. |
| `404 Session not found` | Stateful session expired or the load balancer routed to another instance. Use stateless mode or session affinity. |
| Browser CORS error | Add a restrictive CORS policy to `MapMcp`; CORS is separate from host filtering and authentication. |
| Inspector will not start | Node.js is missing or too old for the installed Inspector version. Run `node --version` and use a current LTS release. |

## Related

- [MCP overview](/csharp/mcp/overview)
- [Hosting an MCP server](/csharp/mcp/hosting)
- [MCP authentication](/csharp/mcp/authentication)
- [Tools, resources, and prompts](/csharp/mcp/tools-resources-and-prompts)
- [ASP.NET Core tests](/csharp/testing/webapplicationfactory)
- [MCP Inspector](https://github.com/modelcontextprotocol/inspector)

---

**Next:** [MCP Servers](/csharp/mcp/overview)
