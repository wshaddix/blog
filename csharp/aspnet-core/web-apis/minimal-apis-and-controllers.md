---
title: Minimal APIs and Controllers
order: 190
---

# Minimal APIs and Controllers

ASP.NET Core has two ways to declare an endpoint. Minimal APIs map delegates on a `WebApplication`; controllers put actions on classes. Pick one per project and stay with it unless a feature forces the other. New billing endpoints use Minimal APIs; controllers stay for existing MVC applications and for codebases that rely heavily on controller filters, model binders, or application parts.

## Minimal APIs

A minimal API starts with `WebApplication.CreateBuilder(args)`. Register services on `builder.Services`, build the app with `builder.Build()`, map endpoints on `app`, and call `app.Run()`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IProductStore, InMemoryProductStore>();
builder.Services.AddScoped<PricingService>();

var app = builder.Build();

app.MapGet("/", () => "Hello World!");

app.Run();
```

`WebApplication` adds the middleware pipeline for you: routing, authentication and authorization when their services are registered, and endpoint execution. It also adds the developer exception page in Development. Add middleware such as `UseCors`, `UseAuthentication`, and `UseAuthorization` explicitly when the order matters. For example, CORS goes before authentication and authorization.

## Registering services

`builder.Services` is the dependency injection container. Register a service with one of three lifetimes:

| Lifetime | Registration | Use for |
| --- | --- | --- |
| Singleton | `AddSingleton<T>()` | Shared state, caches, a store used by every request |
| Scoped | `AddScoped<T>()` | One instance per request, such as a request-scoped pricing or context service |
| Transient | `AddTransient<T>()` | Lightweight service created on every resolution |

A route handler can take a registered service as a parameter. The framework binds it from DI automatically:

```csharp
builder.Services.AddSingleton<IProductStore, InMemoryProductStore>();
builder.Services.AddScoped<PricingService>();

app.MapGet("/api/products/{id:int}", (int id, IProductStore store, PricingService pricing) =>
{
    if (store.Find(id) is not { } product)
        return Results.NotFound();

    return Results.Ok(product with { Price = pricing.WithTax(product.Price) });
});
```

Use `[FromServices]` when a parameter type could also bind from the body. Keyed services work the same way with `AddKeyedSingleton` and `[FromKeyedServices("small")]`:

```csharp
builder.Services.AddKeyedSingleton<ICache, BigCache>("big");
builder.Services.AddKeyedSingleton<ICache, SmallCache>("small");

app.MapGet("/big", ([FromKeyedServices("big")] ICache cache) => cache.Get("date"));
```

`builder.Configuration` reads `appsettings.json`, environment variables, and the command line. `builder.Logging` configures logging. `builder.Environment` tells you whether the app is in Development or Production. If startup needs a scoped service before the server starts, create a scope with `app.Services.CreateScope()`.

## Endpoints and parameter binding

Map endpoints with `MapGet`, `MapPost`, `MapPut`, `MapPatch`, `MapDelete`, or `MapMethods` for any HTTP method. The handler is a delegate: a lambda, a local function, an instance method, or a static method.

Binding sources are inferred from the HTTP method and the parameter type, or set explicitly with attributes:

| Source | Example |
| --- | --- |
| Route | `/api/products/{id:int}` with `int id` |
| Query string | `string? category`, `int page = 1` |
| Header | `[FromHeader(Name = "X-Correlation-ID")] string? correlationId` |
| JSON body | `CreateProductRequest request` on `POST` |
| Form | `[FromForm] IFormFile file` |
| DI service | `IProductStore store` |
| Framework types | `HttpContext`, `HttpRequest`, `ClaimsPrincipal`, `CancellationToken` |

Route constraints such as `{id:int}` keep non-numeric paths from matching the endpoint. Parameters with defaults or nullable types are optional. For custom parsing, implement `TryParse` or `BindAsync` on the parameter type.

Return a `string` for `text/plain`, an object for JSON, or a result object for control over the status code and headers. Prefer `TypedResults` when the return type is known: it gives OpenAPI and tests the concrete result type.

```csharp
products.MapGet("", (IProductStore store, string? category, int page = 1, int pageSize = 20) =>
{
    var items = store.List(category)
        .Skip((Math.Max(page, 1) - 1) * pageSize)
        .Take(Math.Clamp(pageSize, 1, 100))
        .ToArray();

    return TypedResults.Ok(items);
});

