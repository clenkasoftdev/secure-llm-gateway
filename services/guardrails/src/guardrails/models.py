"""Wire models for POST /v1/inspect.

These mirror contracts/guardrails.openapi.yaml, which is the source of truth (ADR-0003).
tests/test_contract.py fails if the two drift apart.
"""

from enum import StrEnum
from typing import Annotated

from pydantic import BaseModel, ConfigDict, Field


class Direction(StrEnum):
    INPUT = "input"
    OUTPUT = "output"


class Decision(StrEnum):
    ALLOW = "allow"
    BLOCK = "block"


class FindingType(StrEnum):
    EMAIL = "EMAIL"
    IBAN = "IBAN"
    CARD_NUMBER = "CARD_NUMBER"
    PHONE = "PHONE"
    PROMPT_INJECTION = "PROMPT_INJECTION"


class BlockReason(StrEnum):
    MAX_CHARS_EXCEEDED = "MAX_CHARS_EXCEEDED"
    PROMPT_INJECTION_SUSPECTED = "PROMPT_INJECTION_SUSPECTED"


class _ContractModel(BaseModel):
    # extra="forbid"  mirrors additionalProperties: false in the contract: an unknown field is
    #                 a contract violation (422), not something to ignore silently.
    # strict=True     no type coercion: "true" is not a bool and "5" is not an int. The gateway
    #                 sends proper JSON types; anything else means a bug on the caller's side.
    # frozen=True     models are values; nothing downstream can modify a request by accident.
    model_config = ConfigDict(extra="forbid", strict=True, frozen=True)


class Policy(_ContractModel):
    redact_pii: bool = True
    detect_injection: bool = True
    # Upper bound on TOTAL characters across all segments; checked before any detector runs.
    max_chars: Annotated[int, Field(ge=1, le=200_000)] = 16_000


# Per-segment bound; the request as a whole is bounded by max_items below and by Policy.max_chars.
Segment = Annotated[str, Field(max_length=200_000)]


class InspectRequest(_ContractModel):
    direction: Direction
    segments: Annotated[list[Segment], Field(min_length=1, max_length=100)]
    policy: Policy = Field(default_factory=Policy)


class Finding(_ContractModel):
    """A detected category and how often it occurred. Never the detected value (ADR-0004)."""

    type: FindingType
    count: Annotated[int, Field(ge=1)]


class InspectResponse(_ContractModel):
    decision: Decision
    # Same order and count as the request's segments when decision=allow; empty when block.
    segments: list[str]
    findings: list[Finding]
    reasons: list[BlockReason]
