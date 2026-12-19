"""OpenTelemetry for guardrails (ADR-0016): traces, metrics and logs, one exporter at startup.

- APPLICATIONINSIGHTS_CONNECTION_STRING set: Azure Monitor, authenticated with the app's managed
  identity (AZURE_CLIENT_ID). Application Insights accepts Entra ID only; the connection string is
  an address, not a credential.
- Otherwise OTEL_EXPORTER_OTLP_ENDPOINT set: OTLP over HTTP (docker compose, home lab).
- Neither: no exporter. Spans and metrics are recorded in the process, nothing leaves it.

PRIVACY (ADR-0004): spans, metrics and logs carry direction, decision, finding TYPES and counts,
block reasons and sizes. Segment content never reaches this module.
"""

import logging
import os
from dataclasses import dataclass

from opentelemetry import metrics, trace
from opentelemetry.instrumentation.logging.handler import LoggingHandler
from opentelemetry.metrics import MeterProvider
from opentelemetry.sdk._logs import LoggerProvider
from opentelemetry.sdk._logs.export import BatchLogRecordProcessor, LogRecordExporter
from opentelemetry.sdk.metrics import MeterProvider as SdkMeterProvider
from opentelemetry.sdk.metrics.export import MetricExporter, PeriodicExportingMetricReader
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor, SpanExporter
from opentelemetry.trace import Span, Status, StatusCode

from guardrails.models import Direction, InspectResponse

SERVICE_NAME = "guardrails"
INSTRUMENTATION_NAME = "guardrails"

# From 0.5 ms to 2.5 s: inspections normally take about a millisecond, large ones longer.
DURATION_BUCKETS = (0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1.0, 2.5)


@dataclass(frozen=True)
class Providers:
    """What configure_telemetry() built; create_app() instruments with these."""

    tracer_provider: TracerProvider
    meter_provider: SdkMeterProvider
    logger_provider: LoggerProvider | None


@dataclass(frozen=True)
class _Exporters:
    spans: SpanExporter
    metrics: MetricExporter
    logs: LogRecordExporter


def configure_telemetry() -> Providers:
    """Build the providers for the ASGI entry point. Called once at startup, like logging."""
    resource = Resource.create(
        {"service.name": SERVICE_NAME, "service.namespace": "secure-llm-gateway"}
    )
    exporters = _choose_exporters()

    tracer_provider = TracerProvider(resource=resource)
    if exporters is None:
        return Providers(tracer_provider, SdkMeterProvider(resource=resource), None)

    tracer_provider.add_span_processor(BatchSpanProcessor(exporters.spans))
    meter_provider = SdkMeterProvider(
        resource=resource, metric_readers=[PeriodicExportingMetricReader(exporters.metrics)]
    )

    # Our log lines (metadata only) also go out through OpenTelemetry, with their trace ID.
    # uvicorn's access log is left out: it is only for the console.
    logger_provider = LoggerProvider(resource=resource)
    logger_provider.add_log_record_processor(BatchLogRecordProcessor(exporters.logs))
    logging.getLogger("guardrails").addHandler(LoggingHandler(logger_provider=logger_provider))

    return Providers(tracer_provider, meter_provider, logger_provider)


def _choose_exporters() -> _Exporters | None:
    connection_string = os.environ.get("APPLICATIONINSIGHTS_CONNECTION_STRING", "").strip()
    if connection_string:
        return _azure_monitor_exporters(connection_string)
    if os.environ.get("OTEL_EXPORTER_OTLP_ENDPOINT", "").strip():
        # Endpoint, headers and timeouts come from the standard OTEL_EXPORTER_OTLP_* variables.
        from opentelemetry.exporter.otlp.proto.http._log_exporter import OTLPLogExporter
        from opentelemetry.exporter.otlp.proto.http.metric_exporter import OTLPMetricExporter
        from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter

        return _Exporters(OTLPSpanExporter(), OTLPMetricExporter(), OTLPLogExporter())
    return None


