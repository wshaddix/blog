---
title: MCP Authentication
order: 10
---

# MCP Authentication

A local stdio server runs as the user. A remote HTTP server has to know who is calling and what that caller may do.

## Local stdio servers

The process identity is the user's identity. The client launches the server as a child process, so the operating system already decided which user can run it. Do not invent a second login inside a stdio server unless the server calls a downstream system that needs its own credential.

If a tool needs a `ClaimsPrincipal` for consistent code across transports, set one from the process environment in an incoming message filter. It is trusted only as far as the local process environment is trusted:

```csharp
builder.Services
    .AddMcpServer()
    .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, cancellationToken) =>
    {
        var role = Environment.GetEnvironmentVariable("MCP_USER_ROLE") ?? "viewer";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, Environment.UserName),
                new Claim(ClaimTypes.Role, role)
            ],
            "LocalProcess"));
        await next(context, cancellationToken);
    }))
    .WithStdioServerTransport()
    .WithToolsFromAssembly();
```

## Remote HTTP servers

A remote server has no process boundary protecting it. Require a token on `MapMcp`, validate it on every request, and authorize each tool from the claims in that token. ASP.NET Core's authentication middleware populates `HttpContext.User`; the MCP SDK copies that identity into each JSON-RPC message and tool request.

### JWT bearer authentication

The protected sample uses JWT bearer authentication. The server validates the issuer, audience, lifetime, and signature. The audience should be this server's resource URL, and the token should carry the scope the client policy requires.

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));

builder.Services.AddAuthentication(options =>
{
    options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    // Keep "name" and "role" as claim names instead of the legacy URI claim types.
    options.MapInboundClaims = false;

    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = issuer,
        ValidateAudience = true,
        ValidAudience = serverUrl,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = securityKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(5),
        NameClaimType = "name",
        RoleClaimType = "role"
    };
})
.AddMcp(options =>
{
    options.ResourceMetadata = new ProtectedResourceMetadata
    {
        ResourceDocumentation = "https://example.com/billing-mcp",
        AuthorizationServers = { issuer },
        ScopesSupported = ["mcp:tools"]
    };
});
```

`AddMcp` publishes the OAuth protected resource metadata document so an MCP client can discover the authorization server and required scopes, and makes the authentication challenge point at that metadata. In the sample, `GET /.well-known/oauth-protected-resource` returns the resource, authorization server, and `mcp:tools` scope.

`MapInboundClaims = false` matters when your policies use short names such as `role`, `name`, or a custom scope claim. The default JWT handler maps many short names to long `http://schemas.microsoft.com/...` claim types. Either turn the mapping off as above or configure your policies and `NameClaimType`/`RoleClaimType` to use the mapped types. Do not mix the two.

For a production server, the signing key is not a constant in source. Validate tokens from Entra ID, Auth0, Keycloak, or another OIDC provider using its authority metadata and the audience you registered for this API. The validator still checks issuer, audience, lifetime, and signature. Cache signing keys through the library; do not fetch them on every call.

### Entra ID and OIDC

For Microsoft Entra ID, register an application for the MCP server, expose an API scope, and let clients request a token for that scope and this server's audience. Configure JWT bearer with the tenant's authority and the application's audience; keep the client secret or certificate in a secret store. The [JWT](/csharp/aspnet-core/authentication/jwt) and [OpenID Connect](/csharp/aspnet-core/authentication/openid-connect) pages cover token validation and app registration in more detail.

### Authorization policies and the MCP endpoint

Protect the whole endpoint with a policy and add middleware explicitly when you need a known order:

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("McpClient", policy => policy
        .RequireAuthenticatedUser()
        .RequireClaim("scope", "mcp:tools"))
    .AddPolicy("CanRestock", policy => policy.RequireRole("admin"));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapMcp("/mcp").RequireAuthorization("McpClient");
```

A request without a token gets **401 Unauthorized** with a `WWW-Authenticate` challenge. A valid token without the required scope gets **403 Forbidden**. The MCP endpoint policy checks access to the server; it does not decide which individual tools a caller may use. That is the next layer.

### Per-tool authorization

Install the SDK's authorization filters and decorate tools, resources, or prompts with the standard ASP.NET Core authorization attributes:

```csharp
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .AddAuthorizationFilters()
    .WithToolsFromAssembly();

