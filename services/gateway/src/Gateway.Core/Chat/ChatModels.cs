using Gateway.Core.Guardrails;

namespace Gateway.Core.Chat;

public enum ChatRole
{
    System,
    User,
    Assistant,
}

public sealed record ChatMessage(ChatRole Role, string Content);

/// <summary>A validated chat request, as accepted by the chat service.</summary>
public sealed record ChatRequest(string? Model, IReadOnlyList<ChatMessage> Messages, int MaxOutputTokens);

public sealed record TokenUsage(int InputTokens, int OutputTokens);

/// <summary>A completion that passed input and output inspection.</summary>
public sealed record ChatCompletion(
    string Model,
    string Content,
    TokenUsage Usage,
    IReadOnlyList<Finding> InputFindings,
    IReadOnlyList<Finding> OutputFindings);
