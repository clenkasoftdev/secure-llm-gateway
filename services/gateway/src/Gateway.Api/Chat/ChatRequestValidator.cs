using Gateway.Core.Chat;
using Gateway.Infrastructure.Providers;

namespace Gateway.Api.Chat;

/// <summary>
/// Validates the public request and maps it to the domain model. Explicit code rather than
/// attributes: the rules are few, cross-field (last message must be from the user) and easy to test.
/// Only a request that passes here becomes a <see cref="ChatRequest"/>, so the domain never
/// sees null or out-of-range values.
/// </summary>
internal static class ChatRequestValidator
{
    // Limits bound the cost of a single request before anything expensive happens:
    // guardrails CPU time, provider tokens, memory. They are an abuse control as much as validation.
    public const int MaxMessages = 50;
    public const int MaxContentChars = 200_000;
    // The same limit as for the configured aliases: a longer name can never be in the catalog.
    public const int MaxModelNameLength = LlmOptions.MaxAliasLength;
    public const int DefaultMaxTokens = 1024;
    public const int MaxTokensLimit = 4096;

    public static bool TryValidate(
        ChatRequestDto dto,
        out ChatRequest? request,
        out Dictionary<string, string[]> errors)
    {
        // All errors are collected, not just the first: a client fixes its request in one round trip.
        // Keys use the JSON path (messages[0].role) so the client can map them to its own fields.
        errors = [];
        request = null;

        if (dto.Model is { Length: > MaxModelNameLength })
        {
            errors["model"] = [$"Must be at most {MaxModelNameLength} characters."];
        }

        if (dto.MaxTokens is < 1 or > MaxTokensLimit)
        {
            errors["max_tokens"] = [$"Must be between 1 and {MaxTokensLimit}."];
        }

        var messages = new List<ChatMessage>();
        if (dto.Messages is null || dto.Messages.Count == 0)
        {
            errors["messages"] = ["At least one message is required."];
        }
        else if (dto.Messages.Count > MaxMessages)
        {
            errors["messages"] = [$"At most {MaxMessages} messages are allowed."];
        }
        else
        {
            // long, not int: the sum of many large messages must not overflow and pass the check.
            var totalChars = 0L;
            for (var i = 0; i < dto.Messages.Count; i++)
            {
                var message = dto.Messages[i];

                // Roles are parsed from an explicit list. Unknown roles are rejected rather than
                // mapped to "user", so a client cannot smuggle text in under an unexpected role.
                var role = ParseRole(message?.Role);
                if (role is null)
                {
                    errors[$"messages[{i}].role"] = ["Must be one of: system, user, assistant."];
                }

                if (string.IsNullOrWhiteSpace(message?.Content))
                {
                    errors[$"messages[{i}].content"] = ["Must not be empty."];
                }
                else
                {
                    totalChars += message.Content.Length;
                }

                if (role is not null && !string.IsNullOrWhiteSpace(message?.Content))
                {
                    messages.Add(new ChatMessage(role.Value, message.Content));
                }
            }

            if (totalChars > MaxContentChars)
            {
                errors["messages"] = [$"Total content must be at most {MaxContentChars} characters."];
            }

            // A chat completion answers the user. Ending on an assistant or system message has no
            // well-defined meaning across providers, so it is rejected here, once, for all of them.
            if (ParseRole(dto.Messages[^1]?.Role) is not ChatRole.User)
            {
                errors.TryAdd("messages", ["The last message must have role 'user'."]);
            }
        }

        if (errors.Count > 0)
        {
            return false;
        }

        request = new ChatRequest(dto.Model, messages, dto.MaxTokens ?? DefaultMaxTokens);
        return true;
    }

    // Exact, case-sensitive match: the API documents lowercase roles, and one spelling per value
    // keeps logs, audit events and client code consistent.
    private static ChatRole? ParseRole(string? role) => role switch
    {
        "system" => ChatRole.System,
        "user" => ChatRole.User,
        "assistant" => ChatRole.Assistant,
        _ => null,
    };
}
