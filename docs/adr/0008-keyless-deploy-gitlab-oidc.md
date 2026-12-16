# ADR-0008: Keyless deployment via GitLab OIDC

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

Deploying to Azure requires CI to authenticate. Storing a service principal secret in CI/CD variables creates a long-lived credential that can leak through job logs, forks or compromised runners, and must be rotated.

## Decision

- GitLab CI requests a short-lived OIDC token via `id_tokens:` with audience `api://AzureADTokenExchange`.
- Azure trusts it through a **federated identity credential** on a user-assigned managed identity, scoped by subject claim to this project and the protected `main` branch (`project_path:clenkasoft/secure-llm-gateway:ref_type:branch:ref:main`).
- The identity has least-privilege RBAC on the target resource group only (deploy rights; `AcrPush` on the registry).
- Deploy jobs run only on protected branches, in a GitLab environment with required approval for production.

## Alternatives considered

- **Service principal + client secret in CI variables** — long-lived secret; rotation burden.
- **Self-hosted runner with managed identity** — keyless too, but requires operating runner infrastructure for a small project.

## Consequences

- Positive: no Azure credential exists in GitLab; tokens live minutes; access is bound to project and branch.
- Negative: slightly more setup (federated credential in Terraform). Documented in `infra/README.md`.

## Update 2026-12-16: implementation on GitLab Free

Implemented with [ADR-0014](0014-azure-container-apps-deployment.md), with two differences from the decision above:

- **No GitLab environment approval.** Protected environments and deployment approvals are GitLab Premium features. Instead, `terraform apply` is a manual job on `main` that applies exactly the plan shown by the automatic `plan` job.
- **Subject led by the project ID, not the path** (`project_id:<id>:ref_type:branch:ref:main`): a renamed path could be registered by someone else, a project ID is never reused.
- **Federated credential and roles from a bootstrap script, not from Terraform.** The identity the pipeline logs in with cannot be created by that pipeline. A subscription Owner runs `infra/bootstrap/bootstrap.sh` once; it also makes all role assignments, so the deploy identity itself has no right to assign roles. The setup is documented in `infra/README.md`.
