# ADR-0009: Deterministic PII detectors first

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

PII detection can use deterministic rules (patterns plus validation) or statistical models (NER). Models catch more categories (names, addresses) but are larger, slower, non-deterministic and harder to explain to auditors.

## Decision

- Version 1 ships deterministic detectors only, each a pattern **plus a validator** to cut false positives:
  - `EMAIL` — RFC 5322-pragmatic pattern
  - `IBAN` — country-aware pattern + ISO 13616 mod-97 checksum
  - `CARD_NUMBER` — 13–19 digits + Luhn checksum
  - `PHONE` — E.164 and common national formats
- Detectors implement a common `Detector` protocol, so an NER-based detector (e.g. Presidio with spaCy) can be added as an optional extra without changing the API.
- Each detector has a table-driven test suite with true positives, true negatives and known edge cases.

## Alternatives considered

- **Presidio from day one** — pulls in spaCy models (hundreds of MB), slows CI and cold starts; overkill for the v1 categories.
- **LLM-based detection** — sends data to a model in order to protect it from a model; circular and costly.

## Consequences

- Positive: fast, deterministic, explainable, small image.
- Negative: no detection of names or free-form addresses in v1. Documented as a known limitation in `SECURITY.md`.
