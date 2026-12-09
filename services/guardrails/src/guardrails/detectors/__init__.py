"""Deterministic detectors for sensitive data (ADR-0009)."""

from guardrails.detectors.base import Detector, Match, PatternDetector
from guardrails.detectors.card import CARD_DETECTOR
from guardrails.detectors.email import EMAIL_DETECTOR
from guardrails.detectors.iban import IBAN_DETECTOR
from guardrails.detectors.phone import PHONE_DETECTOR

# Every detector the service runs, in priority order: when two matches overlap, the earlier
# detector wins (applied in redaction, task 5). Checksum-validated types come first because
# a checksum is stronger evidence than a pattern alone.
DEFAULT_DETECTORS: tuple[Detector, ...] = (
    IBAN_DETECTOR,
    CARD_DETECTOR,
    EMAIL_DETECTOR,
    PHONE_DETECTOR,
)

__all__ = [
    "CARD_DETECTOR",
    "DEFAULT_DETECTORS",
    "EMAIL_DETECTOR",
    "IBAN_DETECTOR",
    "PHONE_DETECTOR",
    "Detector",
    "Match",
    "PatternDetector",
]