products.MapPost("", (CreateProductRequest request, IProductStore store) =>
{
    var product = store.Add(request.Name, request.Price, request.Category);
    return TypedResults.Created($"/api/products/{product.Id}", product);
});
```

A named endpoint has a unique, case-sensitive name. `WithName` is also the OpenAPI operation id and how `LinkGenerator` builds a URL without hard-coding the path:

```csharp
app.MapGet("/api/products/{id:int}", GetProduct).WithName("GetProduct");
```

## Route groups

`MapGroup` gives a set of endpoints a common prefix and shared conventions. Tags, authorization, filters, and other metadata added to the group apply to every endpoint mapped on it.

```csharp
var products = app.MapGroup("/api/products")
    .WithTags("Products")
    .WithDescription("Read and change products.");

products.MapGet("", (IProductStore store) => TypedResults.Ok(store.List(null)));

products.MapPost("", (CreateProductRequest request, IProductStore store) =>
{
    var product = store.Add(request.Name, request.Price, request.Category);
    return TypedResults.Created($"/api/products/{product.Id}", product);
}).RequireAuthorization("CanEditProducts");
```

A group can carry an endpoint filter that runs around every handler in the group. The filter can inspect the request before calling `next`, change the returned result, or add a response header:

```csharp
var products = app.MapGroup("/api/products")
    .WithTags("Products")
    .AddEndpointFilter(async (context, next) =>
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await next(context);
        context.HttpContext.Response.Headers["X-Elapsed-Ms"] = stopwatch.ElapsedMilliseconds.ToString();
        return result;
    });
```

Groups can be nested. A route parameter in an outer prefix is visible to handlers in an inner group. An empty prefix, `MapGroup("")`, applies conventions to a set of endpoints without changing their routes.

```csharp
var api = app.MapGroup("/api");
var admin = api.MapGroup("/admin").RequireAuthorization("AdminOnly");
admin.MapGet("/stats", (IProductStore store) => TypedResults.Ok(new StoreStats(store.Count())));
```

For a larger API, put the group mapping in an extension method in its own file and call `app.MapProductsApi()` from `Program.cs`. The group itself is the `RouteGroupBuilder` parameter.

## Authentication and authorization

Authentication answers who the caller is. Authorization answers what that caller may do. Minimal APIs support the same ASP.NET Core authentication and authorization services and middleware as controllers.

- `IAuthenticationService`, used by the authentication middleware, runs the registered authentication handlers. An authentication scheme is the name that identifies a handler and its options. A handler validates a credential, such as a JWT bearer token, and produces the user's claims.
- `IAuthorizationService`, used by the authorization middleware, checks requirements against those claims. Role-based and claim-based checks are both authorization requirements. Authorization handlers decide whether a user meets a requirement.

The practical split is: register authentication to populate `HttpContext.User`; register authorization policies and put them on endpoints with `.RequireAuthorization` or `[Authorize]`.

### Enable authentication

At minimum, register the authentication service. In a real app, register the scheme that validates the credential:

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization();

var app = builder.Build();

app.MapGet("/", () => "Hello World!");
app.Run();
```

`WebApplication` automatically adds `UseAuthentication` and `UseAuthorization` when it detects the authentication and authorization services, so the sample above needs no `UseAuthentication()` call. Add the middleware explicitly when you need to control the order. CORS is the common example: it must run before authentication.

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors();
builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => "Hello World!");
app.Run();
```

Authentication middleware authenticates the request, then authorization middleware evaluates endpoint policies. Calling them in the wrong order leaves `HttpContext.User` anonymous when the policy runs.

### Authentication with a JWT bearer token

`AddJwtBearer()` uses the default `Bearer` scheme. Register explicit token validation parameters when you are not loading them from configuration; this is the self-contained setup used by the sample below:

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = securityKey,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5)
        };
    });

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
```

