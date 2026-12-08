namespace Gateway.Infrastructure.Guardrails;

// Wire format of contracts/guardrails.openapi.yaml. Serialized with snake_case names.
// Response fields are nullable on purpose: a malformed response must be detected, not assumed away.

internal sealed record InspectRequestDto(string Direction, IReadOnlyList<string> Segments, PolicyDto Policy);

internal sealed record PolicyDto(bool RedactPii, bool DetectInjection, int MaxChars);

internal sealed record InspectResponseDto(
    string? Decision,
    IReadOnlyList<string>? Segments,
    IReadOnlyList<FindingDto>? Findings,
    IReadOnlyList<string>? Reasons);

internal sealed record FindingDto(string? Type, int Count);
