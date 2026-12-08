namespace Gateway.Core.Guardrails;

public enum InspectionDirection
{
    Input,
    Output,
}

/// <summary>
/// A finding reported by guardrails: the type and how often it occurred, never the value.
/// <see cref="Type"/> is a string, not an enum, so new detector types in guardrails
/// do not break the gateway.
/// </summary>
public sealed record Finding(string Type, int Count);

public abstract record InspectionResult
{
    private InspectionResult()
    {
    }

    /// <summary>Content may pass. <see cref="Segments"/> holds the redacted text, in request order.</summary>
    public sealed record Allowed(IReadOnlyList<string> Segments, IReadOnlyList<Finding> Findings) : InspectionResult;

    public sealed record Blocked(IReadOnlyList<string> Reasons, IReadOnlyList<Finding> Findings) : InspectionResult;

    /// <summary>No valid decision. <see cref="Reason"/> is diagnostic only and never contains content.</summary>
    public sealed record Unavailable(string Reason) : InspectionResult;
}

public interface IGuardrailsClient
{
    /// <summary>
    /// Inspects all segments in one call, so placeholder numbering is consistent across them.
    /// Implementations must not throw for service failures; they return <see cref="InspectionResult.Unavailable"/>.
    /// </summary>
    Task<InspectionResult> InspectAsync(
        InspectionDirection direction,
        IReadOnlyList<string> segments,
        CancellationToken cancellationToken);
}
