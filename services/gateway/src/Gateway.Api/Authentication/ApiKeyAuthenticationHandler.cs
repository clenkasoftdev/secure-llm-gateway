using System.Security.Claims;
using System.Text.Encodings.Web;
using Gateway.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Gateway.Api.Authentication;

public static class GatewayClaims
{
    /// <summary>The caller's identity, used for rate limits, budgets and audit.</summary>
    public const string ClientId = "client_id";

    public static string? GetClientId(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClientId);
}

public static class ApiKeyDefaults
{
    public const string Scheme = "ApiKey";
}

/// <summary>
/// Authenticates <c>Authorization: Bearer slg_...</c> API keys (ADR-0011).
/// Tokens without the <c>slg_</c> prefix are not API keys: the handler returns NoResult, so a
/// second scheme (Entra ID JWT, task 3) can handle them instead of the request failing here.
/// </summary>
internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyValidator validator) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string BearerPrefix = "Bearer ";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (header is null || !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var token = header[BearerPrefix.Length..].Trim();
        if (!ApiKeyFormat.LooksLikeApiKey(token))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var clientId = validator.Validate(token);
        if (clientId is null)
        {
            // The framework logs this message. It must never contain the presented key, and it
            // deliberately does not say WHY (unknown ID, wrong secret, malformed).
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var identity = new ClaimsIdentity([new Claim(GatewayClaims.ClientId, clientId)], Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // 401 plus the standard header telling the client which scheme to use (RFC 6750).
        // The body is left empty here; UseStatusCodePages turns it into problem details.
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
