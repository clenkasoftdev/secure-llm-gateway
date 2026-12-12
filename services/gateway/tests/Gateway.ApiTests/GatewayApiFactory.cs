using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Gateway.Core.Guardrails;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using Gateway.Infrastructure.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Gateway.ApiTests;


/// <summary>
/// Hosts the real gateway in memory with the real Mock provider. Only the guardrails
/// service is replaced, by <see cref="FakeGuardrails"/>, and all logs are captured.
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

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Not "Development": tests must see the same error handling production clients see
        // (no developer exception page, bad-request handling as in production).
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
            }));

        // Capture everything, down to Trace, so the privacy test covers framework logs too.
        builder.ConfigureLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(Logs);
        });

        // Swap only the guardrails client. Everything else (validation, JSON options,
        // problem details, Mock provider, options validation) is the production wiring.
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGuardrailsClient>();
            services.AddSingleton<IGuardrailsClient>(Guardrails);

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
internal enum GuardrailsMode
{
    RedactEmails,
    BlockInjection,
    Unavailable,
}

/// <summary>
/// Minimal stand-in for the guardrails service. Implements the contract's key semantics:
/// e-mail addresses are redacted, and the same address gets the same placeholder across
/// all segments of one call. Findings report type and count only.
/// </summary>
internal sealed partial class FakeGuardrails : IGuardrailsClient
{
    // Mutable, and shared by all tests of a class via IClassFixture. Safe because xUnit runs
    // the tests WITHIN a class sequentially; each test sets the mode it needs first.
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
        // One placeholder map for the whole call, so numbering is consistent across segments.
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

    // Source-generated regex: compiled at build time, no runtime regex construction.
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();
}

/// <summary>
/// Collects every log entry: the formatted message, every structured value, and the exception.
/// Structured values matter: a value can be logged as a property without appearing in the
/// formatted text, and it would still end up in a log backend.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    // Concurrent: the app logs from request threads while the test reads.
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
