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
