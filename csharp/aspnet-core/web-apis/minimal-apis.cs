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