[McpServerToolType]
public sealed class SecureProductTools
{
    [McpServerTool(Name = "restock_product")]
    [Description("Add stock to a product. Requires the admin role.")]
    [Authorize(Policy = "CanRestock")]
    public string RestockProduct(
        ClaimsPrincipal user,
        [Description("Exact product SKU.")] string sku,
        [Description("Units to add.")] int quantity) =>
        $"Admin {user.Identity?.Name} added {quantity} units to {sku}.";
}
```

`AddAuthorizationFilters()` evaluates the attributes during `tools/list` and `tools/call`:

- On a list operation, tools the caller cannot use are removed from the result. A viewer does not see `restock_product`.
- On a direct call, an unauthorized tool returns a JSON-RPC error; it is not executed.
- `[Authorize]` requires an authenticated caller; `[Authorize(Roles = "admin")]` and `[Authorize(Policy = "...")]` add role or policy requirements; `[AllowAnonymous]` opts a tool out of authorization metadata.
- The same attributes apply to resources and prompts.

The authorization decision belongs on the server. A tool argument such as `tenantId` is untrusted input from the model; derive the tenant from the authenticated `ClaimsPrincipal` instead, and scope every query to it.

### Claims and the tenant boundary

A tool method can take `ClaimsPrincipal` as a parameter. The SDK supplies the authenticated caller and omits the parameter from the generated input schema:

```csharp
[McpServerTool(Name = "whoami")]
[Description("Return the authenticated caller's name and role.")]
public string WhoAmI(ClaimsPrincipal user) =>
    $"{user.Identity?.Name ?? "anonymous"} ({user.FindFirst("role")?.Value ?? "no role"})";
```

Map the caller to a tenant or account on the server, check that the caller may use the requested tool, and use the same tenant id in the query, cache key, and audit record. Do not trust a tenant id, price, or permission passed in the model's arguments.

`IHttpContextAccessor` works on Streamable HTTP, where every tool call has its own request. On legacy SSE, the `HttpContext` belongs to the long-lived `GET /sse` connection, so headers and claims can be stale after a token refresh. Prefer the injected `ClaimsPrincipal`; use `IHttpContextAccessor` only for request metadata that must be HTTP-specific.

### Tokens the server uses downstream

A token presented by the caller authenticates the caller to this MCP server. If the server then calls another API, use a separately obtained downstream credential from configuration or a secret store, or a token-exchange flow appropriate to your identity provider. Do not forward the incoming token to unrelated services, and do not put downstream secrets in tool parameters, logs, or resource contents.

## Full protected server sample

The sample below is a complete, runnable protected server:

- JWT bearer validation with issuer, audience, signature, lifetime, and `MapInboundClaims = false`.
- OAuth protected resource metadata via `.AddMcp(...)`.
- A `McpClient` policy that requires the `mcp:tools` scope on `/mcp`.
- `AddAuthorizationFilters()` with a viewer and an admin role. Viewers see two tools; admins also see `restock_product`.
- `ClaimsPrincipal` injection in every tool.
- A development-only `/auth/dev-token` endpoint that signs tokens for local testing. Remove it in a real deployment and use your identity provider.

It uses these packages:

| Package | Version |
| --- | --- |
| ModelContextProtocol.AspNetCore | 2.5.0 |
| Microsoft.AspNetCore.Authentication.JwtBearer | 11.0.1 |
| System.IdentityModel.Tokens.Jwt | 8.26.0 |

Save it as `mcp-auth-server.cs` and run `dotnet run mcp-auth-server.cs`. It listens on `http://127.0.0.1:5191`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:package ModelContextProtocol.AspNetCore@2.5.0
#:package Microsoft.AspNetCore.Authentication.JwtBearer@11.0.1
#:package System.IdentityModel.Tokens.Jwt@8.26.0

using System.ComponentModel;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// PublishAot=false keeps reflection-based MCP schema generation working in a file-based app.
// A JWT-protected MCP server with resource metadata, authorization filters, and per-user tools.
// Save as mcp-auth-server.cs and run: dotnet run mcp-auth-server.cs
// The /auth/dev-token endpoint is for local testing only. Remove it when a real identity provider issues tokens.

