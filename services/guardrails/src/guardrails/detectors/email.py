"""E-mail addresses: a pragmatic pattern plus RFC 5321 length and dot rules."""

import re

from guardrails.detectors.base import PatternDetector
from guardrails.models import FindingType

# Pragmatic, not the full RFC 5322 grammar (quoted local parts, IP literals): those are rare in
# prompts, and a complete grammar is slow and error-prone. Requiring an alphabetic TLD keeps
# out look-alikes such as package versions ("lodash@4.17.21") and "user@localhost".
# The lookarounds stop a match from starting or ending in the middle of a longer token.
# An apostrophe is legal inside the local part (o'brien@...), but not as its first character:
# otherwise a quoted address ('jane@example.com') would be matched including the quote.
_EMAIL = re.compile(
    r"(?<![\w.%+-])"
    r"[A-Za-z0-9._%+-][A-Za-z0-9._%+'-]{0,63}"
    r"@"
    r"(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+"
    r"[A-Za-z]{2,63}"
    r"(?![\w-])"
)

_MAX_ADDRESS_LENGTH = 254  # RFC 5321 path limit


def _accept(candidate: str) -> str | None:
    local = candidate.partition("@")[0]
    if len(candidate) > _MAX_ADDRESS_LENGTH:
        return None
    # A dot may not start or end the local part, nor appear twice in a row.
    if local.startswith(".") or local.endswith(".") or ".." in local:
        return None
    return candidate


EMAIL_DETECTOR = PatternDetector(FindingType.EMAIL, _EMAIL, _accept)
