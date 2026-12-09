"""Redaction: run all detectors, resolve overlaps, replace values with numbered placeholders.

The contract's key promise: within one request, the same value gets the same placeholder in
every segment, and different values get different numbers ("<EMAIL_1>", "<EMAIL_2>"). That
lets the model reason about "the same person" without ever seeing who it is.
"""

from collections import Counter
from collections.abc import Callable, Sequence
from dataclasses import dataclass

from guardrails.detectors import DEFAULT_DETECTORS, Detector, Match
from guardrails.models import Finding, FindingType


@dataclass(frozen=True, slots=True)
class Redaction:
    """Result of redacting one request. Holds no original values, only placeholders and counts."""

    segments: tuple[str, ...]
    findings: tuple[Finding, ...]


def _compact_upper(value: str) -> str:
    return value.replace(" ", "").replace("-", "").upper()


def _digits_only(value: str) -> str:
    return "".join(char for char in value if char.isdigit())


# Two spellings of the same value must share a placeholder: "DE89 3704 ..." and "DE893704...",
# or "Jane@Example.com" and "jane@example.com". Normalization defines "the same value".
_NORMALIZE: dict[FindingType, Callable[[str], str]] = {
    FindingType.EMAIL: str.casefold,
    FindingType.IBAN: _compact_upper,
    FindingType.CARD_NUMBER: _digits_only,
    FindingType.PHONE: _digits_only,
}


def redact(segments: Sequence[str], detectors: Sequence[Detector] = DEFAULT_DETECTORS) -> Redaction:
    # One placeholder map for the WHOLE request, shared by all segments: this is what makes
    # numbering consistent across the conversation. Key: (type, normalized value).
    placeholders: dict[tuple[FindingType, str], str] = {}
    next_number: Counter[FindingType] = Counter()
    occurrences: Counter[FindingType] = Counter()

    redacted: list[str] = []
    for text in segments:
        matches = _resolve_overlaps(text, detectors)
        parts: list[str] = []
        position = 0
        # Left to right, so numbers follow the order of first appearance in the conversation.
        for match in matches:
            key = (match.type, _NORMALIZE[match.type](match.value))
            placeholder = placeholders.get(key)
            if placeholder is None:
                next_number[match.type] += 1
                placeholder = f"<{match.type.value}_{next_number[match.type]}>"
                placeholders[key] = placeholder
            parts.append(text[position : match.start])
            parts.append(placeholder)
            position = match.end
            occurrences[match.type] += 1
        parts.append(text[position:])
        redacted.append("".join(parts))

    # Findings in the enum's declaration order, so identical input gives identical output.
    findings = tuple(
        Finding(type=finding_type, count=occurrences[finding_type])
        for finding_type in FindingType
        if occurrences[finding_type]
    )
    return Redaction(tuple(redacted), findings)


def _resolve_overlaps(text: str, detectors: Sequence[Detector]) -> list[Match]:
    """Keep at most one match per character, deciding by detector priority.

    Detectors run in priority order (checksum-validated types first). A match is accepted only if
    none of its characters is already covered by an accepted match. Example: the digits in
    "0301234567@example.com" look like a phone number, but the e-mail detector runs first and
    claims them. The coverage mask makes each check proportional to the match length, so the
    whole step is linear in the text length.
    """
    covered = bytearray(len(text))
    accepted: list[Match] = []
    for detector in detectors:
        for match in detector.find(text):
            if not any(covered[match.start : match.end]):
                covered[match.start : match.end] = b"\x01" * (match.end - match.start)
                accepted.append(match)
    accepted.sort(key=lambda match: match.start)
    return accepted
