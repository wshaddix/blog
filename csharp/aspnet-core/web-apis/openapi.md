---
title: OpenAPI
order: 150
---

# OpenAPI

OpenAPI is the contract a client generator reads. Swagger UI and Scalar are ways to browse that contract. ASP.NET Core generates the document from the endpoints and their metadata; incomplete metadata is what produces a weak generated client.

## The document

Add the `Microsoft.AspNetCore.OpenApi` package and register OpenAPI services on the builder. `MapOpenApi()` exposes the generated document as a route handler.

```csharp
using Microsoft.AspNetCore.OpenApi;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();
```

The default document is named `v1` and is served at `/openapi/v1.json`. Use `/openapi/{documentName}.yaml` in `MapOpenApi` for YAML.

In .NET 11, the generated document defaults to **OpenAPI 3.2**. Set the version explicitly when you want to be clear about the contract or when a downstream tool only reads an earlier version:

```csharp
builder.Services.AddOpenApi(options =>
{
    options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_2;
    // Use OpenApi3_1 when a generator or gateway does not read 3.2 yet.
    // options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
});
```

OpenAPI 3.2 adds operations for `QUERY` and custom HTTP methods, so `MapMethods("/search", ["QUERY"], ...)` appears as a `query` operation in 3.2 instead of a vendor extension. A generator that only understands 3.0 or 3.1 will not see those operations; generate 3.1 if you depend on one of those tools.

`MapOpenApi()` does not add authorization by default. It is an endpoint, so guard it like any other when the document should not be public:

```csharp
app.MapOpenApi().RequireAuthorization("ApiTesterPolicy");
```

If you want to cache the generated document, add output caching and call `.CacheOutput()` on the `MapOpenApi()` endpoint. The document is regenerated on every request by default so transformers can use current application state.

## Metadata for client generation

The generator can only produce a useful client from the metadata the endpoint exposes. The common metadata methods are in `Microsoft.AspNetCore.Http` and `Microsoft.AspNetCore.Builder` and work on both endpoints and route groups:

| Method | Effect in the document |
| --- | --- |
| `.WithName("GetProduct")` | Sets `operationId`; the name must be globally unique and case-sensitive |
| `.WithSummary("Get one product")` | Sets the operation summary |
| `.WithDescription("...")` | Sets the operation description |
| `.WithTags("Products")` | Groups operations in the client and UI |
| `.Accepts<T>("application/json")` | Declares the request body media type and schema |
| `.Produces<T>(201)` | Declares a response status code and body schema |
| `.ProducesProblem(404)` | Declares a Problem Details response |
| `.ProducesValidationProblem(400)` | Declares a `400` response with `HttpValidationProblemDetails` |

An endpoint that returns an untyped `IResult` without `.Produces<T>` gives the generator no response schema. It then returns `object`, `void`, or an untyped response, and the caller loses the compile-time contract. The same is true for a request body without `.Accepts<T>` or a handler parameter type the analyzer cannot see. Prefer `TypedResults` for inference and add the explicit metadata where the response shape matters to a client.

```csharp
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

products.MapPost("", (CreateProductRequest request, IProductStore store) =>
{
    var product = store.Add(request);
    return TypedResults.Created($"/api/products/{product.Id}", product);
})
.WithName("CreateProduct")
.WithSummary("Create a product")
.Accepts<CreateProductRequest>("application/json")
.Produces<Product>(201)
.ProducesValidationProblem(400);
```

`WithName` becomes the OpenAPI `operationId`. Generators that name methods from it produce stable method names; without one, the name comes from the HTTP method and route and changes when the route changes. `WithTags` controls the grouping in a generated client's namespaces or classes. `.Produces<T>(status)` and `.ProducesProblem(status)` give the generator a concrete return or error type for each status code. In the generated Kiota client from the sample below, the `Product` response is a `Product`, the `CreateProductRequest` body is a typed request object, and the `400` response maps to `HttpValidationProblemDetails`.

For JSON schemas, use `required` on request properties and nullable types for optional values. Non-nullable values on a `required` property are marked as required in the schema, so the generated model knows which fields it must send. The sample uses a `record` with `required` properties for exactly this reason.

