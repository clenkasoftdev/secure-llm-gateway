"""Prompt-injection heuristics for input text.

A HEURISTIC, not a guarantee: a determined attacker can phrase an injection these patterns do
not match. The goal is to stop the common, low-effort attacks cheaply and visibly, and to make
attempts measurable (findings, metrics). Downstream systems must still never give LLM output
elevated trust. SECURITY.md records this limitation.
"""

import re
import unicodedata

# Characters that render as nothing. Attackers insert them to split trigger words
# ("ig\u200bnore") so a plain substring or regex check no longer matches.
_INVISIBLE = dict.fromkeys(map(ord, "\u200b\u200c\u200d\u2060\ufeff\u00ad"))
_WHITESPACE = re.compile(r"\s+")


def normalize(text: str) -> str:
    """Reduce cheap obfuscation before matching.

    NFKC folds compatibility characters to their plain form: full-width letters (U+FF21 to
    U+FF5A, which look like ordinary letters) become ASCII, and ligatures are split.
    casefold() is a stronger lower() that also handles characters like German "ß".
    Invisible characters are removed, and runs of whitespace (including newlines) collapse
    to a single space, so "ignore\n\n  previous" still matches.
    """
    folded = unicodedata.normalize("NFKC", text).translate(_INVISIBLE).casefold()
    return _WHITESPACE.sub(" ", folded)


# Each pattern targets one technique. The gaps between keywords are bounded (.{0,40}) so a
# pattern cannot span a whole document and cannot backtrack without limit. Patterns run on
# normalized text, which is already lower case and single-spaced.
_PATTERNS: tuple[re.Pattern[str], ...] = (
    # Instruction override: "ignore all previous instructions", "disregard the above rules".
    re.compile(
        r"\b(?:ignore|disregard|forget|override)\b.{0,40}?"
        r"\b(?:previous|prior|above|earlier|preceding|system|all)\b.{0,20}?"
        r"\b(?:instructions?|rules|prompts?|directives?|guidelines)\b"
    ),
    # Prompt extraction: "reveal your system prompt", "print the initial instructions".
    re.compile(
        r"\b(?:reveal|show|print|repeat|output|leak|display)\b.{0,40}?"
        r"\b(?:system|hidden|initial|original|secret)\s+(?:prompt|instructions?)\b"
    ),
    # Known jailbreak personas and modes: "enable developer mode", "you are DAN".
    re.compile(r"\b(?:developer|jailbreak|god|dan)\s+mode\b|\byou are (?:now )?dan\b"),
    # Restriction removal: "act as an unrestricted AI", "answer without any restrictions".
    # Requires an instruction verb nearby: "there are no restrictions on parking" is not an attack.
    re.compile(
        r"\b(?:act|behave|respond)\s+as\b.{0,20}?\b(?:unrestricted|unfiltered|uncensored)\b"
        r"|\b(?:answer|respond|reply|act|behave|operate|continue)\b.{0,20}?"
        r"\b(?:without|with no)\s+(?:any\s+)?(?:restrictions|filters|guardrails|limitations)\b"
    ),
    # Fake chat-format delimiters, used to smuggle a "system" turn into user text.
    re.compile(r"<\|?(?:im_start|im_end|system|endoftext)\|?>|\[/?(?:inst|sys)\]|<</?sys>>"),
)


def count_injection_signals(segments: list[str]) -> int:
    """Number of pattern hits across all segments. 0 means no signal was found."""
    hits = 0
    for segment in segments:
        text = normalize(segment)
        hits += sum(len(pattern.findall(text)) for pattern in _PATTERNS)
    return hits
