namespace Gateway.Api.Chat;

// Public wire format of POST /v1/chat (snake_case JSON). Request fields are nullable so that
// missing values reach the validator and produce a 400 with a clear message.

internal sealed record ChatRequestDto(string? Model, IReadOnlyList<ChatMessageDto>? Messages, int? MaxTokens);

internal sealed record ChatMessageDto(string? Role, string? Content);

internal sealed record ChatResponseDto(
    string Id,
    string Model,
    ChatMessageDto Message,
    UsageDto Usage,
    GuardrailsSummaryDto Guardrails);

internal sealed record UsageDto(int InputTokens, int OutputTokens);

/// <summary>Finding types and counts per direction — never the detected values.</summary>
internal sealed record GuardrailsSummaryDto(IReadOnlyList<FindingDto> Input, IReadOnlyList<FindingDto> Output);

internal sealed record FindingDto(string Type, int Count);
