# ADR-0018: Container Apps environment on demand

- **Status:** Accepted (2026-12-26, for v1.1.0; migrated and tested in Azure, see [Migration](#migration-once))
- **Date:** 2026-12-25
- **Supersedes:** in [ADR-0015](0015-platform-and-app-layers.md), the Container Apps environment as part of the platform layer, its `prevent_destroy`, and the stable URL after `apps-destroy`

## Context

ADR-0015 put the Container Apps environment into the long-lived platform layer, on the assumption that it costs nothing without replicas (ADR-0014, *Tear-down*: "the environment on the Consumption plan costs nothing without replicas"; `infra/README.md` said the same). Cost Management showed otherwise: with a custom virtual network, Azure creates a Standard load balancer and two public IPs for the environment in its managed resource group (`ME_cae-slg-prod_…`), billed by the hour whether any replica runs or not. About 20 EUR a month, the largest fixed item of the deployment.

The deployment is a showcase, tested on demand, not a service with users. Paying for an idle environment around the clock buys nothing. Constraints that stay: no pipeline variables (the project allows no one to set them), every change through a merge request, the outbound restrictions of the subnet from the first container on, and no secrets in Terraform state.

## Decision

**The environment belongs to the app layer.** It is created and destroyed with the two apps, by the jobs that already exist:

- **Stop a test session:** `apps-destroy` (manual, input `confirm` = `destroy`) removes both apps **and** the environment, with its load balancer and public IPs.
- **Start one:** a pipeline on `main` (merge or *Run pipeline*), then `apps-apply` after reading `apps-plan`. 10 to 20 minutes, mostly the environment.

Details:

- **The environment lives in `rg-slg-prod-apps`,** next to what it hosts, and uses the platform's subnet (`snet-apps`), found by name like everything else from the platform. The subnet keeps its NSG between sessions, so the first container of a new environment already runs with the outbound allow list. The deploy identity's `Contributor` on the platform group covers joining the subnet; no new role assignment.
- **The platform keeps everything that costs little or nothing when idle,** or must not be recreated: network, registry, Key Vault, Log Analytics, Application Insights, Azure OpenAI, the runtime identity.
- **The platform's environment is destroyed once, on purpose,** through `removed` blocks with `destroy = true` instead of silently deleting the resource: the plan states the intent, and the blocks can go once applied.
- **No keys in the apps state.** The environment's diagnostic setting needs the workspace ID. The `azurerm_log_analytics_workspace` data source always reads the workspace's shared keys (azurerm 5.16.0) and would store them in the apps state, so the workspace is found by type with `azurerm_resources`, which reads names and IDs only.
- **The repository describes a running deployment;** whether it runs at the moment is decided by the manual jobs. Every pipeline on `main` plans the environment and the apps; nothing happens until someone starts `apps-apply`.

### Migration (once)

The environment cannot move between states: the platform must destroy its copy before the app layer can create one under the same name, and the apps must be gone before the environment can be destroyed.

1. In the pipeline of the merge: `apps-destroy` removes the apps (the environment is not yet in the apps state).
2. In the same pipeline: `platform-apply` destroys the platform's environment and its diagnostic setting. Its saved plan stays valid, since `apps-destroy` does not touch the platform state.
3. Now or at the next test session, in a **new** pipeline (the merge pipeline's `apps-plan` was made before step 1, so Terraform refuses it): `apps-apply` creates the environment and the apps in the app layer.

Done on 25 and 26 December 2026. Deleting the environment took longer than the jobs' 20-minute timeout at the time, so `platform-apply` was cut off while Azure finished the delete; a new pipeline's plan then found it gone and only updated the state. The jobs that create or delete the environment have had a 60-minute timeout since. The first `apps-apply` created the environment in `rg-slg-prod-apps` with a new default domain, and chat requests through it worked, including the `output-limit-reached` outcome of ADR-0017. The `removed` blocks were deleted from `infra/platform` afterwards.

## Alternatives considered

- **A platform variable that switches the environment on and off** — the switch would have to live in a committed file (pipeline variables are disabled), so every test session would need a merge request, and any pipeline planning the platform with the switch on would recreate the environment.
- **Azure-managed network instead of the custom VNet** — no load balancer to pay for, but no NSG with an outbound allow list and no service endpoints for Key Vault and Azure OpenAI: the network controls of ADR-0014 and ADR-0017 would go.
- **Keep it running** — about 20 EUR a month for an idle demo.
- **A custom domain on the environment, for a stable URL** — possible later (free managed certificate, a CNAME, rebinding on each start); not needed for on-demand tests.

## Consequences

- Positive: between test sessions the deployment's fixed cost is the registry; Key Vault, logs and Azure OpenAI are billed by use.
- Positive: no new jobs, toggles or roles; the existing manual jobs and their safeguards (job input, saved plans) do the work.
- Negative: **the gateway's URL changes with every start** (new environment, new default domain). `apps-apply` prints it; documents must not promise a fixed URL.
- Negative: starting a session takes 10 to 20 minutes, stopping 20 minutes or more (deleting the environment took over 18 minutes on 25 Dec 2026), plus a cold start of the apps (about 70 seconds) on the first request. The jobs that create or delete the environment have a 60-minute timeout instead of the template's 20.
- Negative: that time is spent waiting in CI jobs, so each session costs runner minutes (roughly 30 to 45 for start and stop together), counted against the namespace's compute quota.
- Negative: the subnet is released by Azure some time after the environment is deleted; a start right after a stop may have to be retried.
- Corrects ADR-0014 (*Tear-down*, "costs nothing without replicas") and `infra/README.md`.
- Follow-ups: a custom domain if a stable URL is ever needed; a scheduled `apps-destroy` as a safety net if a session is forgotten.
