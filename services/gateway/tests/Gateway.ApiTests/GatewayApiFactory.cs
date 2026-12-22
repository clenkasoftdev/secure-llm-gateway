using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Gateway.Core.Audit;
using Gateway.Core.Guardrails;
using Gateway.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Gateway.ApiTests;

/// <summary>
/// Hosts the real gateway in memory with the real Mock provider. Only the guardrails
/// service is replaced, by <see cref="FakeGuardrails"/>; all logs, spans and metrics are captured.
/// </summary>
public sealed class GatewayApiFactory : WebApplicationFactory<Program>
{
    // Test-only credentials. The pepper and key exist only in this file; production keys are
    // generated with tools/new-api-key.cs and their pepper lives in a secret store.
    public const string ClientId = "test-client";
    public const string KeyId = "0123456789abcdef";
    public const string Secret = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE";
    public const string ApiKey = $"slg_{KeyId}.{Secret}";
    private const string Pepper = "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=";

    internal FakeGuardrails Guardrails { get; } = new();

    internal CapturingLoggerProvider Logs { get; } = new();

    internal RecordingAuditSink Audit { get; } = new();

    // Spans and metrics, exported in memory. The listeners behind them are process-wide, so these
    // also receive telemetry from other test classes running in parallel: filter by trace ID.
    internal LockedCollection<Activity> Spans { get; } = new();

    internal LockedCollection<MetricSnapshot> Metrics { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // One valid key, configured exactly as in production: key ID, client ID, HMAC hash.
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Authentication:ApiKeys:Pepper"] = Pepper,
                ["Authentication:ApiKeys:Keys:0:KeyId"] = KeyId,
                ["Authentication:ApiKeys:Keys:0:ClientId"] = ClientId,
                ["Authentication:ApiKeys:Keys:0:SecretHash"] =
                    Convert.ToHexStringLower(ApiKeyHasher.Hash(Convert.FromBase64String(Pepper), Secret)),

                // Entra ID enabled, so both schemes are active in every API test.
                ["Authentication:EntraId:TenantId"] = TestTokens.TenantId,
                ["Authentication:EntraId:Audience"] = TestTokens.Audience,

                // Effectively unlimited, so test classes that send many requests are not throttled.
                // RateLimitingTests sets its own low limits.
                ["RateLimiting:Clients:TokenLimit"] = "10000",
                ["RateLimiting:Anonymous:TokenLimit"] = "10000",

                // Large enough that no other test class ever hits it; BudgetTests sets its own limits.
                ["Budgets:DailyTokenLimit"] = "100000000",
            }));
        builder.ConfigureLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(Logs);
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGuardrailsClient>();
            services.AddSingleton<IGuardrailsClient>(Guardrails);

            // Record audit events as objects, so tests can assert on each field.
            services.RemoveAll<IAuditSink>();
            services.AddSingleton<IAuditSink>(Audit);

            // In addition to whatever TelemetrySetup configured (in tests: no exporter at all).
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(Spans));
            services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddInMemoryExporter(Metrics));

            // Trust the test signing key instead of downloading the tenant's metadata. With a static
            // Configuration set, the handler makes no network call; all other validation (issuer,
            // audience, lifetime, algorithm, role) runs exactly as configured in production.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var metadata = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                metadata.SigningKeys.Add(TestTokens.SigningKey);
                options.Configuration = metadata;
            });
        });
    }
}

/// <summary>Client creation helpers.</summary>
public static class GatewayApiFactoryExtensions
{
    /// <summary>A client that sends the valid test API key on every request.</summary>
    public static HttpClient CreateAuthenticatedClient(this WebApplicationFactory<Program> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GatewayApiFactory.ApiKey);
        return client;
    }
}

/// <summary>Keeps every audit event in memory for assertions.</summary>
internal sealed class RecordingAuditSink : IAuditSink
{
    private readonly ConcurrentQueue<AuditEvent> _events = new();

    public IReadOnlyCollection<AuditEvent> Events => _events;

    public void Write(AuditEvent auditEvent) => _events.Enqueue(auditEvent);
}

internal enum GuardrailsMode
{
    RedactEmails,
    BlockInjection,
    Unavailable,
}

/// <summary>Minimal stand-in for the guardrails service: redacts e-mail addresses with consistent numbering.</summary>
internal sealed partial class FakeGuardrails : IGuardrailsClient
{
    public GuardrailsMode Mode { get; set; } = GuardrailsMode.RedactEmails;

    public Task<InspectionResult> InspectAsync(
        InspectionDirection direction,
        IReadOnlyList<string> segments,
        CancellationToken cancellationToken)
    {
        InspectionResult result = Mode switch
        {
            GuardrailsMode.BlockInjection => new InspectionResult.Blocked(
                ["PROMPT_INJECTION_SUSPECTED"], [new Finding("PROMPT_INJECTION", 1)]),
            GuardrailsMode.Unavailable => new InspectionResult.Unavailable("timeout"),
            _ => RedactEmails(segments),
        };
        return Task.FromResult(result);
    }

    private static InspectionResult.Allowed RedactEmails(IReadOnlyList<string> segments)
    {
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = 0;
        var redacted = segments
            .Select(s => EmailPattern().Replace(s, m =>
            {
                count++;
                if (!placeholders.TryGetValue(m.Value, out var placeholder))
                {
                    placeholder = $"<EMAIL_{placeholders.Count + 1}>";
                    placeholders[m.Value] = placeholder;
                }

                return placeholder;
            }))
            .ToArray();

        Finding[] findings = count > 0 ? [new Finding("EMAIL", count)] : [];
        return new InspectionResult.Allowed(redacted, findings);
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();
}

/// <summary>Collects every log line (message, structured values and exception) for privacy assertions.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                : string.Empty;
            entries.Enqueue($"{formatter(state, exception)} {values} {exception}");
        }
    }
}

/// <summary>
/// A thread-safe <see cref="ICollection{T}"/> for the in-memory exporters, which add from the threads
/// that end spans; enumeration works on a snapshot.
/// </summary>
internal sealed class LockedCollection<T> : ICollection<T>
{
    private readonly List<T> _items = [];
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _items.Count;
            }
        }
    }

    public bool IsReadOnly => false;

    public void Add(T item)
    {
        lock (_lock)
        {
            _items.Add(item);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
        }
    }

    public bool Contains(T item)
    {
        lock (_lock)
        {
            return _items.Contains(item);
        }
    }

    public void CopyTo(T[] array, int arrayIndex)
    {
        lock (_lock)
        {
            _items.CopyTo(array, arrayIndex);
        }
    }

    public bool Remove(T item)
    {
        lock (_lock)
        {
            return _items.Remove(item);
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        T[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _items];
        }

        return ((IEnumerable<T>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
