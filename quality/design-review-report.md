# Design Review Report — enterprise-salesforce-etl-dotnet (v2.0.0)

- **Date**: `2026-12-25`
- **Scope**: `database`, `security`, `integration` (`ui-ux`: `N/A` — headless `.NET 8` CLI & Bulk API 2.0 worker)
- **Post-Implementation Status**: All baseline and M0 audit design findings remediated across M1–M5.

## Summary

| Severity | Open | Fixed | Status |
|---|---:|---:|---|
| Critical | 0 | 0 | Clean |
| High | 0 | 2 | Fixed & regression-tested |
| Medium | 0 | 2 | Fixed & regression-tested |
| Low | 0 | 1 | Fixed |

## Findings & Remediations

### [DR-001] Hardcoded local-dev SQL Server credential in committed appsettings.json & docker-compose.yml
- **Domain**: `security`
- **Severity**: `Medium`
- **Evidence**: `src/Etl.Worker/appsettings.json:3` and `docker-compose.yml:11`.
- **Impact**: Committed local evaluation passwords trigger secret scanners and risk credential reuse.
- **Resolution (`Fixed` in M3 PR #22)**: Cleared inline connection string in `src/Etl.Worker/appsettings.json:3` and replaced `docker-compose.yml:11` fallback with mandatory `${MSSQL_SA_PASSWORD:?}`. Verified by `[REQ-014][TC-036]` and `[REQ-018][TC-042]`.

### [DR-002] Personal Salesforce Developer Edition My Domain URL cited in code, config, tests, and README
- **Domain**: `security`
- **Severity**: `Medium`
- **Evidence**: `src/Etl.Core/Configuration/SalesforceOptions.cs:7`, `src/Etl.Worker/appsettings.json:6`, `tests/Etl.Tests/Salesforce/SalesforceBulkApiClientPollyTests.cs:21`, and `README.md`.
- **Impact**: Unnecessary disclosure of a specific Developer Edition org subdomain and risk of accidental live targeting if `UseMock` is toggled.
- **Resolution (`Fixed` in M3 PR #22 & M5)**: Defaulted `DomainUrl` to `""`, updated tests to `https://example-dev-ed.develop.my.salesforce.com`, updated `README.md`/`README.vi.md` to placeholders, and added `SalesforceHostGuard` (`[REQ-014][TC-031]`, `[REQ-018][TC-042]`).

### [DR-003] Broken local Windows `file:///` links in README
- **Domain**: `integration`
- **Severity**: `Low`
- **Evidence**: Historical `README.md` absolute paths.
- **Impact**: Broken navigation on GitHub.
- **Resolution (`Fixed`)**: All links in `README.md`, `README.vi.md`, and `docs/audit/` use portable repository-relative paths.

### [DR-004] Shared source/state database connection in generic migrations
- **Domain**: `database`
- **Severity**: `High`
- **Evidence**: `src/Etl.Infrastructure/DependencyInjection.cs:40-48` coupled legacy `SqlEtlStateStore` writes to the same connection string as `SqlGuidewireOdsReader`.
- **Impact**: Writing watermarks or DLQ rows to a customer's legacy source database violates read-only migration safety.
- **Resolution (`Fixed` in M1 PR #20 & M3 PR #22)**: Added `FileEtlStateStore` (`.migration-state/<migrationId>/`) via `AddMigrationToolkit(...)` and enforced read-only connections (`ApplicationIntent=ReadOnly`, `default_transaction_read_only=on`) across all schema introspectors and generic SQL readers (`[REQ-009][TC-017]`, `[REQ-014][TC-028]`, `[REQ-016][TC-034]`).

### [DR-005] Unguarded AI mapping execution & missing reactive HTTP 401 refresh
- **Domain**: `integration`
- **Severity**: `High`
- **Evidence**: Config-driven migrations risked running unreviewed mappings, and `SalesforceBulkApiClient` previously cached OAuth tokens for 45 minutes without reactive `401` retry.
- **Impact**: Silent data corruption from unapproved mappings or mid-run batch failure on early token revocation.
- **Resolution (`Fixed` in M2 PR #21 & M3 PR #22)**: Enforced `MappingApprovalGate` canonical SHA-256 verification before any extraction (`[REQ-012][TC-022]`, `[REQ-015][TC-029]`) and added reactive `401` token invalidation + single retry (`[REQ-016][TC-032]`).

## Checklist Coverage

- **UI/UX**: `N/A` — headless `.NET 8` CLI worker and library toolkit with no web/desktop UI.
- **Database**: `checked` — read-only `SqlServerSchemaIntrospector`/`PostgresSchemaIntrospector` + `SqlServerGenericSourceReader`/`PostgresGenericSourceReader`, strict identifier allowlist quoting, parameterized filters/watermarks, `ORDER BY parentSortKey` mitigating `UNABLE_TO_LOCK_ROW`, and isolated local `FileEtlStateStore`.
- **Security**: `checked` — zero-PII sample-free scanning, SHA-256 human approval lock, `SalesforceHostGuard` prod-org blocker, `PiiRedactor` DLQ/error scrubbing, `SafeReportCsvWriter` formula neutralization, mandatory SQL TLS, and `0` open findings.
- **Integration**: `checked` — Bulk API 2.0 5-step lifecycle, UTF-8 no-BOM strict LF `#N/A` CSV chunks `<150 MB`, Polly `429`/`5xx` backoff + reactive `401` refresh, `Sforce-Limit-Info` logging, `sf__Id` manifests, and proven config-only generality across Guidewire (SQL Server) and Acme Billing CRM (PostgreSQL).
