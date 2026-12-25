# Database Design Review Checklist

Mark `N/A` if the project has no persistent database layer. Cite exact schema/migration/query `file:line`.

## 1. Schema & Data Types
- [ ] Primary keys are immutable and appropriately typed (UUID/ULID or bigint sequence — avoid mutable natural keys like email).
- [ ] Monetary values use integer minor units or fixed-precision `DECIMAL`/`NUMERIC` (never IEEE-754 `FLOAT`/`DOUBLE`).
- [ ] Timestamps are stored in UTC with explicit timezone type (`TIMESTAMPTZ` / ISO-8601 UTC).
- [ ] Columns have accurate `NULL` / `NOT NULL` semantics and explicit sensible defaults.
- [ ] Free-form `JSON`/`JSONB` is not used to hide relational fields that are frequently filtered, joined, or constrained.

## 2. Integrity & Constraints
- [ ] Foreign keys enforce referential integrity with deliberate `ON DELETE` behavior (`CASCADE` vs `RESTRICT` vs `SET NULL`).
- [ ] Uniqueness invariants (emails, slugs, idempotency keys, composite tenant+code) are enforced by DB `UNIQUE` constraints — not only app-level `SELECT` checks (race condition!).
- [ ] `CHECK` constraints protect domain boundaries (e.g., `amount >= 0`, `status IN (...)`, `start_at < end_at`).
- [ ] Multi-tenant tables carry non-null `tenant_id` (or `org_id`) and enforce scoping in every query/constraint (or Row-Level Security).

## 3. Migrations & Rollout Safety
- [ ] All schema changes are tracked in versioned, ordered migrations (never ad-hoc manual edits).
- [ ] Migrations are reversible or paired with an explicit rollback/forward-fix plan.
- [ ] Expand-and-contract pattern used for breaking renames/drops so running old app instances do not crash during deploy.
- [ ] Large-table index creation avoids full-table write locks (e.g., Postgres `CREATE INDEX CONCURRENTLY`).
- [ ] Backfills are batched/idempotent rather than giant single-transaction updates.

## 4. Indexing & Query Performance
- [ ] Every foreign key and hot `WHERE` / `ORDER BY` / `JOIN` column has a matching index (leading column matches leftmost query predicate).
- [ ] **No N+1 queries**: list endpoints eager-load, join, or batch relations rather than querying inside a loop.
- [ ] List queries use bounded pagination (`LIMIT`/cursor) — no unbounded `SELECT *` on growing tables.
- [ ] Leading-wildcard `LIKE '%term%'` on large tables is backed by full-text/trigram index or dedicated search.
- [ ] Query plans (`EXPLAIN ANALYZE`) checked for new hot queries.

## 5. Transactions, Concurrency & Lifecycle
- [ ] Multi-step state changes execute inside an explicit transaction with proper rollback on error.
- [ ] Balance/inventory/quota updates use atomic SQL updates or row-level locks (`SELECT ... FOR UPDATE`) to prevent lost updates.
- [ ] Connection pool sizing and statement timeouts are explicitly configured.
- [ ] Soft-delete (`deleted_at`) vs hard-delete policy is consistent across unique indexes, queries, and privacy/GDPR deletion needs.
- [ ] Automated backups exist, retention meets policy, and periodic restore drills are documented (untested backups are not backups).