def _azure_monitor_exporters(connection_string: str) -> _Exporters:  # pragma: no cover
    # Not covered by tests: it needs a managed identity, which only exists in Azure. Verified there
    # (runbook, part A). Imported here so that local runs never load the Azure packages.
    from azure.identity import ManagedIdentityCredential
    from azure.monitor.opentelemetry.exporter import (
        AzureMonitorLogExporter,
        AzureMonitorMetricExporter,
        AzureMonitorTraceExporter,
    )

    client_id = os.environ.get("AZURE_CLIENT_ID", "").strip()
    if not client_id:
        msg = "APPLICATIONINSIGHTS_CONNECTION_STRING is set, but AZURE_CLIENT_ID is not."
        raise RuntimeError(msg)
    # User-assigned identity: without its client ID the credential would look for a
    # system-assigned identity the app does not have.
    credential = ManagedIdentityCredential(client_id=client_id)
    return _Exporters(
        AzureMonitorTraceExporter(connection_string=connection_string, credential=credential),
        AzureMonitorMetricExporter(connection_string=connection_string, credential=credential),
        AzureMonitorLogExporter(connection_string=connection_string, credential=credential),
    )


class InspectionTelemetry:
    """The service's own span attributes and metrics for one inspection."""

    def __init__(self, meter_provider: MeterProvider) -> None:
        meter = meter_provider.get_meter(INSTRUMENTATION_NAME)
        self._inspections = meter.create_counter(
            "slg.guardrails.inspections",
            unit="{inspection}",
            description="Inspections by direction and decision.",
        )
        self._findings = meter.create_counter(
            "slg.guardrails.detected",
            unit="{finding}",
            description="Findings by direction and type, as detected (never values).",
        )
        # Bucket boundaries in seconds. The SDK's defaults (0, 5, 10 ... 10000) suit milliseconds:
        # an inspection takes about a millisecond, so every value fell into the first bucket
        # and percentiles came out as several seconds.
        self._duration = meter.create_histogram(
            "slg.guardrails.inspection.duration",
            unit="s",
            description="Time to inspect one request.",
            explicit_bucket_boundaries_advisory=DURATION_BUCKETS,
        )

    def record(
        self,
        span: Span,
        direction: Direction,
        segment_count: int,
        response: InspectResponse,
        seconds: float,
    ) -> None:
        attributes = {
            "slg.guardrails.direction": direction.value,
            "slg.guardrails.decision": response.decision.value,
        }
        self._inspections.add(1, attributes)
        self._duration.record(seconds, attributes)
        for finding in response.findings:
            self._findings.add(
                finding.count,
                {
                    "slg.guardrails.direction": direction.value,
                    "slg.finding.type": finding.type.value,
                },
            )

        span.set_attributes(attributes)
        span.set_attribute("slg.guardrails.segment_count", segment_count)
        span.set_attribute(
            "slg.guardrails.finding_types", [f.type.value for f in response.findings]
        )
        span.set_attribute("slg.guardrails.finding_count", sum(f.count for f in response.findings))
        if response.reasons:
            span.set_attribute(
                "slg.guardrails.reasons", [reason.value for reason in response.reasons]
            )

    @staticmethod
    def record_failure(span: Span, error: Exception) -> None:
        """By exception TYPE only: a message can contain the text that was being inspected."""
        span.set_attribute("error.type", type(error).__qualname__)
        span.set_status(Status(StatusCode.ERROR, type(error).__name__))


def tracer_for(tracer_provider: trace.TracerProvider | None) -> trace.Tracer:
    return (tracer_provider or trace.get_tracer_provider()).get_tracer(INSTRUMENTATION_NAME)


def meter_provider_or_global(meter_provider: MeterProvider | None) -> MeterProvider:
    return meter_provider or metrics.get_meter_provider()