A login endpoint verifies the credentials and signs a token. In a real application, verify a password hash from ASP.NET Core Identity or your identity provider; the sample's hard-coded users are only for the runnable example. Bind `ClaimsPrincipal` to read the authenticated caller inside a handler:

```csharp
app.MapPost("/auth/login", (LoginRequest request) =>
{
    var user = VerifyUser(request); // returns null when invalid
    if (user is null)
        return Results.Unauthorized();

    var token = CreateToken(user, securityKey, issuer, audience);
    return Results.Ok(new TokenResponse(token));
}).AllowAnonymous();

app.MapGet("/auth/me", (ClaimsPrincipal user) =>
    TypedResults.Ok(new MeResponse(
        user.Identity?.Name,
        user.FindFirst(ClaimTypes.Role)?.Value,
        user.FindFirst("permission")?.Value)))
    .RequireAuthorization();
```

The token in the sample carries `sub`, `name`, `role`, and `permission` claims. An unauthenticated request to a protected endpoint gets **401 Unauthorized**. An authenticated request that fails a policy gets **403 Forbidden**.

### Authentication schemes and configuration

Minimal APIs can load JWT bearer and OpenID Connect options from `appsettings.json` under `Authentication:Schemes:{SchemeName}`. `Authentication:DefaultScheme` selects the scheme used when an endpoint does not name one:

```json
{
  "Authentication": {
    "DefaultScheme": "LocalAuthIssuer",
    "Schemes": {
      "Bearer": {
        "ValidAudiences": [ "https://localhost:7259", "http://localhost:5259" ],
        "ValidIssuer": "dotnet-user-jwts"
      },
      "LocalAuthIssuer": {
        "ValidAudiences": [ "https://localhost:7259", "http://localhost:5259" ],
        "ValidIssuer": "local-auth"
      }
    }
  }
}
```

Register matching scheme names in code. The scheme name is the lookup key for configuration, policy schemes, and endpoint authorization:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddAuthentication()
    .AddJwtBearer()
    .AddJwtBearer("LocalAuthIssuer");

var app = builder.Build();
```

A custom scheme name is only an internal name. `JwtBearerHandler` still expects `Authorization: Bearer <token>` on the wire, per RFC 6750. If a client sends a different header prefix, extract the token with `JwtBearerEvents.OnMessageReceived`:

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;

builder.Services
    .AddAuthentication()
    .AddJwtBearer("LocalAuthIssuer", options =>
    {
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (authHeader.StartsWith("LocalAuthIssuer ", StringComparison.OrdinalIgnoreCase))
                    context.Token = authHeader["LocalAuthIssuer ".Length..].Trim();

                return Task.CompletedTask;
            }
        };
    });
```

### Authorization policies

`AddAuthorizationBuilder()` registers the authorization services and returns a builder for the policies. A policy can combine role and claim requirements; a request must satisfy all of them:

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("admin_greetings", policy =>
        policy
            .RequireRole("admin")
            .RequireClaim("scope", "greetings_api"))
    .AddPolicy("CanEditProducts", policy =>
        policy.RequireClaim("permission", "products:write"))
    .AddPolicy("AdminOnly", policy =>
        policy.RequireRole("admin"));

app.MapGet("/hello", () => "Hello world!")
    .RequireAuthorization("admin_greetings");
```

The equivalent `AddAuthorization(options => options.AddPolicy(...))` form works when you are already configuring `AuthorizationOptions`. Custom requirements use an `IAuthorizationRequirement` and `IAuthorizationHandler`; put the registration in the same section and apply the resulting policy by name.

Then require a policy on one endpoint, on every endpoint in a group, or with the `[Authorize]` attribute on a handler lambda:

```csharp
products.MapPost("", CreateProduct).RequireAuthorization("CanEditProducts");

