"""inspect(): the whole decision for one request, as a pure function without HTTP.

Order matters:
1. Size limit first. It bounds the cost of everything after it, so an oversized request is
   rejected before any regex runs.
2. Injection check (input only), on the ORIGINAL text: redaction would not change the outcome,
   and a blocked request does not need the redaction work.
3. Redaction.
"""

from collections.abc import Sequence

from guardrails.detectors import DEFAULT_DETECTORS, Detector
from guardrails.injection import count_injection_signals
from guardrails.models import (
    BlockReason,
    Decision,
    Direction,
    Finding,
    FindingType,
    InspectRequest,
    InspectResponse,
)
from guardrails.redaction import redact


def inspect(
    request: InspectRequest, detectors: Sequence[Detector] = DEFAULT_DETECTORS
) -> InspectResponse:
    policy = request.policy
    segments = list(request.segments)

    if sum(len(segment) for segment in segments) > policy.max_chars:
        return _block(BlockReason.MAX_CHARS_EXCEEDED, findings=[])

    # Output is not checked for injection: the threat is untrusted text steering the model,
    # and model output is not instructions to the model (the contract documents this).
    if request.direction is Direction.INPUT and policy.detect_injection:
        signals = count_injection_signals(segments)
        if signals:
            return _block(
                BlockReason.PROMPT_INJECTION_SUSPECTED,
                findings=[Finding(type=FindingType.PROMPT_INJECTION, count=signals)],
            )

    if not policy.redact_pii:
        return InspectResponse(decision=Decision.ALLOW, segments=segments, findings=[], reasons=[])

    redaction = redact(segments, detectors)
    return InspectResponse(
        decision=Decision.ALLOW,
        segments=list(redaction.segments),
        findings=list(redaction.findings),
        reasons=[],
    )


def _block(reason: BlockReason, findings: list[Finding]) -> InspectResponse:
    # A blocked response carries no segments at all: nothing of the input travels back.
    return InspectResponse(
        decision=Decision.BLOCK, segments=[], findings=findings, reasons=[reason]
    )
