# M0 Pre-Implementation Audit & Migration Plan

- **Repository**: `ldo11/enterprise-salesforce-etl-dotnet` (`.NET 8`, `net8.0`)
- **Milestone**: `M0 — Audit + Plan` (read-only audit; zero implementation code changes)
- **Author**: Gemini Neon (Architecture & Audit) | **Implementation Handoff**: Gemini Carbon (M1–M5)
- **Date**: `2026-12-25`
- **Design Style**: Ponytail — shortest sufficient design, zero over-engineering, zero cuts to validation, error handling, or security.

---

## 1. Executive Summary & Go/No-Go Verdict

### Verdict: **CONDITIONAL GO**

The existing `.NET 8` codebase is a clean, well-tested foundation for Salesforce Bulk API 2.0 ingestion (`Rfc4180CsvStreamWriter`, `CsvChunkingProcessor`, `SalesforceBulkApiClient`, Polly resilience, and `Quality-app-skill` CI gates are all reusable with minimal change). Turning this repository into an **AI-agent-driven, config-first Salesforce migration toolkit** is feasible in 5 focused milestones (`M1–M5`) without rewriting the Bulk API 2.0 core.

**Conditions required before/during implementation (non-negotiable gates):**
1. **Separate Read-Only Source Access from ETL State Storage (M1/M3):** Today `SqlEtlStateStore` writes watermarks/DLQ/history to the same `GuidewireOds` connection string as the reader (`src/Etl.Infrastructure/DependencyInjection.cs:40-48`). Generalized migrations MUST keep source DB access strictly read-only and persist state/DLQ/audit to a separate local file/SQLite or dedicated state store.
2. **Enforce Cryptographic Human-Approval Gate (M2/M3):** `mapping.yaml` MUST NOT execute unless `approval.status == "approved"`, `approval.approvedBy` is populated, and `approval.specSha256` matches the canonical hash of the mapping spec.
3. **Enforce Hard Production-Salesforce Blocker (M3):** `SalesforceAuthClient` / `SalesforceBulkApiClient` currently accept any `DomainUrl` without environment guards. Live mode MUST reject production Salesforce hosts and require an explicit sandbox/developer/scratch host allowlist + opt-in flag.
4. **Zero-PII Sample-Free Scanning & DLQ Error Sanitization (M1/M3):** Scanner artifacts MUST contain metadata and aggregate statistics only (zero raw row values, zero secret values). Existing raw `ErrorMessage`/`ErrorSummary` leakage paths in `EtlSyncOrchestrator.cs:208,278` and `MockSalesforceBulkClient.cs:274` MUST be sanitized.
5. **Owner Confirmation on Open Questions (Section 10):** Stated defaults apply unless the owner overrides them before M1 starts.

---

## 2. Explicit Assumptions, Proposed Defaults & Audit Refinements

