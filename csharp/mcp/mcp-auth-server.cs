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
