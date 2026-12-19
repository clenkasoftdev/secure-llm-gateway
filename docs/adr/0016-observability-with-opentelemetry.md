# ADR-0016: Observability with OpenTelemetry

- **Status:** Accepted (released with v0.8.0, 2026-12-19)
- **Date:** 2026-12-19

## Context

Until v0.7.1 the services wrote metadata-only logs and nothing else. A request crossing gateway, guardrails and the provider could not be followed as one unit, there were no metrics, and the architecture documents marked telemetry as *planned*.

Telemetry is also the most common way prompts leak into third-party systems: span attributes, exception messages and log fields end up in vendors' backends. Everything here has to respect ADR-0004 (no content is ever kept) and the project's other rules: no keys, Entra ID wherever Azure allows it, product telemetry off, no extra cost.

## Decision

**OpenTelemetry in both services, vendor-neutral in the code, one exporter chosen by configuration.**

### What is measured

- **Traces:** one trace per request across both services. Automatic instrumentation for ASP.NET Core, HttpClient and FastAPI; W3C `traceparent` carries the context from gateway to guardrails. Our own spans: `guardrails.inspect` per direction (gateway), `chat {model}` for the provider call, and `inspect` inside guardrails. Health probes produce no spans; FastAPI's per-message ASGI spans (`http receive`, `http send`) are switched off, so a request has 10 spans that all carry information.
- **GenAI semantic conventions** on the provider span and the token metric (`gen_ai.operation.name`, `gen_ai.provider.name`, `gen_ai.request.model`, `gen_ai.usage.*`, `gen_ai.client.token.usage`), so GenAI-aware backends read them without configuration. The conventions are still marked *development*: names may change with a later version.
- **Metrics:** `slg.chat.requests` by outcome (the same outcome as the audit event), `slg.guardrails.findings` and `slg.guardrails.blocks` (gateway), `slg.guardrails.inspections`, `slg.guardrails.detected` and `slg.guardrails.inspection.duration` (guardrails), `gen_ai.client.token.usage` by model, token type and client; plus the built-in HTTP and .NET runtime metrics. Histogram buckets are set explicitly: inspection time in seconds from 0.5 ms, tokens in powers of 4 as the conventions recommend.
- **Logs:** the existing log calls also go out through OpenTelemetry, each with its trace ID. Their content does not change: metadata only.

### Privacy (ADR-0004)

- **No message content in any signal.** Spans, metrics and logs carry types, counts, decisions, reasons, model and provider names, token numbers and the client ID. `gen_ai.input.messages`, `gen_ai.output.messages` and `gen_ai.system_instructions`, opt-in in the conventions, are ruled out.
- **Errors by type only.** A provider error or a detector bug can quote the prompt. Our spans record the exception type; the ASP.NET Core and HttpClient instrumentations replace their status text with the type. Guardrails catches inspection errors itself and answers 500, because the FastAPI instrumentation would otherwise record the exception message on the server span; the contract documents the 500, and the gateway fails closed on it as on any failure (ADR-0005).
- **Metric attributes only from bounded sets** (outcome, type, reason, client ID), never from request content.
- **Tested in both services:** requests containing an e-mail address, an IBAN, a card number and injection text; every span name, status, attribute and event and every metric attribute is searched for them. The gateway test deliberately lets IBAN and card number reach the Mock provider unredacted, so a leak from the provider path would be caught. A second test asserts one trace across inspection and provider call; guardrails has a test that it continues a gateway-style `traceparent`.

### Export, chosen once at startup

