# Gateway (.NET 10)

Public API of the system. Implemented in the next step.

**Planned structure**

```
services/gateway/
├── src/
│   ├── Gateway.Api/             # minimal API endpoints, auth, rate limiting, DI wiring
│   ├── Gateway.Core/            # domain: chat request, budgets, audit event, interfaces
│   └── Gateway.Infrastructure/  # providers (Mock, Azure OpenAI, Anthropic), guardrails client
└── tests/
    ├── Gateway.UnitTests/
    └── Gateway.IntegrationTests/  # Testcontainers: real guardrails container
```

`Gateway.Core` has no dependency on ASP.NET Core or any provider SDK — dependencies point inward.
