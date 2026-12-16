# Security Policy

## Reporting a vulnerability

Please **do not** open a public issue. Report vulnerabilities via GitLab's confidential issues (tick *"This issue is confidential"*) or by e-mail to the maintainer listed on the project page. You will receive an acknowledgement within 5 working days.

## Security design summary

- Guardrails **fail closed** — no inspection, no egress ([ADR-0005](docs/adr/0005-guardrails-fail-closed.md)).
- Prompts and completions are **never persisted**; audit events hold metadata only ([ADR-0004](docs/adr/0004-no-prompt-persistence.md)).
- Guardrails service is internal-only; not reachable from the internet.
- No long-lived deployment credentials; CI uses OIDC workload identity federation ([ADR-0008](docs/adr/0008-keyless-deploy-gitlab-oidc.md)).
- Containers run as non-root (numeric UID) on chiseled / distroless images with no shell and no package manager, with a read-only root file system and all capabilities dropped ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)).
- Every image is scanned (Trivy) before it can be signed; the pipeline fails on fixable vulnerabilities rated High or above. Each image carries a CycloneDX SBOM.
- Images built on `main` are signed keyless with cosign (Sigstore); the SBOM is attached as a signed attestation. Release tags promote exactly these images after verifying their signature, without rebuilding. See [Verifying an image](#verifying-an-image).
- Dependencies and base images are pinned (lock files, central package versions, image digests) and kept current by Renovate through merge requests that pass the full pipeline. The bot's token lives in a separate project; this one holds no API token.
- Every merge request must pass CI: tests with coverage gates, dependency audits (`pip-audit`, `dotnet list package --vulnerable`), SAST and Secret Detection. A security gate fails the pipeline on any detected secret and on SAST findings rated High or above ([ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)). New CVEs in dependencies are reported by Renovate's vulnerability alerts as fix merge requests.

## Verifying an image

Released images are in this project's container registry, tagged with the version. A valid signature proves that the image was built by this project's pipeline on `main`:

```bash
image=registry.gitlab.com/clenkasoft/secure-llm-gateway/gateway:v0.6.0   # or .../guardrails:v0.6.0
identity='https://gitlab.com/clenkasoft/secure-llm-gateway//.gitlab-ci.yml@refs/heads/main'

cosign verify "$image" \
  --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com

# the SBOM, signed by the same identity
cosign verify-attestation "$image" --type cyclonedx \
  --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com
```

The registry is private until the project becomes public (v1.0); until then, pulling needs a GitLab login with access to the project.

## Known limitations

- PII detection is deterministic (e-mail, IBAN, card numbers, phone). Names and free-form postal addresses are **not** detected in v1 ([ADR-0009](docs/adr/0009-deterministic-pii-detectors-first.md)).
- Phone numbers are detected only with a phone-specific signal (`+`, a leading trunk `0`, an area code in parentheses, or the North American `555-123-4567` layout). Plain digit runs are not treated as phone numbers, to avoid flagging order numbers and references.
- Prompt-injection detection is heuristic and can be bypassed; it reduces risk, it does not eliminate it. Downstream systems must not grant LLM output elevated trust.
- Rate limits and token budgets are held in memory per gateway replica: with N replicas a client can get up to N times its allowance, and a restart resets budget usage. A shared store (e.g. Redis) behind the same interfaces is the documented next step.
- Per-IP rate limiting of unauthenticated requests needs the real client address. Behind a reverse proxy, forwarded headers must be configured (planned with the Azure infrastructure); until then all such requests share one bucket.
- API keys are bearer credentials: whoever holds a key can use it until it is removed from configuration. Rotating the pepper invalidates all keys ([ADR-0011](docs/adr/0011-api-key-authentication.md)).
- SAST (Semgrep) cannot fully parse C# 12 primary constructors; a few declarations are only partly analysed. The .NET analyzers in the build cover C# with the real compiler.
- Secret Detection scans each merge request's commits, not the whole history. A full-history scan is part of the release checklist before the repository is made public.
- There is no scheduled re-scan. New CVEs in transitive NuGet packages and in the OS packages of released images surface at the next pipeline (any merge request or base-image update), not when they are published ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)).
- The container scan ignores vulnerabilities without an available fix; they are listed in the scanner output and the SBOM, but do not fail the pipeline.
- Signatures are recorded in Sigstore's public transparency log: the project path, branch, commit and pipeline ID of each signed image are public.

A STRIDE threat model and an OWASP Top 10 for LLM Applications mapping will be added under `docs/`.
