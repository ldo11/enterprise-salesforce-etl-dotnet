# Integration Design Review Checklist

Mark `N/A` if the project has no APIs, external HTTP calls, queues, or webhooks. Cite exact `file:line`.

## 1. API Contracts & Schemas
- [ ] Request and response schemas are explicitly defined (OpenAPI / JSON Schema / Pydantic / Zod / protobuf) and validated at the boundary.
- [ ] HTTP status codes match semantics (`200`, `201`, `204`, `400`, `401`, `403`, `404`, `409`, `422`, `429`, `502`/`503`).
- [ ] Error responses share a consistent envelope (e.g., RFC 9457 Problem Details or `{code, message, details, request_id}`).
- [ ] Unknown or malformed payloads fail cleanly with `400`/`422` instead of `500`.
- [ ] List endpoints use consistent bounded pagination (cursor or limit/offset with enforced max limit) and deterministic sort order.

## 2. Idempotency & Duplicate Handling
- [ ] Non-idempotent writes involving money, orders, or external side effects accept an `Idempotency-Key` (or natural unique key) backed by atomic storage.
- [ ] Retrying the same request with the same key returns the original outcome rather than creating duplicate records/charges.
- [ ] Queue/event consumers tolerate at-least-once delivery (deduplicate by `event_id` or idempotent upsert).

## 3. Timeouts, Retries & Resilience
- [ ] Every outbound HTTP/RPC/DB call sets explicit connect AND read timeouts (never infinite default timeouts).
- [ ] Retries apply **only** to transient failures (`429`, `502`, `503`, `504`, network reset) — never blindly retry `400`/`401`/`403`/`404` or non-idempotent POSTs without an idempotency key.
- [ ] Retries use exponential backoff + jitter and a bounded max attempt count (honoring `Retry-After` when present).
- [ ] Partial outages degrade gracefully (circuit breaker / fallback / clear `503`) rather than cascading thread/worker exhaustion.

## 4. Webhooks & Async Events
- [ ] **Incoming webhooks**: verify HMAC/signature over the raw body using constant-time comparison, check timestamp window against replay attacks, persist/deduplicate `event_id`, and return `2xx` quickly before heavy async processing.
- [ ] **Outgoing webhooks**: sign payloads with rotating secrets, include event ID + timestamp + schema version, retry with backoff, and route persistent failures to a dead-letter queue/log.

## 5. Versioning, Observability & Deprecation
- [ ] Breaking API changes use explicit versioning (URL `/v2/` or version header) with additive-only evolution within a major version.
- [ ] Deprecated endpoints/fields emit deprecation headers/docs and have a defined sunset window.
- [ ] Correlation/request ID (`X-Request-ID` / W3C `traceparent`) propagates across inbound/outbound calls for tracing.
- [ ] Outbound logs record method, host, status, and duration — never auth headers, API keys, or sensitive bodies.
