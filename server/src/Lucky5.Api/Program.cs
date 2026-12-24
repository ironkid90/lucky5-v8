using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Lucky5.Api.Observability;
using Lucky5.Api.Middleware;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Infrastructure.Services;
using Lucky5.Realtime;
using Lucky5.Realtime.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables();

builder.Services.AddMemoryCache(); // for rate limiting

// NOTE: Rate limiting disabled for .NET 10 compatibility.
// Re-enable when Microsoft.AspNetCore.RateLimiter has a stable .NET 10/11 build.
// builder.Services.AddRateLimiter(...) ...
// app.UseRateLimiter();

var portValue = Environment.GetEnvironmentVariable("PORT")
    ?? Environment.GetEnvironmentVariable("WEBSITES_PORT")
    ?? "8080";

if (int.TryParse(portValue, out var port))
{
    var loopbackOnly = builder.Configuration.GetValue<bool>("Server:LoopbackOnly");
    builder.WebHost.ConfigureKestrel(options =>
    {
        if (loopbackOnly) options.Listen(IPAddress.Loopback, port);
        else options.ListenAnyIP(port);
    });
}

if (!builder.Environment.IsDevelopment())
{
    builder.Configuration.AddJsonFile("appsettings.Production.json", optional: true, reloadOnChange: true);
}

// Secret environment variables take precedence over the optional production file.
builder.Configuration.AddEnvironmentVariables();
HostedQaConfiguration.Validate(builder.Configuration);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
var signalR = builder.Services.AddSignalR();
var signalRRedis = builder.Configuration.GetConnectionString("SignalR");
if (!string.IsNullOrWhiteSpace(signalRRedis))
{
    signalR.AddStackExchangeRedis(signalRRedis,
        options => options.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("Lucky5"));
}
builder.Services.AddLucky5Realtime();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var allowedOrigins = builder.Configuration["CORS:ALLOWED_ORIGINS"]
            ?? builder.Configuration["CORS__ALLOWED_ORIGINS"];

        if (!string.IsNullOrWhiteSpace(allowedOrigins))
        {
            var origins = allowedOrigins
                .Split(",", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            if (origins.Length > 0)
            {
                policy.WithOrigins(origins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
                return;
            }
        }

        policy.AllowAnyOrigin()
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});
builder.Services.AddLucky5Infrastructure(builder.Configuration);
builder.Services.AddLangfuseObservability(builder.Configuration, builder.Environment);
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter("Lucky5.Cabinet").AddOtlpExporter());

builder.Services.AddHealthChecks()
    .AddCheck("live", () => HealthCheckResult.Healthy("Application is running"));

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        var (status, message) = ex switch
        {
            UnauthorizedAccessException => (HttpStatusCode.Unauthorized, ex.Message),
            KeyNotFoundException => (HttpStatusCode.NotFound, ex.Message),
            InvalidOperationException or ArgumentException => (HttpStatusCode.BadRequest, ex.Message),
            _ => (HttpStatusCode.InternalServerError, "Unexpected server error")
        };

        app.Logger.LogError(
            ex,
            "Unhandled API request failure {Method} {Path} -> {StatusCode} ({TraceId})",
            context.Request.Method,
            context.Request.Path,
            (int)status,
            context.TraceIdentifier);

        if ((context.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.StartsWithSegments("/api/agent", StringComparison.OrdinalIgnoreCase))
            && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
        {
            try
            {
                await using var auditScope = context.RequestServices.CreateAsyncScope();
                var audit = auditScope.ServiceProvider.GetRequiredService<IAdminAuditService>();
                var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "operator";
                await audit.AppendAsync(new AdminAuditWriteDto(actor, context.User.FindFirstValue(ClaimTypes.Role) ?? "unknown",
                    "operator.request", "route", route,
                    Outcome: ex is UnauthorizedAccessException ? "denied" : "failed",
                    Metadata: new Dictionary<string, string> { ["method"] = context.Request.Method, ["status"] = ((int)status).ToString() }),
                    context.RequestAborted);
            }
            catch (Exception auditError)
            {
                app.Logger.LogWarning(auditError, "Could not record an operator request failure ({TraceId})", context.TraceIdentifier);
            }
        }

        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json";

        var payload = ApiResponse<object>.Fail(
            message,
            errors: status == HttpStatusCode.InternalServerError ? [] : [ex.Message],
            traceId: context.TraceIdentifier);

        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
});

