using System.ComponentModel.DataAnnotations;

namespace Gateway.Infrastructure.Guardrails;

public sealed class GuardrailsOptions
{
    public const string SectionName = "Guardrails";

    /// <summary>Internal address of the guardrails service, e.g. http://guardrails:8000/.</summary>
    [Required]
    public Uri? BaseAddress { get; set; }

    public bool RedactPii { get; set; } = true;

    public bool DetectInjection { get; set; } = true;

    /// <summary>Maximum total characters across all segments; larger input is blocked by guardrails.</summary>
    [Range(1, 200_000)]
    public int MaxChars { get; set; } = 16_000;

    /// <summary>Timeout for a single attempt.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "00:00:30")]
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Timeout for the whole call, retries included. Must be greater than <see cref="AttemptTimeout"/>.</summary>
    [Range(typeof(TimeSpan), "00:00:00.200", "00:01:00")]
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
