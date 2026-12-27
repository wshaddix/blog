#:sdk Microsoft.NET.Sdk.Web
#:package Microsoft.AspNetCore.OpenApi@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.OpenApi;

// OpenAPI 3.2 document generation with metadata and a security scheme for client generation.
// Save as openapi.cs and run: dotnet run openapi.cs
// The sample writes billing-api.openapi.json, which can be passed to a client generator.

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
builder.Services.AddSingleton<IProductStore, InMemoryProductStore>();
// Authorization metadata only, so the document shows the Bearer requirement.
// See minimal-apis.cs for the matching JWT validation setup.
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CanEditProducts", policy => policy.RequireAuthenticatedUser());
});

builder.Services.AddOpenApi(options =>
{
    // .NET 11 defaults to OpenAPI 3.2; set the version explicitly when the contract requires it.
    options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_2;

    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info = new OpenApiInfo
        {
            Title = "Billing API",
            Version = "1.0.0",
            Description = "Products and billing endpoints used by generated clients."
        };
        document.Servers = [new OpenApiServer { Url = "https://api.example.com", Description = "Production" }];

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Paste the JWT from POST /auth/login."
        };
        return Task.CompletedTask;
    });

    options.AddOperationTransformer((operation, context, cancellationToken) =>
    {
        var requiresAuth = context.Description.ActionDescriptor.EndpointMetadata.OfType<IAuthorizeData>().Any();
        if (requiresAuth)
        {
            operation.Security =
            [
                new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = []
                }
            ];
        }
        return Task.CompletedTask;
    });
});

var app = builder.Build();
app.MapOpenApi();

var products = app.MapGroup("/api/products")
    .WithTags("Products")
    .WithDescription("Read and change products.");

products.MapGet("", (IProductStore store, string? category, int page = 1, int pageSize = 20) =>
{
    var items = store.List(category)
        .Skip((Math.Max(page, 1) - 1) * pageSize)
        .Take(Math.Clamp(pageSize, 1, 100))
        .ToArray();
    return TypedResults.Ok(items);
})
.WithName("ListProducts")
.WithSummary("List products")
.WithDescription("Returns products, optionally filtered by category.")
.Produces<Product[]>(200)
.ProducesValidationProblem(400);

products.MapGet("/{id:int}", (int id, IProductStore store) =>
    store.Find(id) is { } product
        ? Results.Ok(product)
        : Results.Problem(statusCode: 404, title: "Product not found."))
.WithName("GetProduct")
.WithSummary("Get one product")
.WithDescription("Returns one product by id.")
.Produces<Product>(200)
.ProducesProblem(404);

products.MapPost("", (CreateProductRequest request, IProductStore store) =>
{
    var product = store.Add(request);
    return TypedResults.Created($"/api/products/{product.Id}", product);
})
.WithName("CreateProduct")
.WithSummary("Create a product")
.WithDescription("Creates a product and returns it with its generated id.")
.Accepts<CreateProductRequest>("application/json")
.Produces<Product>(201)
.ProducesValidationProblem(400)
.RequireAuthorization("CanEditProducts");

products.MapDelete("/{id:int}", (int id, IProductStore store) =>
    store.Remove(id) ? Results.NoContent() : Results.Problem(statusCode: 404, title: "Product not found."))
.WithName("DeleteProduct")
.WithSummary("Delete a product")
.WithDescription("Deletes a product by id.")
.Produces(204)
.ProducesProblem(404)
.RequireAuthorization("CanEditProducts");

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var http = new HttpClient { BaseAddress = new Uri(address) };

var documentJson = await http.GetStringAsync("/openapi/v1.json");
await app.StopAsync();

await File.WriteAllTextAsync("billing-api.openapi.json", documentJson);

using var document = JsonDocument.Parse(documentJson);
var root = document.RootElement;
if (root.GetProperty("openapi").GetString() != "3.2.0")
    throw new InvalidOperationException("The document is not OpenAPI 3.2.0.");

if (root.GetProperty("info").GetProperty("title").GetString() != "Billing API")
    throw new InvalidOperationException("The document title transformer did not run.");

var productsPath = root.GetProperty("paths").GetProperty("/api/products");
var listOperation = productsPath.GetProperty("get");
if (listOperation.GetProperty("operationId").GetString() != "ListProducts")
    throw new InvalidOperationException("WithName did not set the operationId.");
if (listOperation.GetProperty("summary").GetString() != "List products")
    throw new InvalidOperationException("WithSummary did not set the summary.");
if (!listOperation.GetProperty("responses").GetProperty("200").GetProperty("content")
        .TryGetProperty("application/json", out _))
    throw new InvalidOperationException("Produces<T>(200) did not describe the response body.");

var createOperation = productsPath.GetProperty("post");
if (!createOperation.TryGetProperty("security", out var security) ||
    !security[0].TryGetProperty("Bearer", out _))
    throw new InvalidOperationException("The security requirement was not added to a protected operation.");

if (!root.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("Bearer", out _))
    throw new InvalidOperationException("The Bearer security scheme was not added.");

if (!root.GetProperty("components").GetProperty("schemas").TryGetProperty("CreateProductRequest", out var createSchema))
    throw new InvalidOperationException("CreateProductRequest was not added to the schema components.");

Console.WriteLine($"openapi sample passed: {root.GetProperty("openapi")} with {root.GetProperty("paths").EnumerateObject().Count()} paths");
Console.WriteLine("wrote billing-api.openapi.json");

sealed class CreateProductRequest
{
    public required string Name { get; init; }
    public required decimal Price { get; init; }
    public required string Category { get; init; }
}

sealed record Product(int Id, string Name, decimal Price, string Category);

interface IProductStore
{
    IReadOnlyList<Product> List(string? category);
    Product? Find(int id);
    Product Add(CreateProductRequest request);
    bool Remove(int id);
}

sealed class InMemoryProductStore : IProductStore
{
    private readonly List<Product> _products = [new Product(1, "Widget", 10m, "widgets")];
    private int _nextId = 2;

    public IReadOnlyList<Product> List(string? category) =>
        string.IsNullOrWhiteSpace(category)
            ? _products
            : [.. _products.Where(p => p.Category.Equals(category, StringComparison.OrdinalIgnoreCase))];

    public Product? Find(int id) => _products.FirstOrDefault(p => p.Id == id);

    public Product Add(CreateProductRequest request)
    {
        var product = new Product(_nextId++, request.Name, request.Price, request.Category);
        _products.Add(product);
        return product;
    }

    public bool Remove(int id)
    {
        var product = Find(id);
        return product is not null && _products.Remove(product);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Product))]
[JsonSerializable(typeof(Product[]))]
[JsonSerializable(typeof(CreateProductRequest))]
[JsonSerializable(typeof(Microsoft.AspNetCore.Mvc.ProblemDetails))]
[JsonSerializable(typeof(Microsoft.AspNetCore.Http.HttpValidationProblemDetails))]
internal partial class BillingJsonContext : JsonSerializerContext;
