using McpGateway;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Protocol;

// By default Npgsql splits SQL on ';' and runs every part. Off, the text goes to PostgreSQL as is,
// and the extended protocol rejects more than one statement. Must run before Npgsql is first used.
AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);

var builder = WebApplication.CreateBuilder(args);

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

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<QueryDatabaseTool>()
    .WithRequestFilters(filters =>
    {
        // Our own filters instead of [Authorize]: the SDK's check runs before ordinary filters, so an
        // audit filter would never see its denials, and an attribute cannot see the environment argument.
        filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        {
            var policy = context.Services!.GetRequiredService<AccessPolicy>();
            var result = await next(context, cancellationToken);
            result.Tools = [.. result.Tools.Where(tool => policy.EnvironmentsFor(context.User, tool.Name).Length > 0)];
            return result;
        });
        filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            var policy = context.Services!.GetRequiredService<AccessPolicy>();
            var tool = context.Params?.Name;
            var environment = context.Params?.Arguments?.TryGetValue("environment", out var value) == true
                && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;

            if (policy.IsAllowed(context.User, tool, environment))
                return await next(context, cancellationToken);

            // A tool error, not HTTP 403 insufficient_scope: signing in again would not add the missing role.
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"Access denied: your roles do not allow '{tool}' in '{environment}'." }],
            };
        });
    });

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