| # | Area | Proposed Default | Audit Assessment & Refinement |
|---|---|---|---|
| 1 | **Agent Interface** | Agent-agnostic in-repo skill pack (`.agents/skills/salesforce-migration/SKILL.md`) + deterministic .NET CLI tools. **No embedded LLM API / BYO-key in v1.** | **Accept.** Keeps repo zero-secret, CI 100% deterministic, zero token spend in CI. Optional provider adapter documented as an extension point only. |
| 2 | **Source Scan v1** | Codebase scan (entities/ORM models, SQL DDL/migrations, config keys—never secret values) + live READ-ONLY DB introspection for **SQL Server** and **PostgreSQL** (`information_schema`) + **DDL-file-only mode**. MySQL/Oracle = documented extension. | **Accept with refinement:** Because real ODS schemas (including Guidewire's own `sql/01_init_guidewire_ods.sql:6-7`) often omit SQL `FOREIGN KEY` constraints, M1 scanner MUST combine explicit DB FKs + ORM annotations + naming/index FK heuristics (tagged with confidence). |
| 3 | **Pipeline Stages & Human Gate** | `scan` -> `inventory.json` + DB doc (sample-free profile) -> AI proposes `mapping.yaml` -> **HUMAN APPROVES** -> generate config/scripts -> dry-run vs `MockSalesforceBulkClient` -> sandbox/Dev org run (never prod) -> reconciliation -> `Quality-app-skill` QA. | **Accept with refinement:** Lock human approval with a canonical SHA-256 hash (`approval.specSha256`) so any post-approval edit invalidates execution until re-approved. |
| 4 | **Proof of Generality (M4)** | Second sample legacy app (small legacy CRM/billing SQL schema + seed) migrated end-to-end via config only — **zero new C# mapper code**. | **Accept with refinement:** Provide DDL + deterministic in-memory/SQLite-backed fixture so CI executes both Guidewire and the second app end-to-end with zero Docker dependency, while also shipping valid PostgreSQL & SQL Server DDL scripts. |
| 5 | **Salesforce Target** | Standard objects first; custom objects/fields via generated metadata plan (applied manually, sandbox-only); External ID upsert; Bulk API 2.0 for volume. | **Accept.** Defer REST Composite API unless a specific requirement justifies it (not needed for v1). |
| 6 | **Safety & State Separation** | Read-only source creds, least-privilege SF user, secrets via `user-secrets`/env, PII redaction in logs/DLQ/reports, no prod SF writes, no source DB writes, destructive ops blocked, resumable/idempotent. | **Accept + harden:** Add dedicated local file/SQLite state store default (`StateStore:Mode = "LocalJson"` or `"Sqlite"`) so generic migrations NEVER require write permission on the source DB. Keep existing `SqlEtlStateStore` for backward-compatible Guidewire Docker mode. |
| 7 | **Docs & Honesty** | EN `README.md` + Vietnamese `README.vi.md` section; explicit limits ("AI proposes, human approves"; no claim of 100% automatic migration). | **Accept.** Also preserve existing `GuidewireSalesforceEtl.*` C# namespaces and `.sln` structure to avoid gratuitous rename churn (Ponytail). |

---

## 3. Repository Verification & Discrepancies vs. Brief

Inspecting every source, SQL, test, workflow, and `quality/` file surfaced **five concrete facts/discrepancies** that materially affect M1–M5:

1. **State store writes to the source DB today (`src/Etl.Infrastructure/DependencyInjection.cs:40-48`):** Both `SqlGuidewireOdsReader` and `SqlEtlStateStore` receive the same `ConnectionStrings:GuidewireOds` string, and `SqlGuidewireOdsSeeder.cs:19-123` executes `CREATE TABLE` and `TRUNCATE TABLE` on it. Generalized migrations MUST isolate read-only source connections from state persistence.
2. **Guidewire ODS intentionally omits SQL `FOREIGN KEY` constraints (`sql/01_init_guidewire_ods.sql:6-7`):** `gw_pc_producer_contact` and `gw_pc_job_submission` have NO SQL `FOREIGN KEY` definitions so malformed rows land intact for DLQ testing. Consequently, a scanner that only queries `information_schema.referential_constraints` will discover **zero FKs** on Guidewire itself. M1 must include codebase/index/column-name FK inference alongside explicit DB FKs.
3. **Pre-existing security findings extend beyond `quality/security-findings.json`:**
   - `SEC-001` (Medium, baseline): Inline local-dev SQL Server `sa` password exists in `src/Etl.Worker/appsettings.json:3` and as a fallback in `docker-compose.yml:11` (violating `.github/copilot-instructions.md:25`).
   - `SEC-002` (Low, baseline): Specific Salesforce Developer Edition My Domain URL is cited in `README.md:144,148`, **and also** hardcoded in `src/Etl.Core/Configuration/SalesforceOptions.cs:7`, `src/Etl.Worker/appsettings.json:6`, and `tests/Etl.Tests/Salesforce/SalesforceBulkApiClientPollyTests.cs:21,128` (missed by `SEC-002`).
4. **Additional security/correctness defects in existing code paths (see Section 6):**
   - Second-order dynamic SQL injection on single quote (`'`) in `SqlGuidewireOdsSeeder.cs:241-242` (`EXEC(N'CREATE DATABASE [{safeDbLiteral}]')` only escapes `]`).
   - Raw string interpolation into DLQ fallback JSON in `EtlSyncOrchestrator.cs:200` (malformed JSON / injection if `LegacyId` contains `"` or `\`).
   - Unredacted PII in `DeadLetterRecord.ErrorMessage` (`MockSalesforceBulkClient.cs:274`, `SalesforceBulkApiClient.cs:285-288`, `EtlSyncOrchestrator.cs:208`) and HTTP error body in `EntitySyncMetrics.ErrorSummary` (`SalesforceBulkApiClient.cs:347-356`, `EtlSyncOrchestrator.cs:278`). Existing test `TC-004`/`TC-010` (`EtlSyncOrchestratorEndToEndTests.cs:82-83`) checks only `RedactedPayloadJson`, not `ErrorMessage`.
   - Field-length mismatch already latent in Guidewire schema: `sql/01_init_guidewire_ods.sql:59,61` defines `FirstName NVARCHAR(80)` and `Email NVARCHAR(254)`, whereas Salesforce standard `Contact.FirstName` is max `40` chars and `Contact.Email` is max `80` chars.
5. **Repo tooling & dependency hygiene:** Local Mac host lacks `dotnet` SDK (all `.NET 8` build/format/test/quality gates execute in GitHub Actions `ubuntu-latest` via `.github/workflows/ci.yml` and `codeql.yml`). There are currently 15 open Dependabot PRs/branches (several targeting .NET 11 major versions such as `Microsoft.Extensions.Options 11.0.1` and `Microsoft.Data.SqlClient 8.0.0`); M1–M5 should stay pinned to compatible `.NET 8` package versions.

---

## 4. Current Architecture Assessment & Guidewire Coupling Inventory

### 4.1 Strengths to Reuse Directly
- **RFC 4180 Bulk API 2.0 CSV Layer (`src/Etl.Core/Csv/`):** `Rfc4180CsvStreamWriter` (UTF-8 no-BOM, strict `0x0A` LF, `#N/A` null clearing), `Rfc4180CsvReader`, and `CsvChunkingProcessor` (`< 150 MB` chunking with repeated headers) are **already generic** (`CreateChunksAsync<TSource, TRecord>` where `TRecord : ISalesforceCsvRecord`).
- **Live Salesforce Transport (`src/Etl.Infrastructure/Salesforce/`):** `SalesforceBulkApiClient` (5-step ingest lifecycle + `RewindableStreamContent` for retry safety), `SalesforceAuthClient` (OAuth 2.0 Client Credentials + `SemaphoreSlim` cache), and `SalesforceResiliencePolicies` (Polly exponential backoff + jitter + `Retry-After`) are **already object-agnostic**.
- **Operational Primitives:** `DelegatingDataReader<T>` (`SqlBulkCopy` streaming), `ReconciliationTableRenderer.FormatRunSummary` (already generic over `IReadOnlyList<EntitySyncMetrics>`), `Quality-app-skill` + `quality/trx_to_junit.py` + strict CI quality gates (100% coverage, 0 orphans, 0 failures).

### 4.2 Hardcoded Guidewire Coupling Points (`file:line`)

| Layer | File & Line(s) | Coupling Description | Generalization Action (Stage) |
|---|---|---|---|
| Core Entities | `src/Etl.Core/Entities/GuidewireEntities.cs:6-39` | Hardcoded records `GwProducerCode`, `GwProducerContact`, `GwJobSubmission`. | Keep for backward-compatible Guidewire demo; add generic `SourceRow` dictionary/indexed row model (M3). |
| Core Interfaces | `src/Etl.Core/Abstractions/Interfaces.cs:6-19,51-54` | `IGuidewireOdsReader` (3 typed methods) and `IGuidewireOdsSeeder`. | Add `IGenericSourceReader` + `ISchemaIntrospector`; keep legacy interfaces intact (M1/M3). |
| Core Models | `src/Etl.Core/Models/SalesforceDtos.cs:6-12,26-147` | `SalesforceEntityNames` (`Account`/`Contact`/`Opportunity`/`Legacy_ID__c`) and 3 typed CSV DTO records with static `Headers` & per-entity redaction. | Add `DynamicSalesforceCsvRecord : ISalesforceCsvRecord` driven by `mapping.yaml` headers + `pii` field flags (M3). |
| Core Models | `src/Etl.Core/Models/EtlOperationalModels.cs:54-59` | `SeedSummary` hardcodes `AgenciesSeeded`, `ContactsSeeded`, `SubmissionsSeeded`. | Add generic `GenericSeedSummary` / per-table counts map for M4 (M3/M4). |
| Core Config | `src/Etl.Core/Configuration/EtlJobOptions.cs:9-13` | `SeedAgencyCount`, `SeedContactCount`, `SeedSubmissionCount`. | Keep for Guidewire demo; add generic `MigrationOptions` (M3). |
| Core Config | `src/Etl.Core/Configuration/SalesforceOptions.cs:7` | Hardcoded personal Developer org `DomainUrl`. | Replace default with empty string; require explicit non-prod URL in live mode (M3/M5). |
| Core Mapping | `src/Etl.Core/Mapping/GuidewireToSalesforceMapper.cs:10-88` | Hardcoded `MapAccount`, `MapContact`, `MapOpportunity`, `MapAgencyType` (`"Broker"`), `MapJobStatusToStageName` switch, `SubmissionTitle` fallback template. | Express identically in `examples/guidewire/mapping.yaml` (M2) and execute via `ConfigDrivenRecordMapper` (M3). |
| Core Orchestration | `src/Etl.Core/Orchestration/EtlSyncOrchestrator.cs:19,54-82,181` | Hardcodes 3-step `Account -> Contact -> Opportunity` sequence, `IGuidewireOdsReader`, mapper lambdas, and `SalesforceEntityNames.ExternalIdField`. | Add `ConfigDrivenSyncOrchestrator` iterating topologically sorted entities from approved `mapping.yaml` (M3). |
| Infra DI | `src/Etl.Infrastructure/DependencyInjection.cs:15,17,31-55` | `GuidewireConnectionStringName = "GuidewireOds"` shared by reader, seeder, and state store. | Add `AddMigrationToolkit(...)` with separate read-only source connection + dedicated state store (M3). |
| Infra SQL Reader | `src/Etl.Infrastructure/SqlServer/SqlGuidewireOdsReader.cs:18-60,76-153` | 3 hardcoded T-SQL `SELECT` queries and positional `SqlDataReader` reads. | Add parameterized `SqlServerGenericSourceReader` + `PostgresGenericSourceReader` + `InMemoryGenericSourceReader` (M3). |
| Infra SQL Seeder | `src/Etl.Infrastructure/SqlServer/SqlGuidewireOdsSeeder.cs:18-224` & `sql/01_init_guidewire_ods.sql:13-175` | Hardcoded Guidewire tables/indexes/seed + duplicated DDL. | Keep for Guidewire reference; add second sample app schema/seed cleanly under `examples/` (M4). |
| Infra Sample/Mem | `src/Etl.Infrastructure/SqlServer/GuidewireSampleDataGenerator.cs:16-227` & `InMemoryGuidewireOdsStore.cs:17-169` | Hardcoded 3-table Guidewire in-memory ODS store. | Add generic `InMemoryTableStore` supporting arbitrary table schemas from config/seed (M3/M4). |
| Infra State Store | `src/Etl.Infrastructure/SqlServer/SqlEtlStateStore.cs:60-180` | Generic by `EntityName`, but coupled to SQL Server `GuidewireOds` connection and `NVARCHAR(64)` key width. | Add `FileEtlStateStore` (atomic JSON/JSONL or SQLite) namespaced by `migrationId:entityName` so source DB is never written (M3). |
| Infra SF Mock | `src/Etl.Infrastructure/Salesforce/MockSalesforceBulkClient.cs:18-32,76-79,207-327` | Hardcoded `ExpectedHeadersByObject`, `KeyPrefixByObject`, and `ValidateDomainRecord` rules for only `Account`/`Contact`/`Opportunity` + `Account.Legacy_ID__c`. | Add schema-driven mode driven by `mapping.yaml` target metadata (any standard/custom object, dynamic parent lookups `Rel.ExtId__c`, required/type/length/picklist checks) while keeping default Guidewire preset (M3). |
| Worker CLI | `src/Etl.Worker/Cli/CommandLineOptions.cs:3-69`, `Program.cs:13-91`, `ReconciliationTableRenderer.cs:9-30` | Supports only `--seed`, `--run-sync`, `--in-memory-ods`, `--help`; seed summary hardcodes Guidewire table names. | Add subcommands `scan`, `doc`, `validate-mapping`, `approve-mapping`, `plan`, `run`, `reconcile` while preserving legacy flags 100% (M1–M3). |
| Quality Artifacts | `quality/requirements.json`, `quality/test-cases.json` | 7 REQs / 13 TCs scoped strictly to Guidewire pipeline. | Extend with M1–M5 generic migration & post-migration QA REQs/TCs in M5 (keeping `REQ-001`..`REQ-007` green). |

---

## 5. Comprehensive Risk Register

| ID | Risk | Severity | Likelihood | Mitigation | Owner Stage | Verification Gate |
|---|---|---|---|---|---|---|
| **R-01** | **Wrong AI mapping silently corrupting Salesforce data** (mis-mapped columns, wrong unit/sign, bad status map) | **Critical** | High | Mandatory human-approval gate with canonical SHA-256 hash lock (`approval.specSha256`); confidence + rationale required per field; strict pre-flight validator (type, length, picklist, required fields); mandatory Mock dry-run + reconciliation report before any sandbox write. | M2, M3 | Automated test proving unapproved or tampered `mapping.yaml` is hard-blocked (`exit != 0`). |
| **R-02** | **PII or secret leakage into scan artifacts, AI prompts, logs, or DLQ** | **Critical** | High | Scanner runs **sample-free profiling only** (row counts, null %, distinct count, min/max length — zero raw values); secret-key denylist (`*password*`, `*secret*`, `*token*`, `*key*`, connection strings) + regex/entropy scrubber; `pii: true` field flags in `mapping.yaml`; sanitize `ErrorMessage` & HTTP `ErrorSummary` before DLQ/history persistence; gitleaks + `quality.py` secret guard in CI. | M1, M2, M3 | Unit tests feeding synthetic emails/phones/SSNs/API keys into scanner, DLQ, and error paths and asserting zero raw leakage. |
| **R-03** | **Accidental writes to Production Salesforce org or Source DB** | **Critical** | Medium | Hard host allowlist in `SalesforceAuthClient`/`SalesforceBulkApiClient` permitting only `*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, `*.scratch.my.salesforce.com` (and explicit test mock loopback), explicitly rejecting prod domains and non-HTTPS URLs; require `--confirm-sandbox` flag for `UseMock=false`; enforce read-only source DB options (`ApplicationIntent=ReadOnly`, `default_transaction_read_only=on`), `SELECT`-only query builder, and dedicated local state store. | M1, M3 | Unit tests asserting prod URL rejection, non-HTTPS rejection, and read-only source connection enforcement. |
| **R-04** | **SQL injection in config-driven queries or dynamic DDL** | **Critical** | Medium | Validate all `mapping.yaml` schema/table/column identifiers against `inventory.json` allowlist (strict regex `^[A-Za-z_][A-Za-z0-9_]*$`) and dialect-quote every identifier (`[dbo].[tbl]` / `"public"."tbl"`). Never accept arbitrary raw SQL in `mapping.yaml` v1; all filter/watermark values bound via typed `DbParameter`. Fix `SqlGuidewireOdsSeeder.cs:241-242` single-quote escape bug or isolate seeder. | M1, M3 | Negative injection tests passing `'; DROP TABLE ... --` in table/column/filter names and asserting validation rejection. |
| **R-05** | **Salesforce governor & Bulk API 2.0 limits** (150 MB payload, 150M records/24h, 15k batches/24h, Dev Edition 15k API calls/24h & 5–20 MB storage) | **High** | High | Keep `<100 MiB` chunk ceiling (`CsvChunkingProcessor`); add pre-flight `plan` command calculating estimated chunks, API calls, and storage; log `Sforce-Limit-Info` header after live calls; keep Polly 429/5xx + `Retry-After`; add reactive 401 token refresh (`SalesforceAuthClient` currently hardcodes 45-min TTL at line 26). | M3 | Pre-flight estimator tests + Polly 429/401/503 retry tests. |
| **R-06** | **`UNABLE_TO_LOCK_ROW` parent lock contention** | **High** | High | Every child entity mapping declares `parentSortKey`; generic SQL extractor emits `ORDER BY <parent_fk> ASC, <pk> ASC`; document serial-batch fallback / parent-skew warning when profiling detects extreme skew (e.g., max children per parent > 10,000). | M1, M2, M3 | SQL generation test asserting `ORDER BY` parent key; profiler skew warning test. |
| **R-07** | **Salesforce validation rules, Flows, Triggers, and Duplicate Rules rejecting loads** | **High** | High | Isolate row-level failures (`FIELD_CUSTOM_VALIDATION_EXCEPTION`, `DUPLICATES_DETECTED`, `CANNOT_EXECUTE_FLOW_TRIGGER`) into DLQ without aborting valid rows; pre-migration checklist in skill workflow instructs running a 100-row sandbox canary first and configuring an integration-user bypass custom permission when appropriate. | M2, M3, M5 | DLQ isolation tests for simulated validation/duplicate rule errors. |
| **R-08** | **Duplicate External IDs (exact & case-insensitive)** | **High** | Medium | Pre-load DQ validator checks exact AND case-insensitive (`OrdinalIgnoreCase`) duplicates plus null/blank keys (matching Salesforce case-insensitive Unique External ID behavior); configurable policy `fail` (default) or `quarantine_duplicates`. | M1, M2, M3 | DQ unit test catching `"ABC-1"` vs `"abc-1"` collision pre-load. |
| **R-09** | **Picklist & RecordType mismatches** | **High** | High | `mapping.yaml` `map_values` transform requires explicit `onUnmapped: fail \| default \| quarantine` (default `fail`, matching Guidewire `REQ-001` strictness); RecordTypes mapped via `RecordType.DeveloperName` relationship header rather than org-specific 18-char IDs; custom fields/picklists captured in generated metadata plan. | M2, M3 | Mapper tests verifying unmapped picklist throws/quarantines rather than silently defaulting. |
| **R-10** | **Timezone, currency, decimal precision, & encoding loss** | **Medium** | High | Explicit `sourceTimezone` (default `UTC`) converted to ISO-8601 UTC (`yyyy-MM-ddTHH:mm:ssZ`) for DateTime and `yyyy-MM-dd` for Date; `CultureInfo.InvariantCulture` decimal formatting; optional `CurrencyIsoCode` field mapping; strict UTF-8 no-BOM LF check; scanner flags non-UTF8 SQL collations (`Latin1_General`, `SQL_Latin1_General`). | M1, M2, M3 | Round-trip timezone/date/decimal/UTF-8 diacritic tests (including Vietnamese/European characters). |
| **R-11** | **FK cycles, self-references, polymorphic lookups & load order** | **High** | Medium | M2 runs Kahn topological sort on entity dependency graph: acyclic DAG -> deterministic load order; self-reference (e.g., `Account.ParentId`) -> supported via explicit 2-pass plan (Pass 1 upsert without self-FK, Pass 2 update self-FK); multi-table cycles -> hard validation error requiring human cycle-break declaration; polymorphic lookups (`WhoId`/`WhatId`) -> flagged in mapping review for explicit type split. | M1, M2, M3 | Graph unit tests covering DAG sort, self-reference 2-pass split, and cycle rejection. |
| **R-12** | **Deletes, soft-deletes & tombstones** | **Medium** | Medium | Explicitly scope v1 to **upsert-only** (no Bulk `delete`/`hardDelete` permitted by safety limits). Support declarative `filter` (e.g., `is_deleted = false`) or mapping soft-delete flags to Salesforce status/active fields. Document delete propagation as a post-v1 manual/opt-in workflow. | M2, M3 | Validator test rejecting unsupported `operation: delete` / `hardDelete`. |
| **R-13** | **Incremental watermark boundary loss vs. full load** | **High** | Medium | Support `loadMode: full \| incremental` per entity. In `incremental` mode, avoid `SqlGuidewireOdsReader`'s strict `>` same-millisecond gap by supporting configurable `watermarkOverlapSeconds` (default `0` for Guidewire parity, recommended `5` for live OLTP) paired with idempotent External ID upsert; watermarks advance only after full pipeline completes without fatal transport errors. | M2, M3 | Watermark overlap + idempotent re-upsert test. |
| **R-14** | **Rollback impossibility in Salesforce** | **High** | High | Bulk API 2.0 commits cannot be rolled back transactionally. Mitigate via: (1) mandatory Mock dry-run, (2) Sandbox-only enforcement, (3) persisting a local `sf__Id` manifest (`run-<jobRunId>-manifest.jsonl`) from `successfulResults` so a sandbox test load can be audited or cleaned up with an explicit manual sandbox cleanup script if needed. | M3 | Manifest generation test verifying inserted vs. updated IDs are recorded without PII. |
| **R-15** | **Sandbox vs. Production metadata drift** | **Medium** | Medium | Generate declarative `salesforce-metadata-plan.md` listing every required External ID field, custom field, picklist value, and length constraint; pre-flight checks document org API version and expected schema; require sandbox refresh / metadata parity check before UAT. | M2, M5 | Metadata plan generation test for both Guidewire and second sample app. |
| **R-16** | **Test-data pollution in Sandbox/Developer org** | **Medium** | Medium | Mock mode is default (`UseMock = true`); sandbox QA runs use a dedicated External ID prefix (e.g., `QA-`) and record `sf__Id` manifest for deterministic cleanup. | M3, M4, M5 | CI runs 100% in Mock mode; sandbox run requires explicit opt-in flags. |
| **R-17** | **Licensing / ToS / IP of scanning third-party legacy schemas** | **Medium** | Low | Scanner operates strictly locally on user-authorized repos/DBs and writes artifacts to a gitignored working directory by default (`migration-work/`). Skill workflow includes a mandatory notice warning operators not to commit proprietary ERP/vendor schemas or send restricted schemas to unauthorized external AI providers. | M1, M2 | `.gitignore` rules + explicit notice in `SKILL.md` and `README.md`. |
| **R-18** | **CSV Formula Injection (DDE) & DLQ JSON Injection** | **Medium** | Medium | Keep Bulk API 2.0 upload CSVs pure RFC 4180 (do NOT corrupt phone numbers `+1...` or negative numbers `-50` sent to Salesforce), **but** neutralize cells starting with `=`, `+`, `-`, `@`, `\t`, `\r` in any human-downloadable CSV reports (DQ/DLQ/reconciliation exports). Fix `EtlSyncOrchestrator.cs:200` to use `JsonSerializer.Serialize`. | M3 | Unit tests for formula neutralization on human CSV exports and JSON escaping in DLQ fallback. |

---

## 6. Pre-Load Data Quality (DQ) Risks & Automated Checks

Every `plan` / pre-load check runs **deterministically before any Salesforce API call** and emits a zero-PII `dq-report.json` (counts + non-PII `Legacy_ID` references only):

| Check ID | Defect Class | Detection Rule | Action |
|---|---|---|---|
| **DQ-01** | Missing / Blank External ID | `sourceKey` is `NULL` or whitespace | Fail or quarantine row before upload |
| **DQ-02** | Duplicate External IDs | Exact OR case-insensitive duplicate `sourceKey` within source extract | Fail pre-flight (default) or quarantine duplicates |
| **DQ-03** | Orphan Foreign Keys | Child `parentKey` not found in parent key set (when parent is in scope) | Warn + list orphan count (mirrors Guidewire `GW-AGY-9999` QA case) |
| **DQ-04** | Required Salesforce Field Missing | Mapped required target field (`Account.Name`, `Contact.LastName`, `Opportunity.Name/StageName/CloseDate`, etc.) is null/blank | Warn/quarantine pre-load with count |
| **DQ-05** | Over-Length String Truncation Risk | Source `maxLength` or row value exceeds Salesforce field max length (e.g., `Contact.FirstName` > 40, `Contact.Email` > 80, `Account.Name` > 255) | Warn in `scan`/`plan`; enforce `truncate` or `fail` per mapping rule |
| **DQ-06** | Invalid Email Format | Non-null email fails RFC-safe basic syntax check | Warn/quarantine count (never echo email address) |
| **DQ-07** | Date Out of Salesforce Range | Date `< 1700-01-01` or `> 4000-12-31`, or unparseable date | Fail/quarantine row |
| **DQ-08** | Invalid Numeric / Negative Precision | Non-numeric, `NaN`, overflow (`> 18` digits), or negative where non-negative rule configured | Fail/quarantine row |
| **DQ-09** | Unmapped Picklist Value | Source value not in `map_values` and `onUnmapped: fail` | Fail pre-flight with distinct unmapped count (no PII) |
| **DQ-10** | Control Characters / Null Bytes | Presence of `\0` (NUL) or invalid UTF-8 sequences | Fail/quarantine row |

---

## 7. Security Review of Existing Code Paths to Be Touched

| File & Line(s) | Finding | Severity | Required Fix (Stage) |
|---|---|---|---|
| `src/Etl.Worker/appsettings.json:3` & `docker-compose.yml:11` | Hardcoded local Docker SQL Server `sa` password literal (`SEC-001` / `DR-001`). | Medium | Remove password literal from `appsettings.json` (use env `ConnectionStrings__GuidewireOds` / `user-secrets`) and document `.env` override for Docker (M3/M5; confirm with owner Q6). |
| `src/Etl.Core/Configuration/SalesforceOptions.cs:7`, `appsettings.json:6`, `README.md:144,148`, `SalesforceBulkApiClientPollyTests.cs:21,128` | Personal Salesforce Developer Edition My Domain URL hardcoded across code, config, tests, and docs (`SEC-002` only caught `README.md`). | Low | Replace with empty default in `SalesforceOptions.cs`/`appsettings.json` and `https://example-dev-ed.develop.my.salesforce.com` in tests/docs (M3/M5; confirm with owner Q6). |
| `src/Etl.Infrastructure/SqlServer/SqlGuidewireOdsSeeder.cs:241-242` | `EXEC(N'CREATE DATABASE [{safeDbLiteral}]')` escapes `]` -> `]]` but fails to escape `'`, creating a dynamic SQL injection vector if `InitialCatalog` contains a single quote. | High (if pattern reused) | Validate database name with strict identifier regex or escape single quotes (`Replace("'", "''")`) via `QUOTENAME` in T-SQL; never reuse dynamic `EXEC` in generic scanner/extractor (M1/M3). |
| `src/Etl.Core/Orchestration/EtlSyncOrchestrator.cs:200` | Fallback DLQ JSON uses raw string interpolation (`$$"""{"entity":"{{entityName}}","legacyId":"{{failure.LegacyId}}",...}"""`). | Medium | Replace with `JsonSerializer.Serialize(new { entity = entityName, legacyId = failure.LegacyId, redacted = true })` (M3). |
| `src/Etl.Infrastructure/Salesforce/MockSalesforceBulkClient.cs:274`, `SalesforceBulkApiClient.cs:285-288`, `EtlSyncOrchestrator.cs:208,278` | Raw `ErrorMessage` (e.g., `"Email: invalid email address: <raw_email>"`) and raw HTTP 500-char response `detail` (`SalesforceBulkApiClient.cs:347-356`) are written unredacted to `etl_dead_letter_queue.ErrorMessage`, `etl_job_run_history.ErrorSummary`, and logs. | High | Add `PiiRedactor.SanitizeErrorMessage(string)` scrubbing email patterns, phone patterns, and bearer tokens before persisting or logging (M3). |
| `src/Etl.Infrastructure/Salesforce/SalesforceAuthClient.cs:60-116` | No HTTPS scheme check, no Salesforce domain allowlist, no production-org blocker, no `instance_url` host validation (SSRF / prod-write risk), hardcoded 45-min TTL with no 401 refresh. | High | Validate `https://` + allowed sandbox/dev/scratch Salesforce host suffixes on both `DomainUrl` and returned `InstanceUrl`; invalidate cached token and retry once on HTTP 401 (M3). |
| `src/Etl.Infrastructure/Salesforce/SalesforceBulkApiClient.cs:234,276,311` & `CsvChunkingProcessor.cs:116,124` | `Rfc4180CsvReader.ParseAll` buffers entire result CSVs in RAM; `RedactedDiagnosticsByLegacyId` stores a JSON string per row for the whole chunk (~100 MiB chunks). | Low/Medium | Stream `successfulResults` using `Rfc4180CsvReader.ReadRecords` instead of `ParseAll` (`O(1)` memory); keep diagnostics map bounded or lazy-formatted (M3). |

---

## 8. Cost & Quota Analysis

### 8.1 AI Agent Token-Cost Drivers
- **Primary cost trap:** Asking an AI agent to read raw source codebases, 50-file migration folders, or raw DB dumps directly can easily burn 100k–500k+ input tokens per migration and still miss FK/length constraints.
- **Ponytail mitigation:** The deterministic CLI (`scan` + `doc`) extracts a compact, normalized `inventory.json` (~3–15 KB for a typical 10–40 table app) and `db-schema-doc.md`. The AI agent reads ONLY `inventory.json` + relevant business-domain hints to propose `mapping.yaml`, cutting token usage by **~80–95%** while making schema facts 100% deterministic.
- **CI cost:** `$0` — zero LLM calls in CI; all tests run deterministically against committed fixtures and `MockSalesforceBulkClient`.

### 8.2 Salesforce API & Storage Budget
- **Bulk API 2.0 call formula per entity chunk:** `1` (create job) + `1` (upload CSV) + `1` (close job) + `P` (poll calls, typically 2–10) + `3` (successful/failed/unprocessed results) = **~8–16 REST calls per chunk** (+1 OAuth token call per ~45 min).
- **Scale example:**
  - 4,000 rows (Guidewire demo, 3 objects, 1 chunk each): **~30 REST calls** total.
  - 500,000 rows (~50 MB total across 5 objects, 1–2 chunks each): **~100–150 REST calls** total (well under Enterprise 100k+/24h and Bulk API 150M records/24h limits).
- **Developer Edition constraint (important if owner tests live):** Salesforce Developer Edition allows **15,000 API calls / 24h** and only **5 MB Data Storage** (~2,500 standard records at ~2 KB/record!). A full 4,000-row Guidewire seed (`~8 MB`) can **exceed Developer Edition 5 MB data storage**! Pre-flight `plan` should warn if estimated record count × 2 KB exceeds 5 MB when targeting a `*.develop.my.salesforce.com` org (and support `--limit` / small seed preset for Dev Org smoke tests).

---

## 9. Target Architecture (Ponytail Design) & Milestone Plan (M0–M5)

### 9.1 Shortest Sufficient Architecture
Keep the existing 3-project `.NET 8` solution (`Etl.Core`, `Etl.Infrastructure`, `Etl.Worker`) + `Etl.Tests` and existing `GuidewireSalesforceEtl.*` namespaces (no disruptive renames). Add clean, composable modules:

- **CLI Surface (`src/Etl.Worker`):**
  - Legacy flags preserved 100%: `--seed`, `--run-sync`, `--in-memory-ods`, `--help`.
  - New subcommands:
    - `scan --source-dir <path> [--ddl <file>...] [--db-provider sqlserver|postgres --connection-env <ENV_VAR>] --out <inventory.json>`
    - `doc --inventory <inventory.json> --out <db-schema-doc.md>`
    - `validate-mapping --inventory <inventory.json> --mapping <mapping.yaml> [--out-metadata-plan <md>]`
    - `approve-mapping --mapping <mapping.yaml> --approver "<name>"` (writes canonical `approval.specSha256`, `approvedBy`, `approvedAtUtc`, `status: approved`)
    - `plan --inventory <inventory.json> --mapping <mapping.yaml> [--source ...] --out <dq-report.json>` (pre-load DQ + API/storage budget)
    - `run --mapping <mapping.yaml> [--mock | --confirm-sandbox] [--state-dir <dir>] [--limit <n>]`
    - `reconcile --run-dir <dir> --out <reconciliation-report.md>`
- **Core Contracts (`src/Etl.Core/Migration/`):**
  - `SchemaInventory` (`inventory.json` v1): `{ schemaVersion, scannedAtUtc, sourceKind, databases/tables: [{ schema, name, columns: [{ name, dataType, maxLength, nullable, isPrimaryKey, profile?: { rowCount, nullRate, distinctCount, minLength, maxLength } }], foreignKeys: [{ column, refSchema, refTable, refColumn, source: "db_constraint"|"orm"|"heuristic", confidence }], indexes, warnings }] }` — **strictly zero raw sample values, zero secret values**.
  - `MigrationMappingSpec` (`mapping.yaml` v1, parsed with `YamlDotNet` pinned to `.NET 8`-compatible version):
    - `schemaVersion: "1.0"`, `migrationId`, `source: { provider, timezone }`, `target: { apiVersion, externalIdField, allowCustomObjects: false }`,
    - `entities: [{ id, sourceSchema, sourceTable, targetObject, externalIdField, sourceKeyColumn, watermarkColumn?, loadMode: full|incremental, watermarkOverlapSeconds, parentSortKey?, filter?: { column, op: eq|neq|is_null|is_not_null, value? }, dependsOn: [], selfReferencePass2Fields?: [], fields: [{ target, source?, transform: direct|trim|upper|lower|constant|map_values|coalesce|template|date_format|decimal_format|null_if_empty|truncate, args?, nullableClear?: bool, pii?: bool, confidence: 0..1, rationale: string }] }]`,
    - `approval: { status: draft|approved, approvedBy?, approvedAtUtc?, specSha256? }`.
  - **Deterministic Approval Lock:** `MappingHashCalculator` serializes the spec with `approval` stripped into canonical UTF-8 JSON and computes SHA-256 hex. `run` rejects any mapping where `status != "approved"`, `approvedBy` is blank, or `specSha256 != computed`.
- **Agent-Agnostic Skill Pack (`.agents/skills/salesforce-migration/SKILL.md`):**
  - Clear step-by-step protocol any coding agent (Antigravity, Copilot, Claude, Codex) follows: (1) run `scan` + `doc`, (2) inspect `inventory.json` (never raw DB rows/secrets), (3) draft `mapping.yaml` with confidence + rationale, (4) run `validate-mapping`, (5) **STOP and present mapping + risks to human for explicit approval**, (6) run `approve-mapping` only after human confirmation, (7) run `plan` + `run --mock` + `reconcile`, (8) optional sandbox run with `--confirm-sandbox`, (9) run `Quality-app-skill` post-migration verification.

---

### 9.2 Refined Milestone Plan (M0–M5) — Carbon Handoff Spec

> **PR & CI rule across all milestones:** One PR per milestone; merge ONLY when `CI` (format + Release build + xUnit + `quality.py validate/matrix/gates`) and `CodeQL` are green.

#### M0 — Neon Audit + Plan *(This Milestone)*
- **Scope:** Clone repo, audit existing code/SQL/tests/quality gates, publish `docs/audit/pre-implementation-audit.md` via PR. No code changes.
- **Acceptance Criteria:** Audit report covers all coupling points (`file:line`), 18-item risk register, DQ checks, security audit, cost/quota, refined M1–M5 specs, fulfillment report format, and open questions; `NEON-AUDIT-PROMPT.md` remains untracked; PR CI green; PR left open for owner review.

#### M1 — Deterministic Scanner & DB Document Generator
- **Scope:**
  - Add `src/Etl.Core/Migration/Inventory/` models (`SchemaInventory`, `TableSchema`, `ColumnSchema`, `ForeignKeySchema`, `ColumnProfile`) and `DbDocumentRenderer` (Markdown ER + table/column/FK/profile summary).
  - Add `src/Etl.Infrastructure/Scanning/`:
    - `SqlDdlScanner` (parses SQL Server & PostgreSQL `CREATE TABLE`, `PRIMARY KEY`, `FOREIGN KEY`, `CREATE INDEX` without needing a live DB — DDL-file-only mode).
    - `CodebaseSchemaScanner` (scans C# record/class entities, EF Core attributes/DbSet, config key names only — NEVER reads or emits config values, `.env`, or secrets).
    - `SqlServerSchemaIntrospector` & `PostgresSchemaIntrospector` (add `Npgsql` `.NET 8` compatible package) executing **read-only** `information_schema` / `sys.*` metadata queries + optional **sample-free** aggregate profiling (`COUNT(*)`, `COUNT(col)`, `COUNT(DISTINCT col)`, `MIN/MAX(LEN/LENGTH)`).
    - `FkHeuristicInferrer` (detects likely FKs from matching column names/indexes when explicit FKs are absent, tagged `source: "heuristic"`, `confidence < 0.8`).
  - Wire `scan` and `doc` subcommands in `src/Etl.Worker`.
- **Acceptance Criteria:**
  - Running `scan --source-dir . --ddl sql/01_init_guidewire_ods.sql --out ...` produces valid `inventory.json` identifying all 3 Guidewire ODS tables, columns, PKs, covering indexes, and inferred parent FKs (`ParentProducerCode`, `ProducerCode` -> `gw_pc_producercode.ProducerCode`), with zero secrets and zero raw row data.
  - `doc` generates clean, readable Markdown DB documentation with Mermaid ER diagram.
  - Read-only guard enforced on live DB connections (`ApplicationIntent=ReadOnly` / `SET TRANSACTION READ ONLY`).
- **Tests (xUnit):** DDL parser tests (SQL Server + PostgreSQL), codebase scanner tests (verifying config values/secrets are never captured), FK heuristic tests, sample-free profiler SQL generation & PII-absence tests, Markdown doc snapshot test.

#### M2 — Mapping Schema, Validator, Approval Gate, AI Skill Pack & Guidewire Config Parity
- **Scope:**
  - Add `YamlDotNet` (pinned `.NET 8` compatible) + `src/Etl.Core/Migration/Mapping/`:
    - `MigrationMappingSpec` models + strict `MappingValidator` (checks every source table/column against `inventory.json`, identifier allowlist, target Salesforce field length/type rules, `onUnmapped` policy, no destructive ops, `pii` flags).
    - `DependencyGraphSorter` (Kahn topological sort, self-reference 2-pass split, multi-table cycle rejection).
    - `MappingApprovalGate` (canonical SHA-256 calculation & verification).
    - `SalesforceMetadataPlanGenerator` (outputs required custom External IDs / fields / picklists as Markdown).
  - Add `.agents/skills/salesforce-migration/SKILL.md` (agent-agnostic workflow + licensing/ToS notice + human-gate stop rule).
  - Author `examples/guidewire/mapping.yaml` (approved reference config achieving 100% field/transform parity with `GuidewireToSalesforceMapper`).
  - Wire `validate-mapping` and `approve-mapping` CLI subcommands.
- **Acceptance Criteria:**
  - `examples/guidewire/mapping.yaml` validates cleanly against Guidewire `inventory.json` and produces topological load order `Account -> Contact -> Opportunity`.
  - Editing any field in `mapping.yaml` after `approve-mapping` causes `MappingApprovalGate.Verify` to fail.
  - Cycles are rejected with explicit cycle path; self-references split cleanly into 2 passes.
- **Tests (xUnit):** Schema validation (valid + invalid identifier/SQLi + missing column + over-length + destructive op rejection), Kahn sort + self-ref + cycle detection, SHA-256 tamper detection, metadata plan output.

#### M3 — Config-Driven Generic ETL Engine & Security Hardening
- **Scope:**
  - Add `src/Etl.Core/Migration/Execution/`:
    - `ConfigDrivenRecordMapper` (implements allowlisted transforms: `direct`, `trim`, `upper`, `lower`, `constant`, `map_values`, `coalesce`, `template`, `date_format`, `decimal_format`, `null_if_empty`, `truncate`, `#N/A` null clearing, automatic `pii`-driven diagnostic redaction).
    - `DynamicSalesforceCsvRecord : ISalesforceCsvRecord` (reuses `CsvChunkingProcessor` + `Rfc4180CsvStreamWriter` untouched!).
    - `PreLoadDataQualityChecker` (implements `DQ-01`..`DQ-10`, outputs zero-PII `dq-report.json` + API/Dev-Org storage budget).
    - `ConfigDrivenSyncOrchestrator` (verifies `MappingApprovalGate` first, runs topologically sorted entities + 2-pass self-refs, streams via `CsvChunkingProcessor`, persists DLQ + `sf__Id` manifest, advances watermarks atomically with configurable overlap).
    - `PiiRedactor` (sanitizes `ErrorMessage` and `ErrorSummary` before DLQ/history/logging) + `SafeReportCsvWriter` (CSV formula-injection neutralization for human exports ONLY).
  - Add `src/Etl.Infrastructure/Migration/`:
    - `SqlServerGenericSourceReader` & `PostgresGenericSourceReader` (allowlist-validated quoted identifiers, parameterized watermark/filters, `ORDER BY <parentSortKey>, <pk>`, read-only connection).
    - `InMemoryGenericSourceReader` (generic table store for zero-Docker demos/CI).
    - `FileEtlStateStore : IEtlStateStore` (atomic local JSON/JSONL state, DLQ, history, and `sf__Id` manifest under `.migration-state/<migrationId>/` — zero writes to source DB).
  - Extend `MockSalesforceBulkClient` with schema-driven validation mode (configured from `MigrationMappingSpec`: arbitrary standard objects, dynamic parent lookup headers `ParentRel.ExtId__c`, required/email/date/decimal/maxLength checks) while preserving default Guidewire behavior 100%.
  - Harden `SalesforceAuthClient` & `SalesforceBulkApiClient`: prod-host blocker + HTTPS check, `Sforce-Limit-Info` header logging, reactive 401 token refresh, streaming `successfulResults` parsing (`O(1)` memory), fix `EtlSyncOrchestrator.cs:200` JSON serialization and `SqlGuidewireOdsSeeder.cs:241-242` single-quote escape.
  - Wire `plan`, `run`, and `reconcile` CLI subcommands.
- **Acceptance Criteria:**
  - Running `run --mapping examples/guidewire/mapping.yaml --mock` against the 4,000-row Guidewire dataset produces **exact numerical parity** with the hardcoded orchestrator (`300/300` Account, `1192/8` Contact, `2496/4` Opportunity, `12` DLQ rows, idempotent delta `#N/A` clear).
  - All existing 13 Guidewire xUnit tests and `--in-memory-ods --seed --run-sync` remain 100% green.
  - Unapproved mapping refuses to run; production Salesforce URL refuses to authenticate; source DB receives zero writes.
- **Tests (xUnit):** Transform engine parity tests, DQ-01..DQ-10 tests, approval-gate runtime block test, prod-URL blocker + 401 refresh tests, PII redaction in `ErrorMessage`/`ErrorSummary` tests, CSV formula neutralization tests, FileEtlStateStore atomic watermark/DLQ/manifest tests, Guidewire config-driven E2E parity test.

#### M4 — Proof of Generality: Second Sample Legacy App End-to-End (Zero New C# Mapper Code)
- **Scope:**
  - Create a distinct second sample legacy application under `examples/acme-billing-crm/` (e.g., **Acme Legacy SaaS Billing CRM** in PostgreSQL DDL):
    - Tables: `crm_organizations` (with self-referencing `parent_org_id` to prove 2-pass self-FK!) -> `Account`, `crm_billing_contacts` -> `Contact`, `crm_subscriptions` (with status/tier mapping + currency/date) -> `Opportunity` (or `Asset`/`Case` + `Opportunity` — recommend `Account`, `Contact`, `Opportunity`, `Case` to also prove a 4th standard Salesforce object beyond Guidewire's 3!).
    - Include deterministic seed data fixture (JSON/SQL) with intentional DQ/DLQ edge cases (missing required field, duplicate case-insensitive External ID test case, invalid email, orphan FK, null-clear update, UTF-8 accented/Vietnamese company names).
    - Run the exact pipeline (`scan` -> `doc` -> `validate-mapping` -> `approve-mapping` -> `plan` -> `run --mock` -> `reconcile`) and commit the generated reference artifacts (`inventory.json`, `db-schema-doc.md`, approved `mapping.yaml`, sample generated run script `run-migration.sh`).
  - **Hard Constraint:** ZERO new C# entity classes or mapper classes for `acme-billing-crm`! Only config + fixtures + E2E test invoking the generic engine.
- **Acceptance Criteria:**
  - Full E2E xUnit test scans `examples/acme-billing-crm/schema.sql`, validates and runs `examples/acme-billing-crm/mapping.yaml` against `MockSalesforceBulkClient`, verifies all 4 target objects (`Account` with 2-pass `Parent.Legacy_ID__c`, `Contact`, `Opportunity`, `Case`), reconciles exact inserted/updated/DLQ counts, verifies idempotent re-run, and asserts zero PII in DLQ/reports.

#### M5 — Post-Migration QA (`Quality-app-skill`), Fulfillment Report, Bilingual Docs & Release
- **Scope:**
  - Extend `quality/requirements.json` (`REQ-008`..`REQ-018`) and `quality/test-cases.json` covering:
    - Scanner & zero-PII profiling, mapping approval gate, SQLi/prod-org/PII security gates, config-driven Guidewire parity, second-app generality, and **post-migration Salesforce QA assertions** (count reconciliation, parent-child referential integrity, `#N/A` null clearing, picklist fidelity, idempotency).
  - Update `quality/trx_to_junit.py` if needed, regenerate `quality/traceability-matrix.html`, update `quality/design-review-report.md` and `quality/security-findings.json` (closing/updating `SEC-001` & `SEC-002` per owner decision).
  - Author `docs/audit/fulfillment-report.md` (exact format in Section 9.3).
  - Update `README.md` (EN) and add `README.vi.md` (VI) with architecture diagram, quickstart for both Guidewire and Acme Billing CRM, and an explicit **Honest Limitations** section ("AI proposes, human approves"; v1 scope boundaries).
  - Tag release (e.g., `v2.0.0`) only after owner approves M5 PR and CI is green.
- **Acceptance Criteria:**
  - `quality.py validate quality` and `quality.py gates quality` pass at **100% requirement coverage, 100% pass rate, 0 orphans, 0 open Critical/High security findings**.
  - Fulfillment report cites verified PRs, commit SHAs, CI run URLs, real test/record/DLQ counts for **both** sample apps, and honest gaps.

---

### 9.3 Mandatory Format for Final Fulfillment Report (`docs/audit/fulfillment-report.md`, M5)

Carbon MUST produce `docs/audit/fulfillment-report.md` containing these exact 5 sections:

1. **Header & Executive Verdict:** Date, release tag/commit SHA, CI run URL, overall fulfillment summary (`X/Y` requirements fulfilled, `A/B` audit risks mitigated).
2. **Requirement-by-Requirement Fulfillment Table:**
   `| Req ID | Requirement | Status (Fulfilled / Partial / Not Done) | Evidence (PR #, Commit, CI Run, Artifact/Test Ref) | Notes / Gaps |`
   (Must cover every owner goal, every safety limit, and `REQ-001`..`REQ-018`.)
3. **Audit-Risk-by-Risk Disposition Table (`R-01`..`R-18`):**
   `| Risk ID | Risk | Pre-Impl Severity | Disposition (Mitigated / Accepted / Open) | Implementation Evidence (File:Line & Test ID) | Residual Risk |`
4. **Verified Execution Metrics (Real Numbers Only — No Estimates):**
   - Side-by-side table for **App 1 (Guidewire PolicyCenter ODS)** and **App 2 (Acme Legacy Billing CRM)** showing:
     - xUnit tests passed / failed / skipped
     - Records extracted / inserted / updated / failed->DLQ (Mock, plus Sandbox if run)
     - Reconciliation status & checksum/sample-field verification result
     - `Quality-app-skill` traceability coverage %, orphan count, security gate result
5. **Honest Gaps & Next Steps:** Explicit list of v1 non-goals (MySQL/Oracle introspectors, physical deletes, automated custom-object deployment via Metadata API, live sandbox testing if mock-only, BYO-key LLM adapter) with clear upgrade path.

---

## 10. Open Questions for the Owner (Defaults Apply Unless Changed)

Please confirm or override any of the following before Carbon starts M1:

1. **Agent interface:** Is **in-repo skill pack (`.agents/skills/salesforce-migration/SKILL.md`) + deterministic .NET CLI** (zero embedded LLM API, zero API spend, zero secrets) approved, or do you want a BYO-key LLM API client inside the CLI? *(Default: skill pack + deterministic CLI; provider adapter documented as extension only.)*
2. **Source DBs in v1:** Is **SQL Server + PostgreSQL (read-only live introspection) + DDL-file-only mode** approved for v1, or should MySQL be added to v1? *(Default: SQL Server + PostgreSQL + DDL-file-only; MySQL/Oracle documented extension.)*
3. **Second sample app domain (M4):** Is **Acme Legacy SaaS Billing CRM** (PostgreSQL DDL with 4 entities including a self-referencing `Account.ParentId` and `Case` in addition to `Account`/`Contact`/`Opportunity`) approved, or do you prefer another domain? *(Default: Acme Legacy Billing CRM.)*
4. **Live Salesforce Sandbox / Developer org testing:** Do you have a dedicated Sandbox or Developer Edition org you want Carbon/owner to test against in M3/M5 (noting Dev Edition's 5 MB storage cap), or should v1 remain **Mock-only in CI** with documented live sandbox instructions? *(Default: Mock-only automated in CI; live sandbox verified manually with `--confirm-sandbox` when org creds are supplied via `user-secrets`.)*
5. **PR merge authority for M1–M5:** Should Carbon auto-merge milestone PRs once CI + CodeQL are green, or should **owner approve and merge every milestone PR**? *(Default: owner approves and merges every milestone PR.)*
6. **Cleanup of pre-existing baseline security findings (`SEC-001` & `SEC-002`):** During M3/M5, should Carbon remove the hardcoded local-Docker `sa` password in `src/Etl.Worker/appsettings.json:3` and replace the personal Developer org URL across `SalesforceOptions.cs:7`, `appsettings.json:6`, `README.md:144,148`, and `SalesforceBulkApiClientPollyTests.cs:21,128` with placeholders? *(Default: Yes, clean up in M3/M5 so security findings reach 0 open/baseline debt.)*
7. **Default ETL state store for generic migrations:** To enforce "never write to any source DB", should the default state store for config-driven `run` be a **local JSON/JSONL directory (`.migration-state/<migrationId>/`)** (zero extra DB required, gitignored), with optional SQL Server/PostgreSQL state DB via a separate `StateStore` connection string? *(Default: local atomic file state store by default; separate DB optional.)*
