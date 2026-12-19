"""HTTP layer: POST /v1/inspect, /healthz, /readyz.

Deliberately thin. All decisions live in service.inspect(); this module only reads the body,
validates it against the contract, runs the inspection and writes the response.
"""

import logging
import os
import time
from collections.abc import AsyncIterator, Sequence
from contextlib import asynccontextmanager
from typing import Any

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse, Response
from opentelemetry.instrumentation.fastapi import FastAPIInstrumentor
from opentelemetry.metrics import MeterProvider
from opentelemetry.trace import SpanKind, TracerProvider
from pydantic import ValidationError
from starlette.concurrency import run_in_threadpool

from guardrails import __version__
from guardrails.detectors import DEFAULT_DETECTORS, Detector
from guardrails.models import Direction, InspectRequest, InspectResponse
from guardrails.service import inspect
from guardrails.telemetry import (
    InspectionTelemetry,
    configure_telemetry,
    meter_provider_or_global,
    tracer_for,
)

logger = logging.getLogger("guardrails.api")

# The contract allows at most 200,000 characters in total (Policy.max_chars). Even with JSON
# escaping (a non-ASCII character can take up to 6 bytes as \uXXXX), a valid request stays far
# below 2 MiB. Anything larger is rejected before it is read into memory.
MAX_BODY_BYTES = 2 * 1024 * 1024

PROBLEM_JSON = "application/problem+json"


def create_app(
    detectors: Sequence[Detector] = DEFAULT_DETECTORS,
    *,
    tracer_provider: TracerProvider | None = None,
    meter_provider: MeterProvider | None = None,
) -> FastAPI:
    """Application factory: tests can build an app with different detectors, settings or telemetry.

    Without providers, OpenTelemetry's global ones are used, which record nothing unless configured.
    """

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        # Readiness means "detectors work", not just "process started": a self-test on known
        # documentation values must redact correctly before the service accepts traffic.
        app.state.ready = _self_test(detectors)
        if not app.state.ready:
            logger.error("Detector self-test failed; reporting not ready")
        yield

    # Internal service: no interactive docs or schema endpoint to expose. The contract in
    # contracts/guardrails.openapi.yaml is the documentation.
    app = FastAPI(
        title="Guardrails",
        version=__version__,
        lifespan=lifespan,
        docs_url=None,
        redoc_url=None,
        openapi_url=None,
    )

    tracer = tracer_for(tracer_provider)
    telemetry = InspectionTelemetry(meter_provider_or_global(meter_provider))

    @app.post("/v1/inspect")
    async def inspect_endpoint(request: Request) -> Response:
        body = await _read_body(request, MAX_BODY_BYTES)
        if body is None:
            return _problem(413, "Request body too large", f"Maximum is {MAX_BODY_BYTES} bytes.")

        # Validated from raw JSON on purpose: the models are strict, and strict mode accepts
        # enum values as strings only in JSON mode. FastAPI's usual body parameter validates an
        # already-parsed dict, which strict mode would reject.
        try:
            inspect_request = InspectRequest.model_validate_json(body)
        except ValidationError as error:
            # Only location and error type are returned. Pydantic's default error output (and
            # FastAPI's default 422) includes the offending INPUT, which could echo segment
            # content back to the caller and into their logs.
            errors = [
                {"loc": list(item["loc"]), "type": item["type"]}
                for item in error.errors(include_input=False, include_url=False)
            ]
            return _problem(422, "Request failed validation", errors=errors)

        started = time.perf_counter()
        with tracer.start_as_current_span(
            "inspect", kind=SpanKind.INTERNAL, record_exception=False, set_status_on_exception=False
        ) as span:
            try:
                # inspect() is CPU-bound. Running it in the thread pool keeps the event loop free,
                # so health probes still answer while a large request is being inspected.
                response = await run_in_threadpool(inspect, inspect_request, detectors)
            # Caught here, not left to the framework: the HTTP instrumentation would record the
            # exception's MESSAGE on the server span, and a message can quote the inspected text.
            # The gateway treats the 500 like any other failure: fail closed (ADR-0005).
            except Exception as error:
                InspectionTelemetry.record_failure(span, error)
                # The type only, no traceback: a traceback can show the inspected text.
                logger.error("Inspection failed with %s", type(error).__name__)
                return _problem(500, "Inspection failed")
            seconds = time.perf_counter() - started
            telemetry.record(
                span, inspect_request.direction, len(inspect_request.segments), response, seconds
            )
        _log_inspection(inspect_request.direction, response, started)
        return JSONResponse(response.model_dump(mode="json"))

    @app.get("/healthz")
    async def healthz() -> dict[str, str]:
        return {"status": "ok"}

    @app.get("/readyz")
    async def readyz(request: Request) -> Response:
        if request.app.state.ready:
            return JSONResponse({"status": "ready"})
        return JSONResponse({"status": "not ready"}, status_code=503)

    # Server spans and HTTP metrics; continues the gateway's trace from its traceparent header.
    # The platform's probes would otherwise produce a span every few seconds.
    FastAPIInstrumentor.instrument_app(
        app,
        tracer_provider=tracer_provider,
        meter_provider=meter_provider,
        excluded_urls="/healthz,/readyz",
        # Without this, every request adds ASGI "http receive" and "http send" spans of a few
        # microseconds each: four extra spans per inspection, no information.
        exclude_spans=["receive", "send"],
    )
    return app


