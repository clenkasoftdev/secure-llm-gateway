using System.Security.Claims;
using Gateway.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Api.Authentication;

/// <summary>Entra ID settings. JWT authentication is enabled only when TenantId and Audience are set.</summary>
public sealed class EntraIdOptions
{
    public const string SectionName = "Authentication:EntraId";

    public string? TenantId { get; set; }

    /// <summary>The gateway's app registration: its Application ID URI (api://...) or client ID.</summary>
    public string? Audience { get; set; }

    /// <summary>App role a caller must have been granted. Without it, any app in the tenant could get a token.</summary>
    public string RequiredRole { get; set; } = "Gateway.Invoke";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(Audience);
}

public static class GatewaySchemes
{
    /// <summary>Policy scheme: looks at the token and forwards to the API key or the JWT handler.</summary>
    public const string Default = "ApiKeyOrEntraId";
}

internal static class AuthenticationSetup
{
    private const string BearerPrefix = "Bearer ";

    public static IServiceCollection AddGatewayAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EntraIdOptions>().Bind(configuration.GetSection(EntraIdOptions.SectionName));

        // One header for both schemes. A policy scheme does not authenticate anything itself; it only
        // decides, per request, which real scheme handles it. Challenges (401) are forwarded the same way.
        // The JWT scheme is always registered; whether it is USED is decided per request (SelectScheme).
        services
            .AddAuthentication(GatewaySchemes.Default)
            .AddPolicyScheme(GatewaySchemes.Default, "API key or Entra ID token", options =>
                options.ForwardDefaultSelector = SelectScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, configureOptions: null)
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme);

        // Configured through the options system, i.e. LAZILY, when the scheme is first used.
        // Reading configuration eagerly here (during service registration) can miss sources that are
        // added later, such as WebApplicationFactory test settings or Key Vault in Azure.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<EntraIdOptions>>((options, entraId) => ConfigureEntraId(options, entraId.Value));

        // Secure by default: the FALLBACK policy applies to every endpoint that does not say otherwise.
        // A new endpoint added later is protected automatically; only the health probes opt out.
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireClaim(GatewayClaims.ClientId)
                .Build());

        return services;
    }

    // Tokens with the slg_ prefix are API keys; any other bearer token is treated as a JWT.
    // Without Entra ID configured, everything goes to the API key handler, which rejects non-keys.
    private static string SelectScheme(HttpContext context)
    {
        var entraIdConfigured = context.RequestServices.GetRequiredService<IOptions<EntraIdOptions>>().Value.IsConfigured;

        string? header = context.Request.Headers.Authorization;
        var isOtherBearerToken = header is not null
            && header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
            && !ApiKeyFormat.LooksLikeApiKey(header[BearerPrefix.Length..].Trim());

        return isOtherBearerToken && entraIdConfigured ? JwtBearerDefaults.AuthenticationScheme : ApiKeyDefaults.Scheme;
    }

    private static void ConfigureEntraId(JwtBearerOptions options, EntraIdOptions entraId)
    {
        // Not configured: the scheme exists but SelectScheme never routes to it.
        if (!entraId.IsConfigured)
        {
            return;
        }

        // Signing keys and issuer come from the tenant's OpenID Connect metadata
        // (/.well-known/openid-configuration), fetched and cached by the handler.
        options.Authority = $"https://login.microsoftonline.com/{entraId.TenantId}/v2.0";
        options.Audience = entraId.Audience;

        // Keep claim names as they appear in the token ("azp", "roles"). The default remaps them to
        // long WS-Federation URIs, which makes the checks below harder to read and to get right.
        options.MapInboundClaims = false;

        // No reason in the WWW-Authenticate header (e.g. "token expired", "invalid signature"):
        // the same rule as for API keys, rejections never explain themselves.
        options.IncludeErrorDetails = false;

        // Entra ID signs with RS256. Pinning it rejects tokens that try to switch the algorithm
        // ("alg": "none", or HS256 with the public key used as an HMAC secret).
        options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var principal = context.Principal!;

                // The calling APPLICATION: "azp" in v2 tokens, "appid" in v1 tokens.
                var clientId = principal.FindFirstValue("azp") ?? principal.FindFirstValue("appid");

                // A valid signature only proves the token came from the tenant. The app role proves an
                // administrator granted THIS caller access to the gateway.
                if (clientId is null || !principal.HasClaim("roles", entraId.RequiredRole))
                {
                    context.Fail("Token is not authorised for this gateway.");
                    return Task.CompletedTask;
                }

                ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(GatewayClaims.ClientId, clientId));
                return Task.CompletedTask;
            },
        };
    }
}
