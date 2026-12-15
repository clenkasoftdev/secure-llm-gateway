# Security Policy

## Reporting a vulnerability

Please **do not** open a public issue. Report vulnerabilities via GitLab's confidential issues (tick *"This issue is confidential"*) or by e-mail to the maintainer listed on the project page. You will receive an acknowledgement within 5 working days.

## Security design summary

- Guardrails **fail closed** — no inspection, no egress ([ADR-0005](docs/adr/0005-guardrails-fail-closed.md)).
- Prompts and completions are **never persisted**; audit events hold metadata only ([ADR-0004](docs/adr/0004-no-prompt-persistence.md)).
- Guardrails service is internal-only; not reachable from the internet.
- No long-lived deployment credentials; CI uses OIDC workload identity federation ([ADR-0008](docs/adr/0008-keyless-deploy-gitlab-oidc.md)).
- Containers run as non-root on minimal base images; images are scanned, carry an SBOM and are signed.
- Every merge request must pass CI: tests with coverage gates, dependency audits (`pip-audit`, `dotnet list package --vulnerable`), SAST and Secret Detection. A security gate fails the pipeline on any detected secret and on SAST findings rated High or above ([ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)). Dependency audits also run weekly on `main`.

## Known limitations

- PII detection is deterministic (e-mail, IBAN, card numbers, phone). Names and free-form postal addresses are **not** detected in v1 ([ADR-0009](docs/adr/0009-deterministic-pii-detectors-first.md)).
- Prompt-injection detection is heuristic and can be bypassed; it reduces risk, it does not eliminate it. Downstream systems must not grant LLM output elevated trust.
- Rate limits and token budgets are held in memory per gateway replica: with N replicas a client can get up to N times its allowance, and a restart resets budget usage. A shared store (e.g. Redis) behind the same interfaces is the documented next step.
- Per-IP rate limiting of unauthenticated requests needs the real client address. Behind a reverse proxy, forwarded headers must be configured (planned with the Azure infrastructure); until then all such requests share one bucket.
- API keys are bearer credentials: whoever holds a key can use it until it is removed from configuration. Rotating the pepper invalidates all keys ([ADR-0011](docs/adr/0011-api-key-authentication.md)).
- SAST (Semgrep) cannot fully parse C# 12 primary constructors; a few declarations are only partly analysed. The .NET analyzers in the build cover C# with the real compiler.
- Secret Detection scans each merge request's commits, not the whole history. A full-history scan is part of the release checklist before the repository is made public.
- CI images are pinned by minor version, not yet by digest (planned with the supply-chain milestone).
A STRIDE threat model and an OWASP Top 10 for LLM Applications mapping will be added under `docs/`.
- Phone numbers are detected only with a phone-specific signal (`+`, a leading trunk `0`, an area code in parentheses, or the North American `555-123-4567` layout). Plain digit runs are not treated as phone numbers, to avoid flagging order numbers and references.