const string serverUrl = "http://127.0.0.1:5191";
const string issuer = "https://issuer.local";
const string signingKey = "billing-mcp-dev-signing-key-at-least-32-bytes";
var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(serverUrl);
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddAuthentication(options =>
{
    options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = issuer,
        ValidateAudience = true,
        ValidAudience = serverUrl,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = securityKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(5),
        NameClaimType = "name",
        RoleClaimType = "role"
    };
})
.AddMcp(options =>
{
    options.ResourceMetadata = new ProtectedResourceMetadata
    {
        ResourceDocumentation = "https://example.com/billing-mcp",
        AuthorizationServers = { issuer },
        ScopesSupported = ["mcp:tools"]
    };
});

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("McpClient", policy => policy
        .RequireAuthenticatedUser()
        .RequireClaim("scope", "mcp:tools"))
    .AddPolicy("CanRestock", policy => policy.RequireRole("admin"));

builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation { Name = "BillingMcp", Version = "1.0.0" };
})
.WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
.AddAuthorizationFilters()
.WithTools<SecureProductTools>();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPost("/auth/dev-token", (DevTokenRequest request) =>
{
    var role = request.Username == "ada" ? "admin" : "viewer";
    var token = new JwtSecurityToken(
        issuer,
        serverUrl,
        [
            new Claim(JwtRegisteredClaimNames.Sub, request.Username),
            new Claim("name", request.Username),
            new Claim("role", role),
            new Claim("scope", "mcp:tools")
        ],
        expires: DateTime.UtcNow.AddMinutes(30),
        signingCredentials: new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256));
    return Results.Ok(new DevTokenResponse(new JwtSecurityTokenHandler().WriteToken(token)));
}).AllowAnonymous();

app.MapMcp("/mcp").RequireAuthorization("McpClient");
app.Run();

sealed record DevTokenRequest(string Username);
sealed record DevTokenResponse(string Token);

[McpServerToolType]
public sealed class SecureProductTools
{
    [McpServerTool(Name = "whoami")]
    [Description("Return the authenticated caller's name and role.")]
    public string WhoAmI(ClaimsPrincipal user) =>
        $"{user.Identity?.Name ?? "anonymous"} ({user.FindFirst("role")?.Value ?? "no role"})";

    [McpServerTool(Name = "search_products")]
    [Description("Search the product catalogue.")]
    public string SearchProducts(
        ClaimsPrincipal user,
        [Description("Keyword to match against SKU or name.")] string query = "") =>
        $"Caller {user.Identity?.Name}: KBD-001 Wireless Mechanical Keyboard matches '{query}'.";

    [McpServerTool(Name = "restock_product")]
    [Description("Add stock to a product. Requires the admin role.")]
    [Authorize(Policy = "CanRestock")]
    public string RestockProduct(
        ClaimsPrincipal user,
        [Description("Exact product SKU.")] string sku,
        [Description("Units to add.")] int quantity) =>
        $"Admin {user.Identity?.Name} added {quantity} units to {sku}.";
}
```

## Testing the protected server

Fetch a token for an admin and call `whoami` through MCP Inspector's CLI:

```bash
TOKEN=$(curl -s -X POST http://127.0.0.1:5191/auth/dev-token \
  -H 'Content-Type: application/json' -d '{"username":"ada"}' \
  | python3 -c "import sys,json; print(json.load(sys.stdin)['token'])")

npx @modelcontextprotocol/inspector --cli --transport http \
  --server-url http://127.0.0.1:5191/mcp \
  --header "Authorization: Bearer $TOKEN" \
  --method tools/call --tool-name whoami
```

The result is `ada (admin)`. With `{"username":"bob"}` the result is `bob (viewer)`; `tools/list` for Bob shows only `whoami` and `search_products`, and a direct call to `restock_product` returns a not-found error. Without the header, the endpoint returns `401 Unauthorized`. The [testing page](/csharp/mcp/testing) covers the Inspector web UI header field and the full token workflow.

## Related

- [MCP overview](/csharp/mcp/overview)
- [Hosting an MCP server](/csharp/mcp/hosting)
- [Testing an MCP server](/csharp/mcp/testing)
- [Choosing a scheme](/csharp/aspnet-core/authentication/choosing-a-scheme)
- [JWT](/csharp/aspnet-core/authentication/jwt)
- [Authorization](/csharp/aspnet-core/authorization/overview)

---

**Next:** [Testing an MCP Server](/csharp/mcp/testing)
