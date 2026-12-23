using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Providers.AzureOpenAI;

/// <summary>The "Llm:AzureOpenAI" configuration section (ADR-0017). Only read when Llm:Provider is AzureOpenAI.</summary>
public sealed class AzureOpenAIOptions
{
    public const string SectionName = "Llm:AzureOpenAI";

    /// <summary>The scope that has always been valid for Azure AI services accounts, including Azure OpenAI.</summary>
    public const string CognitiveServicesScope = "https://cognitiveservices.azure.com/.default";

    /// <summary>The account's endpoint as Azure reports it, e.g. https://oai-slg-1234abcd.openai.azure.com/. The adapter appends "openai/v1/".</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>
    /// Client ID of the user-assigned managed identity that calls the model. Defaults to AZURE_CLIENT_ID,
    /// the same identity telemetry uses, so Azure needs one setting, not two.
    /// </summary>
    public string? ManagedIdentityClientId { get; set; }

    /// <summary>
    /// Entra ID scope requested for the token. Microsoft's documentation shows this one and the newer
    /// https://ai.azure.com/.default for the v1 endpoint; a setting, so a change needs no release.
    /// </summary>
    public string TokenScope { get; set; } = CognitiveServicesScope;

    /// <summary>
    /// Reasoning effort sent with every request ("low", "medium", ...); empty sends none. Reasoning tokens
    /// count against the output allowance, so a low effort leaves more of it for the answer.
    /// </summary>
    public string? ReasoningEffort { get; set; } = "low";

    /// <summary>Timeout for one attempt. Generous: a model writing a long answer is slow, not broken.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Timeout for the whole call, retries included. Must be greater than <see cref="AttemptTimeout"/>.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Retries after a throttled (429), failed (5xx) or timed-out attempt; 1 to 5. Each retry can be billed
    /// again. At least one: the resilience library rejects zero, and a single 429 is routine.
    /// </summary>
    public int MaxRetries { get; set; } = 2;
}

/// <summary>Validates <see cref="AzureOpenAIOptions"/> at startup and reports every problem at once.</summary>
internal sealed class AzureOpenAIOptionsValidator : IValidateOptions<AzureOpenAIOptions>
{
    public ValidateOptionsResult Validate(string? name, AzureOpenAIOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        // https only: the bearer token travels with every request.
        if (options.Endpoint is not { IsAbsoluteUri: true, Scheme: "https" })
        {
            failures.Add("Llm:AzureOpenAI:Endpoint must be an absolute https URL.");
        }

        if (!Guid.TryParse(options.ManagedIdentityClientId, out _))
        {
            failures.Add("Llm:AzureOpenAI:ManagedIdentityClientId (or AZURE_CLIENT_ID) must be the managed identity's client ID.");
        }

        if (!Uri.TryCreate(options.TokenScope, UriKind.Absolute, out var scope)
            || scope.Scheme != Uri.UriSchemeHttps
            || !options.TokenScope.EndsWith("/.default", StringComparison.Ordinal))
        {
            failures.Add("Llm:AzureOpenAI:TokenScope must be an https resource URI ending in /.default.");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero || options.AttemptTimeout > TimeSpan.FromMinutes(5))
        {
            failures.Add("Llm:AzureOpenAI:AttemptTimeout must be between 0 and 5 minutes.");
        }

        if (options.TotalTimeout <= options.AttemptTimeout || options.TotalTimeout > TimeSpan.FromMinutes(10))
        {
            failures.Add("Llm:AzureOpenAI:TotalTimeout must be greater than AttemptTimeout and at most 10 minutes.");
        }

        if (options.MaxRetries is < 1 or > 5)
        {
            failures.Add("Llm:AzureOpenAI:MaxRetries must be between 1 and 5.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
