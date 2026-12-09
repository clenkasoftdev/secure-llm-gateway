"""Detector protocol and the pattern-plus-validator building block (ADR-0009)."""

import re
from collections.abc import Callable, Iterator
from dataclasses import dataclass, field
from typing import Protocol

from guardrails.models import FindingType


@dataclass(frozen=True, slots=True)
class Match:
    """One detected occurrence: where it is, what type it is, and the matched text.

    ``value`` is needed inside the service, to give equal values equal placeholders.
    It must never leave the service: ``repr=False`` keeps it out of reprs, so an accidental
    ``log.debug(match)`` or a failing assertion message cannot print the sensitive value.
    """

    type: FindingType
    start: int
    end: int
    value: str = field(repr=False)


class Detector(Protocol):
    """Anything that can find one type of sensitive data in a text.

    A Protocol (structural typing), not a base class: any object with these two members is a
    detector. A future NER-based detector (e.g. Presidio) plugs in without inheriting anything.
    """

    @property
    def finding_type(self) -> FindingType: ...

    def find(self, text: str) -> Iterator[Match]: ...


# Given the text a pattern matched, return the part that is really sensitive data
# (usually the whole text, sometimes a shorter prefix), or None to reject the match.
Accept = Callable[[str], str | None]


def longest_valid_prefix(
    candidate: str, is_valid: Callable[[str], bool], separators: str
) -> str | None:
    """Return the longest prefix of ``candidate`` that ``is_valid``, cutting only at separators.

    Patterns for grouped numbers ("DE89 3704 ...", "4111 1111 ...") have optional trailing
    groups. Regex is greedy, so a match can swallow what follows ("... 0130 00 today" or a card
    number followed by an expiry year), and the checksum then fails. Dropping trailing groups one
    at a time recovers the real value instead of missing it. Each step is cheap, and the number
    of steps is bounded by the number of groups.
    """
    text = candidate
    while True:
        if is_valid(text):
            return text
        cut = max(text.rfind(separator) for separator in separators)
        if cut <= 0:
            return None
        text = text[:cut]


@dataclass(frozen=True, slots=True)
class PatternDetector:
    """A regex finds CANDIDATES; ``accept`` decides which candidates are real.

    Regex alone over-matches (every 16-digit order number looks like a card number). The
    validator step (checksums, length rules) is what keeps false positives low (ADR-0009).
    """

    finding_type: FindingType
    pattern: re.Pattern[str]
    accept: Accept

    def find(self, text: str) -> Iterator[Match]:
        for candidate in self.pattern.finditer(text):
            accepted = self.accept(candidate.group())
            if accepted is not None:
                start = candidate.start()
                yield Match(self.finding_type, start, start + len(accepted), accepted)
