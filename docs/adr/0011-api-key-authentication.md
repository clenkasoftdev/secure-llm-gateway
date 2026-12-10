# ADR-0011: API keys as prefixed random tokens, stored as peppered HMAC

- **Status:** Accepted
- **Date:** 2026-12-10

## Context

Clients need a simple way to authenticate machine-to-machine, also outside Azure (local runs,
other clouds, CI). The gateway must resolve each request to a client ID for rate limits, budgets
and audit. Stored key material must not be usable if the configuration or a database leaks.

## Decision

- **Format:** `slg_<keyId>.<secret>`
  - `slg_` prefix: identifies the token type (routing between API key and JWT on the same
    `Authorization: Bearer` header) and makes leaked keys detectable by secret scanners.
  - `keyId`: 8 random bytes, 16 hex characters, public. Selects the stored entry in O(1).
  - `secret`: 32 random bytes from a CSPRNG, 43 base64url characters.
- **Storage:** only `keyId`, `clientId` and `HMAC-SHA256(pepper, secret)`. The pepper is a
  separate secret of at least 32 bytes, held in a secret store (Key Vault in Azure, user secrets
  or environment locally), never in the key table or in committed files.
- **Verification:** exact-length format check first; then HMAC and
  `CryptographicOperations.FixedTimeEquals`. An unknown key ID still costs one HMAC and one
  comparison against a decoy, so timing does not reveal which key IDs exist.
- **Issuance:** `tools/new-api-key.cs` prints the key once and the configuration entry.
  The key itself is never stored.

## Alternatives considered

- **bcrypt / Argon2:** designed for low-entropy passwords; deliberately slow. With 256-bit random
  secrets, guessing is infeasible anyway, so a slow hash would only add latency to every request.
- **Plain SHA-256:** a leaked table would allow offline confirmation of a guessed or stolen key.
  The pepper prevents that as long as it is stored separately.
- **Opaque keys looked up by full value:** requires storing the key or scanning all hashes.
- **Only Entra ID JWT:** strongest in Azure, but excludes simple local and non-Azure clients.
  Both schemes are supported; both resolve to the same client ID.

## Consequences

- Positive: keys are cheap to verify, useless if the key table leaks, recognisable if leaked.
- Negative: rotating the pepper invalidates all keys. Rotation therefore means issuing new keys
  per client; supporting two peppers during a transition is a possible follow-up.
- Negative: keys are bearer credentials. Anyone holding one can use it until it is removed from
  configuration; there is no per-request signature.