var admin = app.MapGroup("/api/admin")
    .RequireAuthorization("AdminOnly");

admin.MapGet("/stats", (IProductStore store) => TypedResults.Ok(new StoreStats(store.Count())));

app.MapGet("/auth", [Authorize] () => "Signed-in callers can read this.");

app.MapGet("/health", () => TypedResults.Ok(new Health("ok"))).AllowAnonymous();
```

`RequireAuthorization()` with no argument requires only an authenticated user. `AllowAnonymous()` opts an endpoint out of authorization metadata. That is how the login and health endpoints stay public while the group around them is protected. Call `UseAuthentication` before `UseAuthorization` if you configure middleware order yourself; `WebApplication` also adds both automatically when it detects the services.

### Test with `dotnet user-jwts`

During local development, `dotnet user-jwts` issues a token signed with a development key. When the app loads its JWT bearer options from the `Authentication:Schemes` configuration shown above, the tool also adds the matching validation settings to the project's `appsettings.json`:

```bash
dotnet user-jwts create
dotnet user-jwts create --scope "greetings_api" --role "admin"
```

Send the printed token with the usual header:

```bash
curl -i -H "Authorization: Bearer {token}" https://localhost:{port}/hello
```

Use the scopes and roles your policy requires. The tool also accepts `--file <file.cs>` for a file-based app; pass `--audience` when there is no project URL. The self-contained `minimal-apis.cs` sample signs its own token through `/auth/login`, so it does not need `dotnet user-jwts`. The tool is for development only; production apps validate tokens from a real identity provider.

## Validation and problems

In .NET 11, `builder.Services.AddValidation()` enables automatic validation of minimal API request bodies, query parameters, and headers decorated with `System.ComponentModel.DataAnnotations` attributes. An invalid request returns `400 Bad Request` as a Problem Details document. The response type is `HttpValidationProblemDetails`; include it in a source-generated JSON context when using source generation.

```csharp
builder.Services.AddValidation();

app.MapPost("/products", (ProductRequest product) => TypedResults.Ok(product));

public sealed record ProductRequest(
    [Required] string Name,
    [Range(0, 10_000)] decimal Price,
    [Required] string Category);