async def _read_body(request: Request, limit: int) -> bytes | None:
    """Read the body, but never more than ``limit`` bytes. Returns None if it is larger.

    The Content-Length header is checked first (cheap), but the stream is capped as well:
    a client can omit the header (chunked encoding) or send more than it announced.
    """
    declared = request.headers.get("content-length")
    if declared is not None and declared.isdigit() and int(declared) > limit:
        return None
    chunks: list[bytes] = []
    size = 0
    async for chunk in request.stream():
        size += len(chunk)
        if size > limit:
            return None
        chunks.append(chunk)
    return b"".join(chunks)


def _problem(status: int, title: str, detail: str | None = None, **extensions: Any) -> Response:
    """RFC 9457 problem details, as declared in the contract."""
    body: dict[str, Any] = {
        "type": f"urn:guardrails:problem:{status}",
        "title": title,
        "status": status,
    }
    if detail is not None:
        body["detail"] = detail
    body.update(extensions)
    return JSONResponse(body, status_code=status, media_type=PROBLEM_JSON)


def _log_inspection(direction: Direction, response: InspectResponse, started: float) -> None:
    # Metadata only: direction, decision, finding TYPES and counts, duration (ADR-0004).
    # Segment content is never passed to the logger, so no log level can reveal it.
    findings = ",".join(f"{f.type.value}:{f.count}" for f in response.findings) or "-"
    logger.info(
        "inspection direction=%s decision=%s findings=%s reasons=%s duration_ms=%.1f",
        direction.value,
        response.decision.value,
        findings,
        ",".join(reason.value for reason in response.reasons) or "-",
        (time.perf_counter() - started) * 1000,
    )


def _self_test(detectors: Sequence[Detector]) -> bool:
    # Published documentation examples, not real data.
    probe = InspectRequest(
        direction=Direction.OUTPUT,
        segments=["Mail jane@example.com about DE89370400440532013000"],
    )
    try:
        result = inspect(probe, detectors)
    # Any failure means "not ready"; the exception is logged with its traceback for operators.
    except Exception:
        logger.exception("Detector self-test raised")
        return False
    return result.segments == ["Mail <EMAIL_1> about <IBAN_1>"]


def configure_logging() -> None:
    """Log our own INFO lines when run under uvicorn.

    uvicorn configures only its own loggers. Without this, the root logger stays at WARNING and
    every inspection line from "guardrails.*" is silently dropped. basicConfig() does nothing if
    logging is already configured (for example by pytest), so tests are unaffected.
    """
    logging.basicConfig(
        level=os.environ.get("LOG_LEVEL", "INFO").upper(),
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
    )


# The ASGI entry point: uvicorn guardrails.api:app
configure_logging()
_providers = configure_telemetry()
app = create_app(
    tracer_provider=_providers.tracer_provider, meter_provider=_providers.meter_provider
)
