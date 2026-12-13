using Gateway.Core.Audit;
using Gateway.Core.Guardrails;
using Microsoft.Extensions.Logging;

namespace Gateway.Infrastructure.Audit;

/// <summary>
/// Writes each audit event as one structured log entry in its own category, "Gateway.Audit".
/// A separate category lets the platform route audit entries elsewhere (in Azure: their own table
/// with their own retention) without touching operational logs.
/// </summary>
internal sealed partial class LoggingAuditSink(ILoggerFactory loggerFactory) : IAuditSink
{
    public const string Category = "Gateway.Audit";

    private readonly ILogger _logger = loggerFactory.CreateLogger(Category);

    public void Write(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        // Format the lists only if the entry will actually be written.
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var inputFindings = Format(auditEvent.InputFindings);
            var outputFindings = Format(auditEvent.OutputFindings);
            var blockReasons = auditEvent.BlockReasons.Count == 0 ? "-" : string.Join(',', auditEvent.BlockReasons);

            LogAudit(
                _logger,
                auditEvent.Outcome,
                auditEvent.ClientId,
                auditEvent.Model ?? "-",
                auditEvent.InputTokens,
                auditEvent.OutputTokens,
                inputFindings,
                outputFindings,
                auditEvent.BlockedDirection ?? "-",
                blockReasons,
                auditEvent.DurationMs,
                auditEvent.TraceId ?? "-",
                auditEvent.Timestamp);
        }
    }

    private static string Format(IReadOnlyList<Finding> findings) =>
        findings.Count == 0 ? "-" : string.Join(',', findings.Select(f => $"{f.Type}:{f.Count}"));

    // Every value is also a structured property, so a log backend can filter and aggregate on it
    // (tokens per client, blocks per reason) without parsing the message text.
    [LoggerMessage(EventId = 9000, Level = LogLevel.Information,
        Message = "audit outcome={Outcome} client={ClientId} model={Model} input_tokens={InputTokens} " +
                  "output_tokens={OutputTokens} findings_in={InputFindings} findings_out={OutputFindings} " +
                  "blocked={BlockedDirection} reasons={BlockReasons} duration_ms={DurationMs:F1} trace_id={TraceId} at={Timestamp:O}")]
    private static partial void LogAudit(
        ILogger logger, string outcome, string clientId, string model, long inputTokens, long outputTokens,
        string inputFindings, string outputFindings, string blockedDirection, string blockReasons,
        double durationMs, string traceId, DateTimeOffset timestamp);
}
