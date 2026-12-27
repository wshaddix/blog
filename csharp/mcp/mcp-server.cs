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
