"""Phone numbers: conservative heuristics, because many things look like phone numbers.

Without a numbering-plan library (libphonenumber), a digit run alone cannot be told apart from
an order number, a postal code or a timestamp. So a candidate must carry a phone-specific
signal: an international "+", a national trunk "0", an area code in parentheses, or the North
American 3-3-4 layout. Plain digit runs are deliberately NOT matched. That trades some missed
numbers for far fewer false positives; ADR-0009 and SECURITY.md record the limitation.
"""

import re

from guardrails.detectors.base import PatternDetector
from guardrails.models import FindingType

_PHONE = re.compile(
    r"(?<![\w+])"  # not inside a longer token
    r"(?:"
    # "+49 30 1234567", "+49 (0)30 1234567", "0151 23456789", "(030) 1234567", "030/1234567".
    # One character class repeated: linear time, no nested groups to backtrack through.
    r"(?:\+|\(|0)[0-9 ()/-]{6,24}[0-9]"
    r"|"
    # North American layout without a prefix: "555-123-4567".
    r"[2-9][0-9]{2}-[0-9]{3}-[0-9]{4}"
    r")"
    r"(?!\w)"
)

# E.164 allows at most 15 digits. Below 8, too many ordinary numbers would match.
_MIN_DIGITS = 8
_MAX_DIGITS = 15

# Two separators in a row ("030  12", "030 -12") are layout noise, not a phone number.
_DOUBLE_SEPARATOR = re.compile(r"[ /-]{2}")


def _accept(candidate: str) -> str | None:
    digits = sum(char.isdigit() for char in candidate)
    if not _MIN_DIGITS <= digits <= _MAX_DIGITS:
        return None
    # At most one pair of parentheses, and balanced: "(030) 123" yes, "((030" or "0)30(" no.
    opened, closed = candidate.count("("), candidate.count(")")
    if opened != closed or opened > 1:
        return None
    if opened and candidate.index("(") > candidate.index(")"):
        return None
    if _DOUBLE_SEPARATOR.search(candidate):
        return None
    return candidate


PHONE_DETECTOR = PatternDetector(FindingType.PHONE, _PHONE, _accept)