```

Call `.DisableValidation()` on an endpoint that needs to handle invalid input itself. See [Validation](/csharp/aspnet-core/web-apis/validation) for localization, custom validators, and error response customization.

## Controllers

Controllers group actions in a class with attributes. They are the right choice when an existing MVC application already uses them, when you depend on MVC filters or model binding features that have no minimal API equivalent, or when a team's conventions are controller-based.

```csharp
[ApiController]
[Route("api/[controller]")]
public sealed class ProductsController(IProductStore store) : ControllerBase
{
    [HttpGet("{id:int}")]
    public ActionResult<Product> Get(int id) =>
        store.Find(id) is { } product ? Ok(product) : NotFound();
}
```

Map them with `app.MapControllers()` after `builder.Services.AddControllers()`.

## Choosing

Minimal APIs keep a small endpoint close to its route and handler, reduce ceremony, and work well with endpoint filters, route groups, and OpenAPI metadata. Controllers give a class-based organization and the MVC filter/model-binding pipeline. The HTTP contract is the same either way; business rules still belong in a service, not in the handler.

| Concern | Minimal API | Controller |
| --- | --- | --- |
| Small endpoint | `app.MapGet(...)` | Action method |
| Shared prefix and auth | `MapGroup(...).RequireAuthorization(...)` | `[Route]` and `[Authorize]` on the class |
| Filters | Endpoint filters, group filters | MVC action and resource filters |
| Binding | Inferred parameter binding and `[From*]` | Model binding and `[From*]` |
| OpenAPI | `.WithName`, `.Produces`, `.WithSummary` | Attributes and XML comments |

## Code example

The complete runnable sample is below and in the repository as [minimal-apis.cs](https://github.com/wshaddix/blog/blob/main/csharp/aspnet-core/web-apis/minimal-apis.cs). Save it as `minimal-apis.cs` in an empty directory and run `dotnet run minimal-apis.cs`. It registers a singleton store and a scoped pricing service, maps a product group with a timing filter, issues and validates JWTs, checks policies and group-level authorization, calls every endpoint through `HttpClient`, and prints `minimal api sample passed`.

It uses these packages:

| Package | Version |
| --- | --- |
| Microsoft.AspNetCore.Authentication.JwtBearer | 11.0.1 |
| System.IdentityModel.Tokens.Jwt | 8.26.0 |
| Microsoft.AspNetCore.OpenApi | 11.0.1 |
| System.Text.Json | 11.0.1 |

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Microsoft.AspNetCore.Authentication.JwtBearer@11.0.1
#:package System.IdentityModel.Tokens.Jwt@8.26.0
#:package Microsoft.AspNetCore.OpenApi@11.0.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.IdentityModel.Tokens;

// Minimal API services, endpoints, groups, binding, authentication, and authorization.
// Save as minimal-apis.cs and run: dotnet run minimal-apis.cs

const string issuer = "billing-dev";
const string audience = "billing-api";
const string signingKey = "billing-dev-signing-key-at-least-32-bytes";

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));

// Services: a singleton store survives requests, while a scoped service is one per request.
builder.Services.AddSingleton<IProductStore, InMemoryProductStore>();
builder.Services.AddScoped<PricingService>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

// Authentication: validate the JWT bearer token on incoming requests.
var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = securityKey,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5)
        };
    });

// Authorization: named policies check role and claim values.
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("CanEditProducts", policy =>
        policy.RequireClaim("permission", "products:write"))
    .AddPolicy("AdminOnly", policy =>
        policy.RequireRole("admin"));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi();

// A public endpoint that returns a token. A real app verifies hashed passwords.
app.MapPost("/auth/login", (LoginRequest request) =>
{
    var user = request.Username switch
    {
        "ada" when request.Password == "password" => new LoginUser("ada", "admin", "products:write"),
        "bob" when request.Password == "password" => new LoginUser("bob", "editor", "products:write"),
        _ => null
    };

    if (user is null)
        return Results.Unauthorized();

    var token = CreateToken(user, securityKey, issuer, audience);
    return Results.Ok(new TokenResponse(token));
}).AllowAnonymous().WithTags("Auth");

app.MapGet("/auth/me", (ClaimsPrincipal user) =>
{
    var name = user.Identity?.Name;
    var role = user.FindFirst(ClaimTypes.Role)?.Value;
    var permission = user.FindFirst("permission")?.Value;
    return TypedResults.Ok(new MeResponse(name, role, permission));
}).RequireAuthorization().WithTags("Auth");

// A route group: common prefix, tag, and a filter that runs for every endpoint in the group.
var products = app.MapGroup("/api/products")
    .WithTags("Products")
    .AddEndpointFilter(async (context, next) =>
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await next(context);
        context.HttpContext.Response.Headers["X-Elapsed-Ms"] = stopwatch.ElapsedMilliseconds.ToString();
        return result;
    });

products.MapGet("", (IProductStore store, string? category, int page = 1, int pageSize = 20) =>
{
    var items = store.List(category)
        .Skip((Math.Max(page, 1) - 1) * pageSize)
        .Take(Math.Clamp(pageSize, 1, 100))
        .ToArray();
    return TypedResults.Ok(items);
}).AllowAnonymous();

products.MapGet("/{id:int}", (int id, IProductStore store, PricingService pricing) =>
{
    if (store.Find(id) is not { } product)
        return Results.NotFound();
    return Results.Ok(product with { Price = pricing.WithTax(product.Price) });
}).AllowAnonymous();

products.MapPost("", (CreateProductRequest request, IProductStore store) =>
{
    var product = store.Add(request.Name, request.Price, request.Category);
    return TypedResults.Created($"/api/products/{product.Id}", product);
}).RequireAuthorization("CanEditProducts");

products.MapPut("/{id:int}", (int id, UpdateProductRequest request, IProductStore store) =>
{
    if (!store.Update(id, request.Name, request.Price, request.Category))
        return Results.NotFound();
    return Results.Ok(store.Find(id));
}).RequireAuthorization("CanEditProducts");

products.MapDelete("/{id:int}", (int id, IProductStore store) =>
    store.Remove(id) ? Results.NoContent() : Results.NotFound())
    .RequireAuthorization("AdminOnly");

// Group-level authorization applies to every endpoint added to the group.
var admin = app.MapGroup("/api/admin")
    .WithTags("Admin")
    .RequireAuthorization("AdminOnly");

admin.MapGet("/stats", (IProductStore store) =>
    TypedResults.Ok(new StoreStats(store.Count())));

app.MapGet("/health", () => TypedResults.Ok(new Health("ok"))).AllowAnonymous();

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var http = new HttpClient { BaseAddress = new Uri(address) };

// Public call, then a protected write with no token: 401.
using (var response = await http.GetAsync("/api/products?category=widgets&page=1&pageSize=10"))
{
    response.EnsureSuccessStatusCode();
    if (!response.Headers.Contains("X-Elapsed-Ms"))
        throw new InvalidOperationException("The group filter did not add the timing header.");
    var productsJson = await response.Content.ReadAsStringAsync();
    if (!productsJson.Contains("widget", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("The seeded product was not listed.");
}

using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/products")
{
    Content = JsonContent.Create(new CreateProductRequest("Gadget", 25m, "widgets"), BillingJsonContext.Default.CreateProductRequest)
})
{
    using var response = await http.SendAsync(request);
    if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
        throw new InvalidOperationException($"Expected 401 without a token, got {(int)response.StatusCode}.");
}

// Sign in as an editor, create a product, and read it back through the scoped pricing service.
var editorToken = await LoginAsync(http, "bob");
using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/products"))
{
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", editorToken);
    request.Content = JsonContent.Create(new CreateProductRequest("Gadget", 25m, "widgets"), BillingJsonContext.Default.CreateProductRequest);
    using var response = await http.SendAsync(request);
    if (response.StatusCode != System.Net.HttpStatusCode.Created)
        throw new InvalidOperationException($"Expected 201 for a permitted editor, got {(int)response.StatusCode}.");
}

// The editor cannot delete; the admin can read stats and delete.
using (var statsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/admin/stats"))
{
    statsRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", editorToken);
    using var response = await http.SendAsync(statsRequest);
    if (response.StatusCode != System.Net.HttpStatusCode.Forbidden)
        throw new InvalidOperationException($"Expected 403 for the editor, got {(int)response.StatusCode}.");
}

var adminToken = await LoginAsync(http, "ada");
using (var request = new HttpRequestMessage(HttpMethod.Get, "/auth/me"))
{
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
    using var response = await http.SendAsync(request);
    response.EnsureSuccessStatusCode();
    var me = await response.Content.ReadAsStringAsync();
    if (!me.Contains("\"role\":\"admin\"", StringComparison.Ordinal))
        throw new InvalidOperationException("The claims did not reach the /auth/me handler.");
}

using (var request = new HttpRequestMessage(HttpMethod.Delete, "/api/products/1"))
{
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
    using var response = await http.SendAsync(request);
    if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
        throw new InvalidOperationException($"Expected 204 for the admin delete, got {(int)response.StatusCode}.");
}

await app.StopAsync();
Console.WriteLine("minimal api sample passed");

static async Task<string> LoginAsync(HttpClient http, string username)
{
    using var response = await http.PostAsJsonAsync(
        "/auth/login",
        new LoginRequest(username, "password"),
        BillingJsonContext.Default.LoginRequest);
    response.EnsureSuccessStatusCode();
    var token = await response.Content.ReadFromJsonAsync(BillingJsonContext.Default.TokenResponse);
    return token!.Token;
}

static string CreateToken(LoginUser user, SymmetricSecurityKey key, string issuer, string audience)
{
    var token = new JwtSecurityToken(
        issuer,
        audience,
        [
            new Claim(JwtRegisteredClaimNames.Sub, user.Username),
            new Claim(ClaimTypes.Name, user.Username),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim("permission", user.Permission)
        ],
        expires: DateTime.UtcNow.AddMinutes(30),
        signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    return new JwtSecurityTokenHandler().WriteToken(token);
}

sealed record LoginRequest(string Username, string Password);
sealed record LoginUser(string Username, string Role, string Permission);
sealed record TokenResponse(string Token);
sealed record MeResponse(string? Name, string? Role, string? Permission);
sealed record CreateProductRequest(string Name, decimal Price, string Category);
sealed record UpdateProductRequest(string Name, decimal Price, string Category);
sealed record Product(int Id, string Name, decimal Price, string Category);
sealed record StoreStats(int Count);
sealed record Health(string Status);

interface IProductStore
{
    IReadOnlyList<Product> List(string? category);
    Product? Find(int id);
    Product Add(string name, decimal price, string category);
    bool Update(int id, string name, decimal price, string category);
    bool Remove(int id);
    int Count();
}

sealed class InMemoryProductStore : IProductStore
{
    private readonly Lock _gate = new();
    private readonly List<Product> _products = [new Product(1, "Widget", 10m, "widgets")];
    private int _nextId = 2;

    public IReadOnlyList<Product> List(string? category)
    {
        lock (_gate)
        {
            return string.IsNullOrWhiteSpace(category)
                ? [.. _products]
                : [.. _products.Where(p => p.Category.Equals(category, StringComparison.OrdinalIgnoreCase))];
        }
    }

    public Product? Find(int id)
    {
        lock (_gate) return _products.FirstOrDefault(p => p.Id == id);
    }

    public Product Add(string name, decimal price, string category)
    {
        lock (_gate)
        {
            var product = new Product(_nextId++, name, price, category);
            _products.Add(product);
            return product;
        }
    }

    public bool Update(int id, string name, decimal price, string category)
    {
        lock (_gate)
        {
            var index = _products.FindIndex(p => p.Id == id);
            if (index < 0) return false;
            _products[index] = new Product(id, name, price, category);
            return true;
        }
    }

    public bool Remove(int id)
    {
        lock (_gate)
        {
            var index = _products.FindIndex(p => p.Id == id);
            if (index < 0) return false;
            _products.RemoveAt(index);
            return true;
        }
    }

    public int Count()
    {
        lock (_gate) return _products.Count;
    }
}

sealed class PricingService
{
    public decimal WithTax(decimal price) => decimal.Round(price * 1.2m, 2);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(MeResponse))]
[JsonSerializable(typeof(CreateProductRequest))]
[JsonSerializable(typeof(UpdateProductRequest))]
[JsonSerializable(typeof(Product))]
[JsonSerializable(typeof(Product[]))]
[JsonSerializable(typeof(StoreStats))]
[JsonSerializable(typeof(Health))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

The JWT signing key and fake users are development-only. Replace them with a key from configuration or a secret store, hashed passwords, and issuer/audience values from your identity provider. The [Authentication](/csharp/aspnet-core/authentication/overview) and [Authorization](/csharp/aspnet-core/authorization/overview) sections cover the full identity stack.

## Related

- [Routing and model binding](/csharp/aspnet-core/web-apis/routing-and-binding)
- [OpenAPI](/csharp/aspnet-core/web-apis/openapi)
- [Platform HTTP clients](/csharp/platform/http-clients)
- [Validation](/csharp/aspnet-core/web-apis/validation)
- [Error handling](/csharp/aspnet-core/web-apis/error-handling)
- [Authentication](/csharp/aspnet-core/authentication/overview)
- [Authorization](/csharp/aspnet-core/authorization/overview)

---

**Next:** [Routing and Model Binding](/csharp/aspnet-core/web-apis/routing-and-binding)
