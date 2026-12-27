---
title: Tools, Resources, and Prompts
order: 30
---

# Tools, Resources, and Prompts

MCP exposes three kinds of capability. Tools do something. Resources are data the client can read by URI. Prompts are reusable message templates. In the C# SDK, attributes describe each one; the server discovers them from an assembly or from explicit registrations.

## Tools

A tool method lives in a class marked `[McpServerToolType]` and is marked `[McpServerTool]`. The method name is the tool name unless `Name` is set. The SDK builds a JSON Schema 2020-12 input schema from the method parameters and their `[Description]` attributes.

```csharp
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

[McpServerToolType]
public sealed class ProductTools(IProductCatalog catalog)
{
    [McpServerTool(Name = "get_product", UseStructuredContent = true)]
    [Description("Return one product by its exact SKU code.")]
    public Product GetProduct(
        [Description("Exact SKU code, for example KBD-001.")] string sku) =>
        catalog.Get(sku)
        ?? throw new McpException($"Product '{sku}' was not found. Use search_products to find a valid SKU.");
}
```

`WithTools<ProductTools>()` or `WithToolsFromAssembly()` registers the type. The SDK resolves the class from dependency injection, so constructor injection of a repository, `DbContext`, `HttpClientFactory`, or logger works like any other service. Register the service in DI as usual.

### Special parameters

A tool method can take normal arguments from the model plus parameters the SDK supplies automatically. They do not appear in the generated input schema:

| Parameter | Supplied value |
| --- | --- |
| `CancellationToken` | Cancelled when the client cancels the request or its connection closes |
| `McpServer` | The server handling this request; use it for progress, sampling, logging, or notifications |
| `RequestContext<CallToolRequestParams>` | The current request, including progress token and retry data |
| `ClaimsPrincipal` | The authenticated caller from ASP.NET Core authentication |
| `IProgress<ProgressNotificationValue>` | Progress sink for this request |
| Any DI-registered service | Resolved from the request's service scope |

Pass `CancellationToken` through to async work. It is wired to MCP cancellation notifications; an abandoned client connection should cancel the query or HTTP call instead of leaving it running.

### Content types and structured content

Returning a `string` automatically wraps it in a `TextContentBlock`. A tool can return richer blocks: `ImageContentBlock`, `AudioContentBlock`, `EmbeddedResourceBlock`, or a sequence of `ContentBlock` values. Use `UseStructuredContent = true` when the client benefits from a typed JSON result. The SDK advertises an output schema and puts the serialized value in `CallToolResult.StructuredContent` in addition to the text content.

```csharp
[McpServerTool(Name = "search_products", UseStructuredContent = true)]
[Description("Search the catalogue by SKU or name. Returns at most limit products.")]
public Product[] SearchProducts(
    [Description("Keyword matched against SKU and name.")] string query = "",
    [Description("Maximum results, from 1 to 20.")] int limit = 5) =>
    [.. catalog.Search(query, Math.Clamp(limit, 1, 20))];
```

Structured content is useful when a client or UI renders the result directly. A text result is still easier for a small model to reason over. Many tools return human-readable text and set `UseStructuredContent` only when the output has a stable schema. Cap list sizes in the tool description and the implementation.

### Progress for long-running tools

A tool that runs longer than a moment can report progress when the client supplies a progress token. Inject `McpServer` and `RequestContext<CallToolRequestParams>` and send `notifications/progress` with `ProgressNotificationParams`:

```csharp
[McpServerTool(Name = "run_inventory_sync")]
[Description("Run an inventory sync and report progress.")]
public static async Task<string> RunInventorySync(
    McpServer server,
    RequestContext<CallToolRequestParams> context,
    [Description("Number of work steps.")] int steps = 3,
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
```

Progress notifications are sent on the request's response stream, so they work in both stateless and stateful Streamable HTTP. A client receives them through a `Progress<ProgressNotificationValue>` passed to `CallToolAsync` or a notification handler. They are not guaranteed; the server should still complete the tool if the client does not request progress.

### Errors

Tool errors are different from protocol errors. When a tool throws an ordinary exception, the SDK catches it and returns a `CallToolResult` with `IsError = true`; the model can read the error text and try a different call. The SDK includes the message only for `McpException`; other exception types become a generic message to avoid leaking internals.

```csharp
if (quantity <= 0)
    throw new McpException("Quantity must be greater than zero.");
```

Use `McpProtocolException` for a malformed request or an unknown method that should surface as a JSON-RPC error instead. Throw `OperationCanceledException` only through a cancelled token.

### Metadata and headers

`[McpMeta("category", "catalog")]` attaches custom metadata that clients and hosts can inspect without changing the tool schema. `[McpHeader("Region")]` mirrors a primitive argument as an `Mcp-Param-Region` HTTP header on Streamable HTTP so a proxy can route by it; the server still validates the body and header match. `[McpServerTool(IconSource = "...")]` adds an icon URL for hosts that display one.

### Dynamic tool lists

