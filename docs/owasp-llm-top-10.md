# OWASP Top 10 for LLM Applications 2026: mapping

- **Reference:** [OWASP Top 10 for LLM Applications 2026](https://genai.owasp.org/resource/owasp-genai-llm-top-10-2026/), published by the OWASP GenAI Security Project on 4 August 2026. Canonical text per entry: [GitHub, `2026/final/`](https://github.com/GenAI-Security-Project/GenAI-LLM-Top10/tree/main/2026/final).
- **System version:** v1.1.0 (December 2026), with Azure OpenAI as the provider in Azure.
- **Purpose:** check that the [threat model](threat-model.md) misses nothing specific to LLM applications. Threat IDs (`T-GW-11` and so on) and residual risks refer to that document; the evidence for each mitigation is there.
- **Review:** together with the threat model, and when OWASP publishes a new edition.

## What the gateway is, in OWASP's terms

The 2026 list covers the model as a component inside an application. secure-llm-gateway is not the application: it is a control point *between* applications and the model. It sees every prompt and every completion, but it has no tools, no memory, no retrieval, no system prompt of its own, and it does not render or execute output. So for each entry the question is:

1. Does the risk exist at the gateway?
2. Does the gateway reduce it for the applications behind it?
3. What stays with the application or the provider?

## Summary

| Entry | Applies to the gateway | Status | Threats |
|---|---|---|---|
| LLM01:2026 Prompt Injection | Yes | Partly mitigated | T-GW-11, T-PR-02 |
| LLM02:2026 Sensitive Information Disclosure | Yes, the core purpose | Partly mitigated | T-GW-12, T-PR-01, T-PR-02, T-PR-06, T-PR-07, T-TE-01, T-GW-09 |
| LLM03:2026 Excessive Agency | No: no tools | Not applicable; the contract rejects tool definitions | — |
| LLM04:2026 Supply Chain | Yes: software, and the provider and model chosen | Partly mitigated | T-IM-01, T-IM-03, T-CI-03, T-PR-04, T-PR-05, T-PR-09 |
| LLM05:2026 Data and Model Poisoning | No: no training, retrieval or memory | Not applicable | — |
| LLM06:2026 Unbounded Consumption | Yes | Partly mitigated | T-GW-06, T-GW-07, T-PR-03, T-PR-08, T-GR-03, T-TE-03 |
| LLM07:2026 Misinformation | No: the gateway cannot judge correctness | Application's responsibility | — |
| LLM08:2026 Hidden Context Exposure | Barely: no hidden context of its own | Mitigated at the gateway; application's responsibility for its own | T-GW-10 |
| LLM09:2026 Vector and Embedding Weaknesses | No: no embeddings or similarity search | Not applicable | — |
| LLM10:2026 Improper Output Handling | No: the gateway returns JSON and never renders or executes output | Application's responsibility | T-PR-02 |

"Partly mitigated" means a residual risk remains and is listed in section 7 of the threat model.

## LLM01:2026 Prompt Injection

**The risk.** Text the model reads changes its behaviour in ways the developer did not intend. *Direct* injection comes from the user; *indirect* injection comes from content the model ingests, such as documents, web pages or tool results. OWASP states plainly that no filter prevents it reliably: defence is architectural, assuming the instruction boundary will be crossed and limiting what a compromised model can reach.

**At the gateway.**

- Every input message, whatever its role, is checked by guardrails before it reaches the provider; a suspected injection is blocked with 422 (T-GW-11). This covers direct injection and any indirect injection the application has already placed into the messages: the gateway cannot tell them apart and does not need to.
- The check normalises text first (NFKC, removal of invisible characters such as zero-width spaces, case folding), which is one of OWASP's listed measures: `services/guardrails/src/guardrails/injection.py`, `test_injection.py`.
- The architectural part: the model reached through the gateway can do nothing but return text. There are no tools, no credentials in its context and no memory, so a successful injection's blast radius is the completion itself.
- Unknown roles are rejected rather than mapped to `user`, so text cannot be smuggled in under an unexpected role: `ChatRequestValidator.cs`, `ChatEndpointTests.cs` (`Invalid_requests_return_400`).

**Remains.** Detection is heuristic and can be bypassed by rephrasing; completions are not checked for injection (residual risk 1). The applications must treat completions as untrusted (see LLM10).

## LLM02:2026 Sensitive Information Disclosure

**The risk.** Confidential, personal or proprietary data leaks through any channel: the answer, logs, reasoning traces, retrieved documents, token-length patterns. OWASP's foundational measures include scrubbing personal data, minimising context sent to external providers, keeping secrets out of prompts, per-user query budgets, restricted logs and no-train / no-retain provider terms. It notes that sanitisation should use classifiers, not regular expressions alone.

**At the gateway.** This is what the gateway exists for.

- Personal data is replaced by typed placeholders before the prompt leaves (T-GW-12); placeholders are never re-hydrated, so no mapping exists to leak (T-PR-01).
- Completions are redacted the same way (T-PR-02).
- No content in logs, audit events, spans or metrics, tested by searching every signal for the personal data sent (T-TE-01); errors expose types only (T-GW-09). The provider's error messages, which can quote the prompt, are dropped in the adapter (T-PR-06).
- Provider terms: Azure OpenAI does not use prompts or completions to train models, and the Data Zone Standard deployment keeps processing in the EU data zone (T-PR-01).
- Per-client token budgets (T-GW-07).
- The API returns no log-probabilities or confidence scores, which OWASP lists under hardening.

**Remains.**

- The detectors are deterministic (e-mail, phone, IBAN, card): names, free-form addresses and credentials are not detected (residual risk 2). OWASP's "classifiers, not regex alone" is the named-entity detection listed as the next step there.
- No-retain is not met by default: Azure may keep redacted prompts and completions temporarily for abuse monitoring; switching it off needs Microsoft's approval (T-PR-07, accepted).
- Token-length side channels are not addressed.

## LLM03:2026 Excessive Agency

**The risk.** A system takes damaging actions because the model's tools give it more functionality, permissions or autonomy than needed.

**At the gateway.** Not applicable. The chat contract has no tools, functions or actions, and unknown JSON fields are rejected with 400, so a client cannot pass tool definitions through (`Program.cs`: `UnmappedMemberHandling.Disallow`; `Invalid_requests_return_400`). Authorization is enforced in code from the validated key or token, never by the model (T-GW-10), which is OWASP's "complete mediation".

**Remains.** If an application gives a model tools, that risk lives in the application. Adding tool calling to the gateway would make this entry, and the OWASP Top 10 for Agentic Applications, apply; it needs a new ADR and a revision of both documents.

## LLM04:2026 Supply Chain

**The risk.** Compromised training data, models, adapters, packages, serving frameworks, deployment platforms, or a provider's terms.

**At the gateway.**

- Software components: lock files with hashes, image digests, Renovate with a minimum release age, vulnerability scans (T-CI-03, T-IM-03).
- OWASP's "signed SBOM" and "provenance with signing, hashes and immutable references": SBOMs are attached and signed, images are signed keyless and verified before deployment, Terraform deploys by digest only (T-IM-01).
- No model, adapter or weights are hosted, so the model-specific parts of this entry do not apply.
- The provider and model are a reviewed decision (ADR-0017): a model offered by Microsoft in the EU data zone, chosen from Azure's own list, pinned by name and version with automatic upgrades off (T-PR-09). The provider is reached keyless, at the account's own endpoint (T-PR-04, T-PR-05).

**Remains.** Dependencies can still be compromised before anyone knows (T-CI-03, partly mitigated). The model itself is a black box: its behaviour is the provider's responsibility, and a model retired by Microsoft has to be replaced by a merge request.

## LLM05:2026 Data and Model Poisoning

**The risk.** Durable corruption of training or fine-tuning data, RAG stores, learning pipelines, model artifacts or agent memory.

**At the gateway.** Not applicable: no training, fine-tuning, retrieval, memory or feedback loop. Because prompts and completions are never stored ([ADR-0004](adr/0004-no-prompt-persistence.md)), the gateway cannot become a source of poisoned data for anyone else either. Poisoning of the provider's own model is outside the gateway's reach.

## LLM06:2026 Unbounded Consumption

**The risk.** Uncontrolled inference that disrupts availability, runs up cost ("denial of wallet") or allows cloning the model by mass querying. OWASP's measures include rate limiting, input size validation, hard spending caps, resource allocation, graceful degradation and limited queues.

**At the gateway.**

- Rate limiting per client and per IP for unauthenticated requests (T-GW-06).
- Input size validation before any expensive work: message count, characters, model name length, `max_tokens` ≤ 4,096; guardrails has its own body and character limits (T-GW-07, T-GR-03).
- Hard spending cap: a daily token budget per client, reserved before the provider call, released if nothing was billed, and charged with the provider's actual usage otherwise (T-GW-07, T-PR-03, T-PR-08). On Azure's side the deployment's capacity is a second, hard ceiling (T-PR-08).
- Reasoning models spend output tokens before they answer: a request whose `max_tokens` is used up without an answer gets its own `422 output-limit-reached`, is charged, and is not retried (T-PR-08).
- Resource allocation: at most two replicas in Azure.
- Graceful degradation: timeouts, retries and a circuit breaker; guardrails down means 503, not a queue (T-GW-13, T-PR-03).
- Model extraction: no log-probabilities are returned, and every client is bound by its budget.

**Remains.** Rate limits and budgets are per replica and in memory (residual risk 7). A distributed flood is slowed only per IP and could exhaust the telemetry ingestion cap (residual risk 5).

## LLM07:2026 Misinformation

**The risk.** Credible but wrong, incomplete or misleading output drives a decision or an action.

**At the gateway.** The gateway cannot know whether a completion is true, and does not claim to. This is the application's responsibility: grounding, verification before acting and limiting the blast radius are measures that need the application's context. The audit trail records which client, model and outcome each request had, which helps investigate a bad decision afterwards (T-GW-08), without storing the content.

## LLM08:2026 Hidden Context Exposure

**The risk.** Extraction or inference of context the model sees but the user does not, such as system prompts, policy text or tool schemas, when it holds secrets or logic that security relies on. OWASP's measures: keep sensitive data out of hidden context, use deterministic guardrails for behaviour control, and enforce authorization independently of the model.

**At the gateway.** The gateway adds no hidden context: it forwards exactly the messages the client sent, after redaction. Its security decisions (authentication, limits, budgets, blocking) are deterministic code and never depend on what the model says (T-GW-10). These are OWASP's second and third measures.

**Remains.** A client's own system messages are the client's hidden context. The gateway redacts personal data in them but does not detect credentials or other secrets placed there.

## LLM09:2026 Vector and Embedding Weaknesses

**The risk.** Weaknesses in embedding and similarity search, mainly in RAG, agent memory and semantic caches.

**At the gateway.** Not applicable: no embeddings, vector store, semantic cache or retrieval. If a semantic cache were ever added to reduce cost, this entry would apply to it.

## LLM10:2026 Improper Output Handling

**The risk.** Model output used unsafely by the next component: rendered in a browser (cross-site scripting), passed to a shell, a database or an e-mail template, written to a terminal or log with control sequences, or auto-fetched by a renderer. OWASP's guidance is to treat the model as an untrusted user and validate and encode at each sink.

**At the gateway.** The gateway itself is not a sink. It serialises completions into JSON, which escapes them correctly, and it never renders, executes, logs or audits the content. Completions are redacted for personal data (T-PR-02), but not sanitised for HTML, SQL, shell or control characters: the gateway cannot know where an application will use the text, and encoding is context-specific.

**Remains.** Every application behind the gateway must validate and encode completions for its own sinks. This is stated in the threat model as an assumption (residual risk 1) and should be part of any integration guide.
