# ADR-0015: Platform and app layers

- **Status:** Accepted (released with v0.7.1, 2026-12-19); the environment in the platform layer, and the stable URL after `apps-destroy`, superseded by [ADR-0018](0018-environment-on-demand.md)
- **Date:** 2026-12-19
- **Supersedes:** the single Terraform state and resource group of [ADR-0014](0014-azure-container-apps-deployment.md), and its decision to ship without a tear-down job

## Context

v0.7.0 deployed everything from one Terraform state into one resource group, `rg-slg-prod`. Before its release a tear-down job (`terraform destroy`) was removed, because walking through it showed that it would delete the container registry too: the next pipeline's publish jobs would have nowhere to copy the images, so the pipeline could not redeploy what it had torn down. The Key Vault, with purge protection, could only come back through an Owner, and a new environment would have changed the public URL (ADR-0014, *Tear-down*).

The cause: the resources have two lifecycles. Network, registry, Key Vault, logs and the Container Apps environment are long-lived and change rarely. The two apps change with every release and are the only part worth tearing down. The bootstrap already gave the Terraform state, which outlives everything, a resource group of its own; that principle was not carried through.

## Decision

Two Terraform root modules, each with its own state and resource group, separated by lifecycle:

| Layer | Folder | State | Resource group | Contents |
|---|---|---|---|---|
| Platform | `infra/platform` | `platform.tfstate` | `rg-slg-prod-platform` | VNet, subnet, NSG, registry, Key Vault, Log Analytics, Container Apps environment |
| Apps | `infra/apps` | `apps.tfstate` | `rg-slg-prod-apps` | `gateway`, `guardrails` |

- **The apps find the platform by name, not through its state.** Data sources read the environment and subnet by their fixed names, and the one registry and the one Key Vault in the platform group by type (a plan stops if there is not exactly one of each). The app layer never reads `platform.tfstate`: it can be planned, applied and destroyed on its own, and the platform's state stays out of its reach.
- **Guards on the platform.** `prevent_destroy` on registry, Key Vault, workspace and environment: a change that would delete or replace one of them stops the plan. There is no pipeline job that destroys the platform; doing so is an Owner action in the runbook.
- **Tear-down for the apps only.** `apps-destroy` (manual) removes the two apps, after a confirmation: the job input `confirm` must be set to `destroy` in the job's start form. A job input, not a variable as first planned: this project lets no one set pipeline variables, which could override any CI variable, and job inputs exist for exactly this case. The registry stays, so the next pipeline publishes and deploys again; the environment stays, so the URL does not change. Tested in both directions before the release.
- **The runtime identity belongs to the platform.** It lives in the platform group, so tearing down the apps never deletes it, nor its role assignments, which only an Owner could restore.
- **Global names follow the platform group.** The suffix of the registry and Key Vault names is derived from the platform group's ID instead of the subscription. The same group always yields the same names, so a vault recovered after a deletion is found again. A group with another name yields new names, which cannot collide with a deleted vault whose name purge protection still reserves.
- **One approval per release.** `apps-plan` does not wait for `platform-apply`: a manual job in its `needs` would make every release wait for two approvals. When both layers change, or on a first build, the platform is applied first and `apps-plan` retried (runbook).
- **Rebuild without a commit.** Signing, publishing and the infrastructure jobs also run in pipelines started with *Run pipeline* on `main`, not only after a merge. Both need the right to merge into the protected branch; schedules and API triggers stay excluded.
- **Repeatable from zero.** [docs/runbooks/azure-from-scratch.md](../runbooks/azure-from-scratch.md) describes building everything from nothing, tearing down the apps, and tearing down everything, with a check after each step. The move to this layout was its first run: `rg-slg-prod` was deleted and the whole deployment rebuilt from the bootstrap.

## Alternatives considered

- **`terraform destroy -target` on the two apps in the single state** — works, but turns an option HashiCorp describes as exceptional into routine, and leaves both lifecycles coupled in one state.
- **Keeping `rg-slg-prod` as the platform group** — avoids a rebuild, but leaves the names uneven (`rg-slg-prod` next to `rg-slg-prod-apps`) and does not prove that the project can be rebuilt from nothing. Azure cannot rename resource groups; moving resources would need state surgery for every resource and the environment's move support is unclear. Rebuilding cost a new URL, new registry and vault names and setting the secrets again, and nothing else, since nothing productive ran on it.
- **`terraform_remote_state` for the apps** — simpler wiring, but gives the app layer read access to the whole platform state.
- **A delete lock on the platform group** — would also block Terraform from removing anything there; `prevent_destroy` guards the same resources without that side effect.

## Consequences

- Positive: tearing down and rebuilding the apps is one manual job each way, with the same URL; the pipeline can always redeploy.
- Positive: the whole deployment is documented and tested as rebuildable from the bootstrap.
- Negative: two states to keep consistent; the apps depend on platform names (`cae-slg-prod`, `vnet-slg-prod`, `snet-apps`) given as variables with defaults, so renaming one means changing both layers.
- Negative: a release that changes both layers needs the platform applied first, by hand.
- Negative: on a first build the publish jobs fail until `AZURE_REGISTRY` names the new registry, and are retried.
- Follow-ups: at team scale a separate deploy identity per layer (the platform's used only by its manual apply); a tested rebuild after a complete tear-down (runbook part C).
