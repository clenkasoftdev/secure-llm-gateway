using Gateway.Core.Chat;
using Gateway.Core.Providers;

namespace Gateway.Infrastructure.Providers;

/// <summary>
/// Deterministic provider for local runs and tests (ADR-0006). Echoes the last user message
/// exactly as it arrived — after redaction — so tests can assert what a provider would have seen.
/// Token counts are a simple length-based estimate. It never refuses and never fails: tests that need
/// those cases use their own provider.
/// </summary>
internal sealed class MockProvider : ILlmProvider
{
    public const string ModelName = "mock-echo";
    public const string EchoPrefix = "Echo: ";

    public string Name => "mock";

    public Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var lastUserMessage = request.Messages.LastOrDefault(m => m.Role == ChatRole.User)?.Content ?? string.Empty;
        var content = EchoPrefix + lastUserMessage;

        var inputTokens = request.Messages.Sum(m => EstimateTokens(m.Content));
        var outputTokens = Math.Min(EstimateTokens(content), request.MaxOutputTokens);

        return Task.FromResult<ProviderResult>(new ProviderResult.Completed(
            new ProviderCompletion(ModelName, content, new TokenUsage(inputTokens, outputTokens))));
    }

    /// <summary>Roughly four characters per token, rounded up.</summary>
    internal static int EstimateTokens(string text) => (text.Length + 3) / 4;
}
