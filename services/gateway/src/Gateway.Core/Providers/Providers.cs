using Gateway.Core.Chat;

namespace Gateway.Core.Providers;

/// <summary>What a provider receives: messages that have already been redacted.</summary>
public sealed record ProviderRequest(string? Model, IReadOnlyList<ChatMessage> Messages, int MaxOutputTokens);

public sealed record ProviderCompletion(string Model, string Content, TokenUsage Usage);

public interface ILlmProvider
{
    /// <summary>Short, stable name used in logs and audit events, e.g. "mock".</summary>
    string Name { get; }

    Task<ProviderCompletion> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken);
}