```csharp
sealed class CreateProductRequest
{
    public required string Name { get; init; }
    public required decimal Price { get; init; }
    public required string Category { get; init; }
}
```

`[JsonPropertyName]` changes the wire name, and `[JsonIgnore]` removes a property from the schema. With `AddValidation()`, DataAnnotations attributes also appear as JSON Schema constraints such as `required`, `minLength`, and `maximum`. Keep the client contract in mind: a property that is nullable in the schema is generated as nullable in the client, even if your handler treats it as required.

### Document and operation transformers

Transformers add information that endpoint metadata cannot express. A document transformer sets the API info, servers, and security schemes. An operation transformer can add a security requirement only to operations that require authorization.

```csharp
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;

builder.Services.AddOpenApi(options =>
{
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
        var requiresAuth = context.Description.ActionDescriptor.EndpointMetadata
            .OfType<IAuthorizeData>()
            .Any();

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
```

The `Bearer` scheme in `components.securitySchemes` is what makes an Authorize button appear in Scalar or Swagger UI and tells a client generator the auth shape. Adding the same `Bearer` requirement to protected operations is what tells the generator which methods need that token. The sample uses `IAuthorizeData` to find endpoints protected with `.RequireAuthorization()` or `[Authorize]`.

A schema transformer can change one generated schema, for example adding an example or replacing a type mapping. Use it after the schema is created:

```csharp
options.AddSchemaTransformer((schema, context, cancellationToken) =>
{
    if (context.JsonTypeInfo.Type == typeof(Product))
        schema.Description = "A product returned by the billing API.";
    return Task.CompletedTask;
});
```

### Multiple documents

Register a document per version or audience and select endpoints with `WithGroupName` or a custom `ShouldInclude` predicate:

```csharp
builder.Services.AddOpenApi("public");
builder.Services.AddOpenApi("internal", options =>
{
    options.ShouldInclude = description => true;
});

var publicApi = app.MapGroup("/api").WithGroupName("public");
var internalApi = app.MapGroup("/internal").WithGroupName("internal");
```

The default `ShouldInclude` matches endpoints with no group name or with a group name equal to the document name. Endpoints without a group name appear in every document unless you supply a stricter predicate.

## Build-time generation

Generating at runtime is fine for browsing and for a client generation step that can reach the running app. To produce the document during `dotnet build`, add `Microsoft.Extensions.ApiDescription.Server` and set the output directory:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <OpenApiGenerateDocumentsOnBuild>true</OpenApiGenerateDocumentsOnBuild>
    <OpenApiDocumentsDirectory>$(MSBuildProjectDirectory)</OpenApiDocumentsDirectory>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.AspNetCore.OpenApi" Version="11.0.1" />
    <PackageReference Include="Microsoft.Extensions.ApiDescription.Server" Version="11.0.1" />
  </ItemGroup>
</Project>
```

`dotnet build` writes `{ProjectName}.json` (or `{ProjectName}_{DocumentName}.json` when there are multiple documents and the name is not `v1`). Options go in `OpenApiGenerateDocumentsOptions`:

```xml
<PropertyGroup>
  <!-- Select the document or output name -->
  <OpenApiGenerateDocumentsOptions>--document-name v1 --file-name billing-api</OpenApiGenerateDocumentsOptions>
  <!-- Downgrade the emitted document when a downstream generator needs 3.1 -->
  <!-- <OpenApiGenerateDocumentsOptions>--openapi-version OpenApi3_1</OpenApiGenerateDocumentsOptions> -->
  <!-- Select the environment used while generating (new in .NET 11) -->
  <OpenApiGenerationEnvironment>Development</OpenApiGenerationEnvironment>
