using Gateway.Core.Routing;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Providers;

/// <summary>Which provider the gateway uses. Chosen once at startup (ADR-0006, ADR-0017).</summary>
public enum LlmProviderKind
{
    /// <summary>Deterministic echo for local runs and tests (ADR-0006). The default everywhere but Azure.</summary>
    Mock,

    /// <summary>Azure OpenAI with managed identity (ADR-0017). Needs the Llm:AzureOpenAI section.</summary>
    AzureOpenAI,
}

/// <summary>The "Llm" configuration section.</summary>
public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    /// <summary>Public model names clients may send are at most this long (the API validates requests against it too).</summary>
    public const int MaxAliasLength = 100;

    public LlmProviderKind Provider { get; set; } = LlmProviderKind.Mock;

    /// <summary>
    /// Public alias → provider-side model or deployment name, e.g. "default": "chat".
    /// Must contain <see cref="ModelCatalog.DefaultAlias"/>.
    /// </summary>
    public Dictionary<string, string> Models { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Validates <see cref="LlmOptions"/> at startup: a broken model catalog stops the app instead of
/// turning every request into an error. Collects all problems at once, so one deployment attempt shows
/// everything that needs fixing.
/// </summary>
internal sealed class LlmOptionsValidator : IValidateOptions<LlmOptions>
{
    public ValidateOptionsResult Validate(string? name, LlmOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (!Enum.IsDefined(options.Provider))
        {
            failures.Add($"Llm:Provider '{options.Provider}' is not a supported provider.");
        }

        if (!options.Models.ContainsKey(ModelCatalog.DefaultAlias))
        {
            failures.Add($"Llm:Models needs an entry named '{ModelCatalog.DefaultAlias}'.");
        }

        foreach (var (alias, model) in options.Models)
        {
            if (string.IsNullOrWhiteSpace(alias) || alias.Length > LlmOptions.MaxAliasLength)
            {
                failures.Add($"Llm:Models has an alias that is empty or longer than {LlmOptions.MaxAliasLength} characters.");
            }

            if (string.IsNullOrWhiteSpace(model))
            {
                failures.Add($"Llm:Models:{alias} names no model.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