| Configured | Exporter | Used |
|---|---|---|
| `APPLICATIONINSIGHTS_CONNECTION_STRING` (with `AZURE_CLIENT_ID`) | Azure Monitor, authenticated with the app's managed identity | Azure |
| otherwise `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP over HTTP | `compose.observability.yaml`, later the home lab |
| neither | none: nothing leaves the process | tests, the plain compose stack |

The code uses only the OpenTelemetry API; the exporter is wired in one place per service (`TelemetrySetup.cs`, `telemetry.py`). In guardrails the Azure packages are imported only in the Azure branch.

### Azure

- **Application Insights** `appi-slg-prod` in the platform layer, workspace-based: data is stored in the existing Log Analytics workspace, under its retention (30 days) and daily cap, with no separate bill.
- **Entra ID only:** `local_authentication_enabled = false`; the runtime identity has *Monitoring Metrics Publisher* on the platform group (bootstrap); the built-in policy *Application Insights components should block non-Azure Active Directory based ingestion* is assigned with effect Deny (`deny-appi-local-auth`). The connection string is therefore an address and not a credential. Terraform reads it by name in the app layer, marks it sensitive, and stores it in the apps state; given the above, that does not break the rule that secrets never reach Terraform state.
- **Product telemetry off:** the exporters' own usage reporting to Microsoft ("statsbeat") is disabled with `APPLICATIONINSIGHTS_STATSBEAT_DISABLED_ALL`; Live Metrics is off.
- **Nothing outside Terraform:** the provider feature `disable_generated_rule` stops Azure from adding a "Failure Anomalies" alert rule, with e-mail notifications, next to Application Insights.
- **Network:** no change. The NSG already allowed `AzureMonitor` (ingestion) and `AzureActiveDirectory` (tokens).
- **Client IPs** are masked by Application Insights (the default, set explicitly).

### Locally

`compose.observability.yaml`, merged with `compose.yaml` on demand, adds `grafana/otel-lgtm` (OpenTelemetry Collector, Prometheus, Tempo, Loki and Grafana in one development image) and points both services at it. A provisioned dashboard shows requests, findings, blocks, latency, inspection time, tokens, traces and logs. Grafana runs with anonymous **Editor** instead of the image's Admin, on `127.0.0.1` only, with usage reporting, update checks and news off. Without the file the services export nothing.

## Alternatives considered

- **The managed OpenTelemetry agent of the Container Apps environment** (apps send pure OTLP, Azure forwards it): no Azure code in the apps, but it sends no metrics to Application Insights, and it needs Application Insights with local authentication, i.e. an ingestion key in the environment's configuration and Terraform state. That would break "Entra ID only" and lose the metrics.
- **Our own OpenTelemetry Collector as a container app**: fully vendor-neutral, but a permanently running replica exceeds the free grant of the Consumption plan.
- **The Azure Monitor distribution** (`Azure.Monitor.OpenTelemetry.AspNetCore`, `azure-monitor-opentelemetry`): brings its own instrumentation and sampling choices. The plain exporters keep those decisions in our code.
- **Langfuse** (LLM observability): its value lies in seeing prompts and completions, which this gateway must never keep; self-hosting needs Postgres, ClickHouse, Redis and object storage, far beyond the budget; its cloud service would mean a third party and an API key. The GenAI conventions keep it possible as an OTLP destination for teams behind the gateway, on their own side.
- **Locally: a separate collector with separate backends** (more realistic, much more configuration) or the **.NET Aspire dashboard** (lighter, no Grafana, no lasting dashboards).

## Consequences

- Positive: one trace per request across both services, locally and in Azure; metrics per outcome, finding type, block reason and client; logs linked to traces. No new secret, no new cost line.
- Positive: the privacy rule now covers telemetry and is enforced by tests in both services.
- Negative: heavier images. The gateway adds the OpenTelemetry SDK (1.22.0), the Azure Monitor exporter (1.10.0) and `Azure.Identity` (1.21.0); guardrails adds `azure-identity` with `cryptography` and `msal`, and the exporter with `psutil`. More dependencies to scan and keep current.
- Negative: the Python Azure Monitor exporter is still a beta (1.0.0b61) and pins the OpenTelemetry SDK minor it supports, so guardrails is on SDK 1.45 while 1.46 exists. Renovate groups "OpenTelemetry (.NET)" and "OpenTelemetry (Python)" move the packages together. Microsoft's own stable distribution depends on the same beta.
- Negative: the two exporters build the Application Insights role name differently from the same attributes (`[secure-llm-gateway]/gateway`, `secure-llm-gateway.guardrails`). Both are correct and the application map shows them; unifying would mean dropping `service.namespace`, which also labels the metrics locally.
- Lessons: the Python SDK's default histogram buckets are made for milliseconds, so a histogram in seconds needs its own buckets (the first dashboard showed a 4.75 s "p95" for millisecond inspections). And `rate()` and `increase()` need two samples: with a handful of local requests, counters show near zero, so the local dashboard shows totals since start.
- Follow-ups: a real provider (Azure OpenAI with managed identity) will make the provider span and token metrics meaningful; sampling once traffic is real.

### IaC findings

The new compose file adds findings; all accepted and marked in the code (`kics-scan ignore-line`, reason above it):

| Finding (KICS) | Where | Reason |
|---|---|---|
| Security Opt Not Set, Healthcheck Not Set, Container Capabilities Unrestricted (Medium) | `compose.observability.yaml`, `gateway` and `guardrails` | An override file: these services get `security_opt`, `cap_drop` and their health checks from `compose.yaml`, which this file is merged into. KICS reads each file on its own. |
| Container Capabilities Unrestricted (Medium) | `compose.observability.yaml`, `lgtm` | Development tool, not deployed, published on `127.0.0.1` only. The image runs its components as root and has not been tested with all capabilities dropped; `no-new-privileges`, memory and PID limits apply. |
| Virtual Network with DDoS Protection Plan disabled (Info) | `infra/platform/network.tf` | Accepted in ADR-0014; the marking was lost when the file moved to `infra/platform` (ADR-0015) and is restored. |
