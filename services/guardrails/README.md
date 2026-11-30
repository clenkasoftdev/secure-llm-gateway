# Guardrails (Python 3.13)

Internal, stateless inspection service. Implemented in a later step.

**Planned structure**

```
services/guardrails/
├── pyproject.toml           # uv-managed; ruff, mypy --strict, pytest configured here
├── src/guardrails/
│   ├── api.py               # FastAPI app, /v1/inspect, health probes
│   ├── models.py            # Pydantic v2 models mirroring the OpenAPI contract
│   ├── detectors/           # Detector protocol + email, iban, card, phone
│   ├── injection.py         # prompt-injection heuristics
│   └── redaction.py         # placeholder numbering, overlap resolution
└── tests/
    ├── detectors/           # table-driven tests per detector
    └── test_contract.py     # app schema vs contracts/guardrails.openapi.yaml
```
