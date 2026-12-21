using McpGateway;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using Npgsql;

// By default Npgsql splits SQL on ';' and runs every part. Off, the text goes to PostgreSQL as is,
// and the extended protocol rejects more than one statement. Must run before Npgsql is first used.
AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);

var builder = WebApplication.CreateBuilder(args);

// The secret provider: one file per secret, "Databases__dev__shop__Password" becoming the setting
// "Databases:dev:shop:Password". Nothing else knows where secrets live, so Key Vault can replace this line.
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true);

string Required(string key) => builder.Configuration[key] ?? throw new InvalidOperationException($"Missing setting '{key}'.");
var issuer = Required("Auth:Issuer");
var resource = Required("Auth:Resource");

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.MetadataAddress = Required("Auth:MetadataAddress");
        options.RequireHttpsMetadata = !builder.Configuration.GetValue<bool>("Auth:AllowHttpMetadata");
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = issuer,
            // Only tokens minted for this gateway, not every token the same Keycloak signs.
            ValidAudience = resource,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            // The default is 5 minutes, which would double the life of our 5-minute tokens.
            ClockSkew = TimeSpan.FromSeconds(5),
            NameClaimType = "preferred_username",
            RoleClaimType = "roles",
        };
    })
    .AddMcp(options => options.ResourceMetadata = new()
    {
        Resource = resource,
        AuthorizationServers = { issuer },
        ScopesSupported = ["mcp:tools"],
    });
builder.Services.AddAuthorization();
builder.Services.AddSingleton<AccessPolicy>();
builder.Services.AddSingleton(new AuditLog(NpgsqlDataSource.Create(
    new NpgsqlConnectionStringBuilder(Required("Audit:ConnectionString")) { Password = Required("Audit:Password") })));
builder.Services.AddSingleton(builder.Configuration.GetRequiredSection("Limits").Get<Limits>()!);
builder.Services.AddSingleton<CallLimiter>();
// Azure: register an IFirewall that edits the environment's network security group instead.
builder.Services.AddSingleton<IFirewall, FakeFirewall>();
foreach (var backend in new[] { "loki", "grafana" })
    builder.Services.AddHttpClient(backend, client =>
    {
        var section = builder.Configuration.GetRequiredSection(backend);
        client.BaseAddress = new Uri(section["Url"]!);
        client.Timeout = TimeSpan.FromSeconds(10);
        // Bounds what one call can make the gateway hold in memory.
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        if (section["User"] is { } user)
            client.DefaultRequestHeaders.Authorization = new("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{section["Password"]}")));
    });
builder.Services.AddSingleton<ToolGuard>();
// Parameters are stored in the audit trail, so bound what one request can write there.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<QueryDatabaseTool>()
    .WithTools<LogTools>()
    .WithTools<FirewallTool>()
    // Our own filters instead of [Authorize]: the SDK's check runs before ordinary filters, so the
    // audit would never see its denials, and an attribute cannot see the environment argument.
    .WithRequestFilters(filters => filters
        .AddListToolsFilter(next => (context, cancellationToken) =>
            context.Services!.GetRequiredService<ToolGuard>().ListAsync(next, context, cancellationToken))
        .AddCallToolFilter(next => (context, cancellationToken) =>
            context.Services!.GetRequiredService<ToolGuard>().CallAsync(next, context, cancellationToken)));

var app = builder.Build();

// The MCP spec requires rejecting unexpected Origins (DNS rebinding); the SDK leaves this to the host.
var allowedOrigins = app.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? [];
app.Use(async (context, next) =>
{
    var origin = context.Request.Headers.Origin;
    if (origin.Count > 0 && !allowedOrigins.Contains(origin.ToString(), StringComparer.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});

app.UseAuthentication();
app.UseAuthorization();
app.MapMcp("/mcp").RequireAuthorization();
app.Run();