</PropertyGroup>
```

Build-time generation starts the app's entry point with a mock server. Keep database registration or external connections behind an entry-assembly check when those services should not run during a build:

```csharp
if (Assembly.GetEntryAssembly()?.GetName().Name != "GetDocument.Insider")
{
    builder.Services.AddDbContext<BillingDb>(...);
}
```

## Swagger UI and Scalar

The built-in package generates the document only; it does not include a UI.

Swagger UI is available through `Swashbuckle.AspNetCore.SwaggerUi` 11.0.1:

```csharp
using Swashbuckle.AspNetCore.SwaggerUI;

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "v1"));
}
```

Scalar is available through `Scalar.AspNetCore` 3.6.0:

```csharp
using Scalar.AspNetCore;

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}
```

Both should stay in Development or behind an authenticated internal route. The `Bearer` security scheme added by the document transformer drives their Authorize button.

## Generating a client

The sample writes an OpenAPI 3.2 document to `billing-api.openapi.json`. Kiota 1.40.0 generates a C# client from it. Install it as a local tool in the repository so the version is pinned with the source:

```bash
dotnet new tool-manifest
dotnet tool install Microsoft.OpenApi.Kiota --version 1.40.0
dotnet kiota generate \
  --language CSharp \
  --openapi billing-api.openapi.json \
  --class-name BillingClient \
  --namespace-name Billing.Client \
  --output Generated \
  --clean-output \
  --exclude-backward-compatible
```

The generated project needs the Kiota runtime packages:

```bash
dotnet add package Microsoft.Kiota.Bundle --version 2.2.0
```

The client exposes the path groups as request builders. The generated methods take typed query parameters, request models, and map the documented `400` response to `HttpValidationProblemDetails`:

```csharp
using Billing.Client;
using Billing.Client.Models;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;

var adapter = new HttpClientRequestAdapter(new AnonymousAuthenticationProvider())
{
    BaseUrl = "http://127.0.0.1:5000"
};
var client = new BillingClient(adapter);

var products = await client.Api.Products.GetAsync(config =>
{
    config.QueryParameters.Category = "widgets";
    config.QueryParameters.Page = 1;
    config.QueryParameters.PageSize = 20;
});

var created = await client.Api.Products.PostAsync(new CreateProductRequest
{
    Name = "Gadget",
    Price = 25,
    Category = "widgets"
});
```

For endpoints protected by the `Bearer` scheme, pass a token provider instead of the anonymous one:

```csharp
var auth = new BaseBearerTokenAuthenticationProvider(new StaticTokenProvider(token));
var adapter = new HttpClientRequestAdapter(auth) { BaseUrl = "https://api.example.com" };

sealed class StaticTokenProvider(string token) : IAccessTokenProvider
{
    public AllowedHostsValidator AllowedHostsValidator { get; } = new();

    public Task<string> GetAuthorizationTokenAsync(
        Uri uri,
        Dictionary<string, object>? additionalAuthenticationContext = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(token);
}
```

### OpenAPI 3.2 and client generator support

Kiota 1.40.0 reads the 3.2 document generated by the sample. Support is not universal across generators: some tools still read only 3.1 or treat every `3.x` document as 3.0, and a tool that ignores 3.2-specific fields can silently omit `QUERY` or custom-method operations. Check the generator in your pipeline against the actual document. When a tool cannot read 3.2 yet, generate 3.1 for it:

```csharp
builder.Services.AddOpenApi(options =>
    options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);
```

or pass `--openapi-version OpenApi3_1` to build-time generation. Do not downgrade only because the version number looks new; test the generated client against the 3.2 document first.

## Code example

The complete runnable sample is below and in the repository as [openapi.cs](https://github.com/wshaddix/blog/blob/main/csharp/aspnet-core/web-apis/openapi.cs). Run `dotnet run openapi.cs`; it starts on an ephemeral port, fetches `/openapi/v1.json`, checks the document is 3.2.0, checks the title, operation ids, response schema, security scheme, and required `Bearer` requirement, then writes `billing-api.openapi.json` for the Kiota command above. It prints:

```text
openapi sample passed: 3.2.0 with 2 paths
wrote billing-api.openapi.json
```

```csharp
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
```

## Related

- [Minimal APIs and controllers](/csharp/aspnet-core/web-apis/minimal-apis-and-controllers)
- [Authentication](/csharp/aspnet-core/authentication/overview)
- [Authorization](/csharp/aspnet-core/authorization/overview)
- [Versioning](/csharp/aspnet-core/web-apis/versioning)
- [Kiota documentation](https://learn.microsoft.com/openapi/kiota/)

---

**Next:** [CORS](/csharp/aspnet-core/web-apis/cors)
