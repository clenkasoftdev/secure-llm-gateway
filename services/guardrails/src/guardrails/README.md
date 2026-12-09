# Guardrails (Python 3.13)

Internal, stateless inspection service. The gateway sends it the messages of a request (as `segments`); it detects sensitive data, replaces it with numbered placeholders, checks input for prompt-injection attempts, and answers `allow` or `block`.

It is reachable only from inside the system ([ADR-0002](../../docs/adr/0002-polyglot-gateway-and-guardrails.md)) and implements [`contracts/guardrails.openapi.yaml`](../../contracts/guardrails.openapi.yaml), which is the source of truth ([ADR-0003](../../docs/adr/0003-http-openapi-contract.md)).

## Structure

​```
services/guardrails/
├── pyproject.toml              # dependencies, ruff, mypy --strict, pytest, coverage
├── uv.lock                     # exact versions, committed
├── src/guardrails/
│   ├── models.py               # Pydantic models = the contract (strict, extra fields forbidden)
│   ├── detectors/              # Detector protocol + EMAIL, IBAN, CARD_NUMBER, PHONE
│   ├── redaction.py            # overlap resolution, consistent numbering, findings
│   ├── injection.py            # normalization + prompt-injection heuristics
│   ├── service.py              # inspect(): the complete decision, pure function
│   └── api.py                  # FastAPI: /v1/inspect, /healthz, /readyz
└── tests/                      # contract test, table-driven detector tests, API tests
​```



All logic is in plain functions (`service.inspect`, `redaction.redact`), testable without HTTP. `api.py` only reads, validates and writes.

## How a request is decided

1. **Size limit** (`policy.max_chars`, total across all segments) → `block` with `MAX_CHARS_EXCEEDED`. Checked first because it bounds the cost of everything after it.
2. **Prompt injection** (input only, if `policy.detect_injection`) → `block` with `PROMPT_INJECTION_SUSPECTED`.
3. **Redaction** (if `policy.redact_pii`) → `allow` with redacted segments and findings.

A blocked response contains no segments. Findings report types and counts, never values.

## Detectors

| Type | Candidate | Validation |
|---|---|---|
| `IBAN` | Country code, check digits, account part; compact or grouped by four; any case | Length 15–34, ISO 7064 mod-97 |
| `CARD_NUMBER` | 13–19 digits, optionally grouped with spaces or hyphens | Network first digit (2–6), Luhn, not a single repeated digit |
| `EMAIL` | Pragmatic address pattern with alphabetic TLD | RFC 5321 length, no leading, trailing or double dots |
| `PHONE` | Needs a phone signal: `+`, trunk `0`, `(area code)`, or `555-123-4567` | 8–15 digits, balanced parentheses, no double separators |

When matches overlap, the detector listed first wins (checksum-validated types first). Placeholders are numbered per type in order of first appearance, shared across all segments: the same value is the same placeholder everywhere in one request. Equal values are recognised across spellings (`DE89 3704 …` = `DE893704…`, case-insensitive e-mail).

Every pattern is checked for linear running time against adversarial input (ReDoS tests).

## Prompt-injection heuristics

Text is normalized first (Unicode NFKC, invisible characters removed, case-folded, whitespace collapsed), then matched against patterns for instruction override, prompt extraction, jailbreak personas, restriction removal and fake chat delimiters.

This is a **heuristic**: it stops common, low-effort attacks and makes attempts visible. It does not make LLM output trustworthy. See [SECURITY.md](../../SECURITY.md).

## API

| Endpoint | Purpose |
|---|---|
| `POST /v1/inspect` | Inspection. `200` with `allow` or `block`; `422` invalid request; `413` body over 2 MiB |
| `GET /healthz` | Liveness: the process answers |
| `GET /readyz` | Readiness: a startup self-test redacted known sample values correctly. `503` otherwise |

Errors are RFC 9457 problem details and never echo request content. There is no `/docs` or `/openapi.json`: the contract file is the documentation.

## Develop

​```
cd services/guardrails
uv sync                          # environment from uv.lock
uv run ruff format .             # format
uv run ruff check .              # lint, incl. security rules
uv run mypy                      # strict type check
uv run pytest --cov              # tests + coverage (fails below 90 %)
​```



## Run

​```
uv run uvicorn guardrails.api:app --host 127.0.0.1 --port 8000
​```



| Variable | Default | Purpose |
|---|---|---|
| `LOG_LEVEL` | `INFO` | Log level. Logs contain decisions, finding types and counts, durations — never content |
