"""IBANs: structure plus the ISO 13616 / ISO 7064 mod-97 checksum."""

import re

from guardrails.detectors.base import PatternDetector, longest_valid_prefix
from guardrails.models import FindingType

# Country code, two check digits, then the account part: compact or in the printed format
# with single spaces between groups of four ("DE89 3704 0044 0532 0130 00").
# Case-insensitive on purpose: a lower-case IBAN is still a bank account. The checksum keeps
# false positives down to roughly 1 in 97 structurally valid candidates.
_IBAN = re.compile(
    r"\b[A-Za-z]{2}[0-9]{2}(?: ?[A-Za-z0-9]{4}){2,7}(?: ?[A-Za-z0-9]{1,3})?\b",
)

_MIN_LENGTH = 15  # Norway, the shortest IBAN
_MAX_LENGTH = 34  # ISO 13616 maximum


def is_valid_iban(compact: str) -> bool:
    """ISO 7064 mod-97-10: move the first four characters to the end, map letters to numbers
    (A=10 ... Z=35), and the resulting integer modulo 97 must be 1."""
    if not _MIN_LENGTH <= len(compact) <= _MAX_LENGTH or not compact.isalnum():
        return False
    rearranged = compact[4:] + compact[:4]
    digits = "".join(str(int(char, 36)) for char in rearranged.upper())
    return int(digits) % 97 == 1


def _accept(candidate: str) -> str | None:
    # The pattern can swallow a following word ("... 0130 00 today"); see longest_valid_prefix.
    return longest_valid_prefix(
        candidate, lambda text: is_valid_iban(text.replace(" ", "")), separators=" "
    )


IBAN_DETECTOR = PatternDetector(FindingType.IBAN, _IBAN, _accept)
