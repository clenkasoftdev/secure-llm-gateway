using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Gateway.Api.Networking;

/// <summary>
/// Real client addresses behind a reverse proxy. The per-IP rate limit for unauthenticated requests
/// (RateLimitingSetup) needs the client's address; behind a proxy, the connection comes from the
/// proxy, and the client's address is in <c>X-Forwarded-For</c>.
/// </summary>
public static class ForwardedHeadersSetup
{
    /// <summary>Configuration key: the networks (CIDR) the trusted proxies send from.</summary>
    public const string KnownNetworksKey = "ForwardedHeaders:KnownNetworks";

    /// <summary>
    /// Trusts <c>X-Forwarded-For</c> only from the configured networks. Without configuration only
    /// loopback is trusted (the framework's default), so a client that connects directly cannot
    /// claim another address. In Azure the networks are the Container Apps subnet, where the
    /// environment's ingress proxy runs.
    /// </summary>
    public static IServiceCollection AddGatewayForwardedHeaders(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                // Only the client address. No X-Forwarded-Proto or -Host: the gateway builds no URLs
                // and sets no cookies, so nothing would use them; fewer trusted headers, less to spoof.
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;

                // Exactly one proxy hop: take the LAST address in X-Forwarded-For, the one our proxy
                // added. Addresses a client wrote into the header itself come before it and are ignored.
                options.ForwardLimit = 1;

                foreach (var entry in configuration.GetSection(KnownNetworksKey).Get<string[]>() ?? [])
                {
                    if (!System.Net.IPNetwork.TryParse(entry, out var network))
                    {
                        throw new OptionsValidationException(
                            KnownNetworksKey,
                            typeof(ForwardedHeadersOptions),
                            [$"'{entry}' in {KnownNetworksKey} is not a network in CIDR notation, e.g. 10.20.0.0/24."]);
                    }

                    options.KnownIPNetworks.Add(network);
                }
            })
            // Invalid configuration stops the app at startup, not at the first request.
            .ValidateOnStart();

        return services;
    }
}
