using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Threading.RateLimiting;
using Gateway.Api.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Gateway.Api.RateLimiting;

/// <summary>Token bucket settings: up to <see cref="TokenLimit"/> requests at once, refilled steadily.</summary>
public sealed class TokenBucketSettings
{
    /// <summary>Bucket size: the largest burst allowed.</summary>
    [Range(1, 100_000)]
    public int TokenLimit { get; set; }

    /// <summary>Tokens added every <see cref="ReplenishmentPeriod"/>: the sustained rate.</summary>
    [Range(1, 100_000)]
    public int TokensPerPeriod { get; set; }

    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan ReplenishmentPeriod { get; set; }
}

public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Per authenticated client (API key or Entra ID app).</summary>
    [Required]
    public TokenBucketSettings Clients { get; set; } = new() { TokenLimit = 20, TokensPerPeriod = 5, ReplenishmentPeriod = TimeSpan.FromSeconds(10) };

    /// <summary>Per IP address for requests without valid credentials: stricter, it throttles key guessing.</summary>
    [Required]
    public TokenBucketSettings Anonymous { get; set; } = new() { TokenLimit = 10, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromSeconds(10) };
}

internal static partial class RateLimitingSetup
{
    public const string ChatPolicy = "chat";
    public const string RateLimitedProblemType = "urn:secure-llm-gateway:problem:rate-limited";

    public static IServiceCollection AddGatewayRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        // ValidateDataAnnotations does not descend into nested objects, so each bucket is checked explicitly.
        services.AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .Validate(o => IsValid(o.Clients) && IsValid(o.Anonymous), "RateLimiting: every bucket needs TokenLimit, TokensPerPeriod and ReplenishmentPeriod within range.")
            .ValidateOnStart();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = OnRejectedAsync;
            limiter.AddPolicy(ChatPolicy, Partition);
        });

        return services;
    }

    // Called per request. The partition KEY decides which bucket a request draws from; the factory
    // creates that bucket the first time a key is seen. Settings are read from options here (lazily),
    // not captured at registration, so configuration added late is honoured.
    private static RateLimitPartition<string> Partition(HttpContext context)
    {
        var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        var clientId = context.User.GetClientId();

        // Authenticated: one bucket per client, whichever scheme it used.
        // Not authenticated: one bucket per IP address. The limiter runs BEFORE authorization, so a
        // caller guessing keys is throttled too, not just turned away with 401.
        // Behind a reverse proxy the remote address is the proxy's; forwarded headers must be
        // configured for this to mean "per caller" (done with the infrastructure, milestone v0.7.0).
        return clientId is not null
            ? TokenBucket($"client:{clientId}", settings.Clients)
            : TokenBucket($"anonymous:{context.Connection.RemoteIpAddress}", settings.Anonymous);
    }

    private static RateLimitPartition<string> TokenBucket(string key, TokenBucketSettings settings) =>
        RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = settings.TokenLimit,
            TokensPerPeriod = settings.TokensPerPeriod,
            ReplenishmentPeriod = settings.ReplenishmentPeriod,

            // No waiting room: a rejected request returns immediately instead of holding a connection.
            QueueLimit = 0,
            AutoReplenishment = true,
        });

    private static async ValueTask OnRejectedAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var http = context.HttpContext;
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RateLimitingSetup));

        // Retry-After (RFC 9110) tells well-behaved clients exactly when a token will be available.
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        LogRateLimited(logger, http.User.GetClientId() ?? "anonymous");

        await TypedResults.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            type: RateLimitedProblemType,
            title: "Rate limit exceeded").ExecuteAsync(http).ConfigureAwait(false);
    }

    private static bool IsValid(TokenBucketSettings bucket) =>
        Validator.TryValidateObject(bucket, new ValidationContext(bucket), null, validateAllProperties: true);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning, Message = "Rate limit exceeded for {ClientId}")]
    private static partial void LogRateLimited(ILogger logger, string clientId);
}
