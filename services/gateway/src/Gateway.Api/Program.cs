using System.Text.Json;
using System.Text.Json.Serialization;
using Gateway.Api.Authentication;
using Gateway.Api.Chat;
using Gateway.Api.Configuration;
using Gateway.Api.Networking;
using Gateway.Api.RateLimiting;
using Gateway.Api.Telemetry;
using Gateway.Core.Chat;
using Gateway.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

// Secrets mounted as files in /run/secrets (compose: .secrets/gateway; Azure: Key Vault references).
// File name = configuration key with "--" as separator, content = value (see MountedSecrets).
// Files instead of environment variables because `docker inspect`, process listings and crash
// dumps show environment variables. Added last, so mounted secrets win over everything else.
builder.Configuration.AddMountedSecrets();

builder.WebHost.ConfigureKestrel(kestrel =>
{
    // Don't advertise the server software; it only helps attackers pick exploits.
    kestrel.AddServerHeader = false;

    // Reject oversized bodies before they are read into memory. The validator enforces the
    // content limits precisely; this is the cheap outer bound against memory exhaustion.
    kestrel.Limits.MaxRequestBodySize = 1 * 1024 * 1024; // 1 MiB
});

builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;

    // Reject unknown fields: a typo like "max_token" must fail loudly with 400, not be silently
    // ignored so the client believes a limit is in place when it is not.
    json.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});

// Every error response, including unhandled exceptions and empty 4xx/5xx, becomes RFC 9457
// problem details. Outside Development no stack traces or exception messages reach the client.
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
builder.Services.AddGatewayInfrastructure(builder.Configuration);
builder.Services.AddScoped<ChatService>();

builder.Services.AddGatewayAuthentication(builder.Configuration);
builder.Services.AddGatewayRateLimiting(builder.Configuration);
builder.Services.AddGatewayForwardedHeaders();

// Traces, metrics and logs via OpenTelemetry. Exports only if a destination is configured
// (Azure Monitor or an OTLP endpoint); otherwise nothing leaves the process (TelemetrySetup).
builder.AddGatewayTelemetry();

var app = builder.Build();

// First: everything after it, including the per-IP rate limit and the logs, sees the client's
// address instead of the proxy's (only from trusted proxies, see ForwardedHeadersSetup).
app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
// Order matters: authenticate first (so the limiter knows the client), then rate-limit, then authorize.
// Limiting BEFORE authorization means requests with wrong credentials are throttled as well.
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// Liveness: the process responds. Readiness: registered checks pass.
// Readiness deliberately does NOT depend on guardrails. If it did, a guardrails outage would pull
// every gateway replica out of the load balancer, and clients would get connection errors instead
// of a clear 503 problem response. The outage is handled per request: fail closed, 503.
// Probes are called by the platform (load balancer, orchestrator) without credentials.
app.MapHealthChecks("/healthz", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/readyz").AllowAnonymous();

app.MapChatEndpoints();

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point; public so that WebApplicationFactory can host the app in tests.</summary>
public partial class Program;
