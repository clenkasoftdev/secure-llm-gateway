using System.Text.Json;
using System.Text.Json.Serialization;
using Gateway.Api.Chat;
using Gateway.Core.Chat;
using Gateway.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Gateway.Api.Authentication;
using Gateway.Api.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Secrets mounted as files (compose: .secrets/gateway; later Container Apps / Kubernetes secret
// volumes). Each file is one value: file name = configuration key with "__" as separator,
// content = value. Files instead of environment variables because `docker inspect` and process
// listings show environment variables. Optional: outside containers the folder does not exist,
// and user secrets are used instead. Added last, so mounted secrets win over everything else.
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true);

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

var app = builder.Build();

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
