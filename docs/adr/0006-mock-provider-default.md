# ADR-0006: Mock provider as the default

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

The project must be runnable and fully testable by anyone — reviewers, CI, new contributors — without provider accounts, API keys or cost. Tests that call real providers are slow, flaky and non-deterministic.

## Decision

- `ILlmProvider` abstraction with three implementations: `MockProvider`, `AzureOpenAiProvider`, `AnthropicProvider`.
- `MockProvider` is the default. It is deterministic: it echoes the (redacted) prompt it received and reports token usage computed from input length. This makes it a test oracle — tests can assert exactly what the provider saw.
- Real providers are enabled only via configuration and are exercised by an optional, manually triggered CI job.

## Alternatives considered

- **Recorded HTTP fixtures (VCR-style)** — useful for provider adapters, and used for their unit tests; insufficient as the default runtime.
- **Local open-weights model** — heavy (GBs), slow in CI, non-deterministic.

## Consequences

- Positive: `docker compose up` works offline; CI needs no secrets; end-to-end tests can prove that redacted values never reach the provider.
- Negative: real provider behaviour (errors, rate limits, streaming quirks) is covered only by adapter tests with fixtures and the optional live job.
