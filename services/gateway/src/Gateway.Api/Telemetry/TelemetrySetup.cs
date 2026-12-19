using System.Diagnostics;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Gateway.Core.Telemetry;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Gateway.Api.Telemetry;

/// <summary>
/// OpenTelemetry for the gateway (ADR-0016): traces, metrics and logs, one exporter chosen at startup.
/// <list type="bullet">
/// <item>APPLICATIONINSIGHTS_CONNECTION_STRING set: Azure Monitor, authenticated with the app's managed
/// identity (AZURE_CLIENT_ID). Application Insights accepts Entra ID only; the connection string is an
/// address, not a credential.</item>
/// <item>Otherwise OTEL_EXPORTER_OTLP_ENDPOINT set: OTLP (docker compose, home lab).</item>
/// <item>Neither: no exporter. Spans and metrics exist in the process, nothing is sent anywhere.</item>
/// </list>
/// </summary>
internal static class TelemetrySetup
{
    public const string ServiceName = "gateway";

    public static WebApplicationBuilder AddGatewayTelemetry(this WebApplicationBuilder builder)
    {
        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName, serviceNamespace: "secure-llm-gateway"))
            .WithTracing(tracing => tracing
                .AddSource(GatewayTelemetry.Name)
                .AddAspNetCoreInstrumentation(options =>
                {
                    // The platform's probes would otherwise produce a span every few seconds.
                    options.Filter = context => !IsProbe(context.Request.Path);

                    // Exception messages never reach a span: by type only (ADR-0004). Recording the
                    // exception as an event is off by default; this also replaces the status text.
                    options.EnrichWithException = (activity, exception) =>
                        activity.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
                })
                .AddHttpClientInstrumentation(options =>
                    options.EnrichWithException = (activity, exception) =>
                        activity.SetStatus(ActivityStatusCode.Error, exception.GetType().Name)))
            .WithMetrics(metrics => metrics
                .AddMeter(GatewayTelemetry.Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                // .NET's built-in runtime metrics (GC, thread pool, exceptions): no extra package.
                .AddMeter("System.Runtime"))
            .WithLogging(
                configureBuilder: null,
                configureOptions: options =>
                {
                    // The existing log calls carry metadata only; their trace ID links them to the trace.
                    options.IncludeFormattedMessage = true;
                    options.IncludeScopes = false;
                });

        var appInsights = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        if (!string.IsNullOrWhiteSpace(appInsights))
        {
            // User-assigned identity: its client ID must be given, or the credential would look for
            // a system-assigned identity the app does not have.
            var clientId = builder.Configuration["AZURE_CLIENT_ID"];
            if (string.IsNullOrWhiteSpace(clientId))
            {
                throw new InvalidOperationException(
                    "APPLICATIONINSIGHTS_CONNECTION_STRING is set, but AZURE_CLIENT_ID (the managed identity) is not.");
            }

            otel.UseAzureMonitorExporter(options =>
            {
                options.ConnectionString = appInsights;
                options.Credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));

                // Live Metrics streams per-request data continuously; not needed here.
                options.EnableLiveMetrics = false;
            });
        }
        else if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            // Endpoint, protocol and headers come from the standard OTEL_EXPORTER_OTLP_* variables.
            otel.UseOtlpExporter();
        }

        return builder;
    }

    private static bool IsProbe(PathString path) =>
        path.StartsWithSegments("/healthz", StringComparison.Ordinal)
        || path.StartsWithSegments("/readyz", StringComparison.Ordinal);
}
