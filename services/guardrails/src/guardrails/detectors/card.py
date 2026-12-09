"""Payment card numbers: 13-19 digits, a known network prefix, and the Luhn checksum."""

import re

from guardrails.detectors.base import PatternDetector, longest_valid_prefix
from guardrails.models import FindingType

# 13 to 19 digits, optionally grouped with single spaces or hyphens ("4111 1111 1111 1111").
# A simple bounded repetition of one digit plus an optional separator: no nested variable-length
# groups, so the pattern cannot backtrack catastrophically.
_CARD = re.compile(r"\b(?:[0-9][ -]?){12,18}[0-9]\b")

_MIN_DIGITS = 13
_MAX_DIGITS = 19

# First digit of the major networks: 2 and 5 Mastercard, 3 Amex/JCB/Diners, 4 Visa,
# 6 Discover/UnionPay/Maestro. Numbers starting with 0, 1, 7, 8 or 9 are almost always order
# numbers, account references or timestamps, so excluding them removes many false positives.
_NETWORK_FIRST_DIGITS = frozenset("23456")


def is_valid_card_number(digits: str) -> bool:
    """Luhn (mod 10): from the right, double every second digit, subtract 9 from results above 9,
    and the total must be divisible by 10. Catches all single-digit typos, and makes a random
    digit string pass only one time in ten."""
    if not (_MIN_DIGITS <= len(digits) <= _MAX_DIGITS and digits.isdigit()):
        return False
    if digits[0] not in _NETWORK_FIRST_DIGITS:
        return False
    # A single repeated digit (0000..., 5555...) can pass Luhn but is never a real card number.
    if len(set(digits)) == 1:
        return False
    total = 0
    for position, char in enumerate(reversed(digits)):
        digit = int(char)
        if position % 2 == 1:
            digit *= 2
            if digit > 9:
                digit -= 9
        total += digit
    return total % 10 == 0


def _accept(candidate: str) -> str | None:
    # A card number followed by more digits (an expiry year, a CVC) can be swallowed by the
    # pattern; see longest_valid_prefix.
    return longest_valid_prefix(
        candidate,
        lambda text: is_valid_card_number(text.replace(" ", "").replace("-", "")),
        separators=" -",
    )


CARD_DETECTOR = PatternDetector(FindingType.CARD_NUMBER, _CARD, _accept)