app.Use(async (context, next) =>
{
    var authHeader = context.Request.Headers.Authorization.ToString();
    var accessToken = string.Empty;
    if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        accessToken = authHeader[7..].Trim();
    }
    else if (context.Request.Query.TryGetValue("access_token", out var queryToken))
    {
        accessToken = queryToken.ToString();
    }

    if (!string.IsNullOrWhiteSpace(accessToken))
    {
        var tokenService = context.RequestServices.GetRequiredService<ITokenService>();
        var result = await tokenService.ValidateTokenAsync(accessToken, context.RequestAborted);
        if (result.IsValid)
        {
            var accounts = context.RequestServices.GetRequiredService<Lucky5.Application.Interfaces.IDataStore>();
            var account = await accounts.GetUserByIdAsync(result.UserId);
            if (account is not { IsActive: true }
                || !account.Role.Equals(result.Role, StringComparison.OrdinalIgnoreCase)
                || (account.Role.Equals("agent", StringComparison.OrdinalIgnoreCase)
                    && await accounts.GetAgentByUserIdAsync(account.Id) is not { IsActive: true }))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, result.UserId.ToString()),
                new Claim(ClaimTypes.Role, result.Role)
            };
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Lucky5Bearer"));
            context.Items["access_token"] = accessToken;
        }
        else
        {
            var cabinetAuthService = context.RequestServices.GetRequiredService<ICabinetDeviceAuthService>();
            var cabinetDevice = await cabinetAuthService.ValidateAccessTokenAsync(accessToken, context.RequestAborted);
            if (cabinetDevice is not null)
            {
                context.Items["access_token"] = accessToken;
                context.Items["cabinet_device"] = cabinetDevice;
            }
        }
    }

    await next();
});

app.Use(async (context, next) =>
{
    // Content Security Policy — start with report-only in development,
    // enforced in production.
    var isProduction = !app.Environment.IsDevelopment();
    var headerName = isProduction
        ? "Content-Security-Policy"
        : "Content-Security-Policy-Report-Only";

    context.Response.Headers[headerName] =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' https://www.gstatic.com; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "connect-src 'self' ws: wss:; " +
        "img-src 'self' data: blob:; " +
        "font-src 'self' https://fonts.gstatic.com; " +
        "frame-ancestors 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'";

    await next();
});

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (context.Request.Query.ContainsKey("v")
        && (path.StartsWith("/assets_hq/cards/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/assets/images/cards/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/assets/cards/", StringComparison.OrdinalIgnoreCase)))
    {
        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode == StatusCodes.Status200OK)
            {
                context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
            return Task.CompletedTask;
        });
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseRouting();
app.UseCors();
app.UseLangfuseTraceContext();
app.UseMiddleware<SlidingWindowRateLimiterMiddleware>();
app.UseMiddleware<AuditLoggingMiddleware>();
// NOTE: Rate limiting disabled for .NET 10 compatibility - re-enable when stable
// app.UseRateLimiter();
app.MapControllers();
app.MapHub<CarrePokerGameHub>("/CarrePokerGameHub");

app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    // Liveness must not depend on Redis or snapshot storage. Readiness below
    // retains every registered dependency check.
    Predicate = registration => registration.Name == "live"
});
app.MapHealthChecks("/health/ready");
app.MapHealthChecks("/health/simple");
app.MapHealthChecks("/health/fallback");
app.MapGet("/health/version", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var commitSha = Environment.GetEnvironmentVariable("RENDER_GIT_COMMIT")
        ?? Environment.GetEnvironmentVariable("LUCKY5_GIT_SHA")
        ?? Environment.GetEnvironmentVariable("GITHUB_SHA")
        ?? "unknown";
    var profile = Lucky5.Domain.Game.CleanRoom.MachineProfileRegistry.Active;
    return Results.Ok(new
    {
        commit_sha = commitSha,
        server_time_utc = DateTime.UtcNow,
        config_version = profile.Version,
        profile_sha256 = profile.ProfileSha256,
        rng_version = profile.Rng.VersionId,
        paytable_version = profile.PaytableVersion,
        bonus_rule_version = profile.BonusRules.VersionId
    });
}).AllowAnonymous();

app.MapFallbackToFile("index.html");

app.Run();