`.WithToolsFromAssembly()` and explicit `.WithTools<T>()` are enough for a fixed catalog. Tools can also be added programmatically with `McpServerTool.Create(...)`; the [SDK tools documentation](https://csharp.sdk.modelcontextprotocol.io/concepts/tools/tools.html) covers factories and custom handlers. When the set changes at runtime, call `WithTools<T>()` or a custom handler and notify clients with `NotificationMethods.ToolListChangedNotification`. Unsolicited notifications require stateful HTTP or stdio.

## Resources

Resources are read-only data identified by a URI. A direct resource has a fixed URI and appears in `resources/list`. A template resource has a URI template with parameters and appears in `resources/templates/list`.

```csharp
using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[McpServerResourceType]
public sealed class BillingResources(IProductCatalog catalog)
{
    [McpServerResource(
        UriTemplate = "billing://catalog/guidelines",
        Name = "Catalog guidelines",
        MimeType = "text/plain")]
    [Description("The billing catalogue usage guidelines.")]
    public string GetGuidelines() =>
        "SKUs are case-insensitive. Search before fetching by SKU.";

    [McpServerResource(
        UriTemplate = "billing://products/{sku}",
        Name = "Product resource",
        MimeType = "application/json")]
    [Description("A product by SKU. Clients can subscribe to stock changes.")]
    public TextResourceContents GetProductResource(
        [AllowedValues("KBD-001", "MSE-002", "HUB-003")] string sku)
    {
        var product = catalog.Get(sku) ?? throw new McpException($"Product '{sku}' was not found.");
        return new TextResourceContents
        {
            Uri = $"billing://products/{product.Sku}",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(product, McpJsonUtilities.DefaultOptions)
        };
    }
}
```

A template method can also return `BlobResourceContents` for binary data, or a `string` for a text resource. `[AllowedValues(...)]` on a template parameter makes its suggestions available through `completion/complete` without a custom completion handler.

Register resources with `.WithResources<BillingResources>()` or `.WithResourcesFromAssembly()`.

### Resource subscriptions

Clients can subscribe to a resource URI and receive a notification when its content changes. Subscriptions are an unsolicited server-to-client message, so they require stateful Streamable HTTP or stdio; stateless servers cannot deliver them. Register subscription handlers that track the session and the URI, send `NotificationMethods.ResourceUpdatedNotification` when the content changes, and remove the subscription on unsubscribe and session end.

```csharp
.WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateful)
.WithResources<BillingResources>()
.WithSubscribeToResourcesHandler((context, cancellationToken) =>
{
    // Track context.Server.SessionId and context.Params.Uri in your subscription store.
    return ValueTask.FromResult(new EmptyResult());
})
.WithUnsubscribeFromResourcesHandler((context, cancellationToken) =>
{
    // Remove context.Params.Uri for this session.
    return ValueTask.FromResult(new EmptyResult());
});
```

The full server sample on the [hosting page](/csharp/mcp/hosting#complete-http-server-sample) implements this with an in-memory subscription store and sends an update from the `restock_product` tool.

## Prompts

Prompts are message templates with named arguments. A prompt class is marked `[McpServerPromptType]` and its method `[McpServerPrompt]`. Return a `ChatMessage`, a sequence of `ChatMessage`, or protocol `PromptMessage` values when you need embedded resources.

```csharp
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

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

Register prompts with `.WithPrompts<BillingPrompts>()` or `.WithPromptsFromAssembly()`. The prompt's arguments are documented in the prompt definition. `[AllowedValues]` (or a custom `WithCompleteHandler`) supplies completion suggestions for hosts that support argument completion.

Prompts do not grant permissions. A prompt can instruct the model, but any tool the model chooses to call is still authorized and validated by the server.

## Registering the primitives

```csharp
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "BillingMcp", Version = "1.0.0" };
    })
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateful)
    .WithTools<ProductTools>()
    .WithResources<BillingResources>()
    .WithPrompts<BillingPrompts>();
```

`WithToolsFromAssembly()`, `WithResourcesFromAssembly()`, and `WithPromptsFromAssembly()` scan the current assembly for the corresponding attributes. Explicit registration keeps large solutions from loading unrelated tools. Both forms declare the corresponding server capability automatically.

## Testing your primitives

Use the [testing page](/csharp/mcp/testing) for MCP Inspector commands and a C# client that lists, calls, reads, gets, completes, subscribes, and checks errors. For a quick check against the full sample:

```bash
npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5190/mcp --method tools/list
```

## Related

- [MCP overview](/csharp/mcp/overview)
- [Hosting an MCP server](/csharp/mcp/hosting)
- [MCP authentication](/csharp/mcp/authentication)
- [Testing an MCP server](/csharp/mcp/testing)
- [Attributes](/csharp/advanced-features/attributes)
- [MCP C# SDK tools documentation](https://csharp.sdk.modelcontextprotocol.io/concepts/tools/tools.html)

---

**Next:** [Hosting an MCP Server](/csharp/mcp/hosting)
