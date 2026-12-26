# Enterprise Salesforce AI-Assisted Migration & Bulk API 2.0 Toolkit (`.NET 8` — v2.0.0)

**[English](README.md) | [Tiếng Việt](README.vi.md)**

[![CI](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml)
[![CodeQL](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/codeql.yml/badge.svg)](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/codeql.yml)

Production-grade **C# / .NET 8** agent-agnostic, config-first legacy-to-Salesforce migration toolkit built on **Salesforce Bulk API 2.0 Upsert**.

> **Core Governance Principle — AI Proposes, Human Approves:**
> An AI coding agent (via [`.agents/skills/salesforce-migration/SKILL.md`](.agents/skills/salesforce-migration/SKILL.md)) inspects **zero-PII, sample-free** schema inventories (`inventory.json`) to propose a declarative `mapping.yaml` with per-field confidence and rationale. **Execution is cryptographically blocked** unless a human reviewer explicitly approves the mapping (`approve-mapping`), locking `approval.specSha256`.

---

## Architecture Overview

```mermaid
flowchart LR
    subgraph SRC["Read-Only Legacy Sources"]
        PG["PostgreSQL / SQL Server<br/>(Read-Only + Mandatory TLS)"]
        DDL["Offline SQL DDL &amp;<br/>C# ORM / Config Keys"]
    end

    subgraph SCAN["M1: Zero-PII Deterministic Scanner"]
        INV["inventory.json v1.0<br/>(FK Heuristics &lt;0.80, 0 Raw Rows)"]
        DOC["db-schema-doc.md<br/>(Mermaid ER + Catalog)"]
    end

    subgraph GATE["M2: Declarative Mapping &amp; Human Gate"]
        SKILL["AI Agent Skill Pack<br/>(Proposes mapping.yaml)"]
        VAL["MappingValidator + Kahn DAG<br/>(1-Pass &amp; 2-Pass Self-FK)"]
        SHA["MappingApprovalGate<br/>(Canonical SHA-256 Lock)"]
    end

    subgraph EXEC["M3: Generic Bulk API 2.0 Engine"]
        PLAN["PreLoadDataQualityChecker<br/>(DQ-01..DQ-10 + 5 MB Dev Cap)"]
        ORCH["ConfigDrivenSyncOrchestrator<br/>(&lt;150 MB UTF-8 LF #N/A Chunks)"]
        STATE["FileEtlStateStore<br/>(.migration-state/ + sf__Id Manifest)"]
    end

    subgraph TARGET["Salesforce Target (Never Prod)"]
        MOCK["MockSalesforceBulkClient<br/>(Default Zero-Secret CI/Local)"]
        SBX["Allowlisted Sandbox / Dev Org<br/>(--confirm-sandbox + Polly + 401 Refresh)"]
    end

    PG & DDL -->|"scan"| INV -->|"doc"| DOC
    INV & DOC --> SKILL -->|"validate-mapping"| VAL
    VAL -->|"Human Review + approve-mapping"| SHA
    SHA -->|"plan"| PLAN -->|"run"| ORCH
    ORCH <-->|"Zero Source DB Writes"| STATE
    ORCH -->|"--mock"| MOCK
    ORCH -->|"--confirm-sandbox"| SBX
```

---

## Five Non-Negotiable Safety Controls

1. **Read-Only Source Isolation**: Introspectors and generic SQL extractors enforce `ApplicationIntent=ReadOnly` + `Encrypt=Mandatory` (SQL Server) and `default_transaction_read_only=on` (PostgreSQL). ETL watermarks, DLQ rows, run history, and `sf__Id` manifests live in a separate local atomic `FileEtlStateStore` (`.migration-state/<migrationId>/`) — **zero writes to any customer source database**.
2. **Cryptographic Human-Approval Gate**: `run` verifies `approval.status == "approved"`, non-empty `approval.approvedBy`, and constant-time equality of `approval.specSha256` before reading a single row. Any post-approval edit to `mapping.yaml` invalidates the hash and blocks execution.
3. **Hard Production-Salesforce Blocker**: `SalesforceHostGuard` rejects production Salesforce domains (`login.salesforce.com`, `*.my.salesforce.com` without an allowed suffix) and plaintext HTTP on both `DomainUrl` and OAuth `instance_url`, requiring `--confirm-sandbox` plus `*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, or `*.scratch.my.salesforce.com`.
4. **Zero-PII Sample-Free Scanning & Error Scrubbing**: `scan` collects catalog metadata and optional SQL aggregates (`COUNT(*)`, `COUNT(col)`, `COUNT(DISTINCT col)`, `MIN/MAX(LEN)`) only — zero raw rows, zero `.env` or `appsettings.json` values. `PiiRedactor` scrubs emails, phones, SSNs, bearer tokens, and password pairs from DLQ `ErrorMessage` and HTTP `ErrorSummary`, while `SafeReportCsvWriter` neutralizes spreadsheet formula injection (`=`, `+`, `-`, `@`, `\t`, `\r`) on human CSV exports without altering Bulk API 2.0 uploads.
5. **Upsert-Only & SQL Identifier Allowlisting**: `target.operation` permits `upsert` only (`delete`/`hardDelete` rejected). Every SQL identifier is reconstructed from `StrictIdentifierValidator`'s constant alphanumeric/underscore allowlist and all filter/watermark values use typed `DbParameter` bindings.

---

## Included Reference Applications (Two Distinct Legacy Domains)

| Capability | App 1: Guidewire PolicyCenter Commercial P&C ODS | App 2: Acme Legacy SaaS Billing CRM |
|---|---|---|
| **Source Dialect** | SQL Server 2022 (`sql/01_init_guidewire_ods.sql`) | PostgreSQL 16 (`examples/acme-billing-crm/schema.sql`) |
| **Config Path** | [`examples/guidewire/mapping.yaml`](examples/guidewire/mapping.yaml) | [`examples/acme-billing-crm/mapping.yaml`](examples/acme-billing-crm/mapping.yaml) |
| **Domain C# Mapper Code** | Legacy baseline preserved + 100% config-driven parity | **Zero Acme C# entity or mapper classes** (`100%` config-only) |
| **Target Objects** | `Account`, `Contact`, `Opportunity` | `Account` (**2-pass self-FK** `Parent.Legacy_ID__c`), `Contact`, `Opportunity`, `Case` |
| **Verified Dataset** | `4,000` rows (`300` Account, `1,192` Contact, `2,496` Opportunity, `12` DLQ, `3,988` manifest IDs) | `46` rows (`1` soft-deleted filtered out -> `38` created across 4 objects, `7` Pass-2 hierarchy updates, `8` DLQ, `45` manifest IDs) |

---

## CLI Reference (`src/Etl.Worker`)

```text
dotnet run --project src/Etl.Worker -- <subcommand> [options]

Subcommands:
  scan              Scan C# ORM/config keys, SQL DDL files, and/or read-only SQL Server/PostgreSQL into inventory.json
  doc               Render deterministic Markdown DB documentation (with Mermaid ER diagram) from inventory.json
  validate-mapping  Validate mapping.yaml against inventory.json, verify Kahn DAG/2-pass order, emit metadata plan
  approve-mapping   Stamp canonical SHA-256 human approval metadata onto mapping.yaml after review
  plan              Run DQ-01..DQ-10 pre-load checks and Bulk API 2.0 / 5 MB Developer Edition storage estimation
  run               Execute config-driven Bulk API 2.0 Upsert (--mock default, or --confirm-sandbox)
  reconcile         Render zero-PII Markdown reconciliation report and optional formula-safe DLQ CSV

Legacy Guidewire Demo Flags (100% backward-compatible):
  --in-memory-ods --seed --run-sync
```

---

## Quickstart Guide

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`8.0.x`)
- Python `3.10+` *(for `Quality-app-skill` validation & traceability matrix)*
- Docker *(optional — only needed if running a local SQL Server/PostgreSQL container instead of offline DDL/JSON fixtures)*

### 1. Build & Run Full Test Suite (Zero External Secrets)
```bash
dotnet build GuidewireSalesforceEtl.sln -c Release
dotnet test GuidewireSalesforceEtl.sln -c Release
```

### 2. Run Reference App 2 — Acme Legacy SaaS Billing CRM (PostgreSQL, Config-Only, 4 Objects)
Execute the committed 6-step runner script (`scan` -> `doc` -> `validate-mapping` -> `plan` -> `run --mock` -> `reconcile`):

```bash
./examples/acme-billing-crm/run-migration.sh
```
Outputs land in `migration-work/acme-billing-crm/` and `.migration-state/acme-billing-crm/`:
- `Account` Pass 1: `8` extracted / `8` inserted / `0` DLQ *(1 soft-deleted org excluded by filter)*
- `Account:Pass2` (Self-FK `Parent.Legacy_ID__c`): `8` extracted / `7` updated / `1` DLQ *(orphan parent `ACME-ORG-9999`)*
- `Contact`: `12` extracted / `9` inserted / `3` DLQ *(case-insensitive duplicate key, missing `LastName`, invalid `Email`)*
- `Opportunity`: `15` extracted / `13` inserted / `2` DLQ *(orphan org, negative MRR)*
- `Case`: `10` extracted / `8` inserted / `2` DLQ *(unmapped legacy status quarantine, orphan contact)*

### 3. Run Reference App 1 — Guidewire PolicyCenter Commercial P&C ODS (4,000 Rows)
Run via the generic config-driven engine using [`examples/guidewire/mapping.yaml`](examples/guidewire/mapping.yaml):

```bash
mkdir -p migration-work/guidewire
dotnet run --project src/Etl.Worker -- scan --source-dir . --ddl sql/01_init_guidewire_ods.sql --out migration-work/guidewire/inventory.json
dotnet run --project src/Etl.Worker -- validate-mapping --inventory migration-work/guidewire/inventory.json --mapping examples/guidewire/mapping.yaml --require-approved
dotnet run --project src/Etl.Worker -- plan --inventory migration-work/guidewire/inventory.json --mapping examples/guidewire/mapping.yaml --in-memory-guidewire --out migration-work/guidewire/dq-report.json
dotnet run --project src/Etl.Worker -- run --mapping examples/guidewire/mapping.yaml --mock --in-memory-guidewire
dotnet run --project src/Etl.Worker -- reconcile --run-dir .migration-state/guidewire-pc-ods --out migration-work/guidewire/reconciliation-report.md
```
Expected reconciliation parity (`4,000` rows): `300/300` `Account`, `1,192/8` `Contact`, `2,496/4` `Opportunity`, `12` zero-PII DLQ rows, `3,988` `sf__Id` manifest entries.

### 4. Optional Live Salesforce Sandbox / Developer Edition Canary Run
1. Provision required `Legacy_ID__c` (`Text(80)`, `External ID`, `Unique Case-Insensitive`) and picklist values listed in the generated `salesforce-metadata-plan.md` inside your **Sandbox**, **Developer Edition**, or **Scratch** org (**never Production**).
2. Store Connected App OAuth 2.0 Client Credentials via `dotnet user-secrets` (never commit secrets):
   ```bash
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:DomainUrl" "https://<your-sandbox>.sandbox.my.salesforce.com"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientId" "<YOUR_CONSUMER_KEY>"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientSecret" "<YOUR_CONSUMER_SECRET>"
   ```
3. Run a small 100-row canary first (`--limit 100` — especially important on Developer Edition orgs capped at **5 MB** data storage / ~2,500 records):
   ```bash
   export READONLY_SOURCE_CONN="<your-readonly-db-connection-string>"
   dotnet run --project src/Etl.Worker -- run \
     --mapping migration-work/mapping.yaml \
     --connection-env READONLY_SOURCE_CONN \
     --confirm-sandbox \
     --limit 100
   ```

---

## Honest Limitations & v1 Scope Boundaries

- **AI Proposes, Human Approves (Not Unattended Autonomous Migration)**: Schema semantics, unit conversions, status lifecycles, and regulatory PII classifications require domain judgment. The toolkit intentionally blocks execution until a human reviews `mapping.yaml` and runs `approve-mapping`.
- **Supported Source Databases in v1**: Live read-only introspection and extraction support **SQL Server** and **PostgreSQL**, plus offline **DDL-file-only** and **JSON-fixture** modes. MySQL and Oracle require implementing `ISchemaIntrospector` and `IGenericSourceReader`.
- **No Embedded LLM API / Zero Token Spend in Runtime**: The `.NET 8` CLI embeds no OpenAI/Anthropic/Gemini SDKs or API keys. Any coding agent follows [`.agents/skills/salesforce-migration/SKILL.md`](.agents/skills/salesforce-migration/SKILL.md); an optional external `IMappingProposalProvider` pre-processor can wrap `inventory.json` if desired.
- **Upsert-Only (`v1`)**: Bulk `delete` and `hardDelete` are blocked by design. Legacy soft-deletes are handled via declarative `filter` rules (`is_deleted = false`) or status field mappings.
- **Manual Custom Metadata Provisioning**: Custom External ID fields (`Legacy_ID__c`), custom fields (`*__c`), and picklist values are documented in `salesforce-metadata-plan.md` for controlled deployment via SFDX / Change Sets rather than mutated automatically via Metadata API at runtime.
- **Complex Multi-Table Cycles & Polymorphic Lookups**: Self-referencing hierarchies (e.g., `Account.ParentId`) execute automatically in 2 passes, whereas multi-table circular dependencies (`A -> B -> A`) fail validation and require an explicit human cycle-break split.
- **CI Runs Mock Mode Only**: GitHub Actions CI verifies all 42 test cases (`49` xUnit executions) deterministically against `MockSalesforceBulkClient` with zero external secrets; live org Flows, Triggers, Validation Rules, and Duplicate Rules must be validated via a `--confirm-sandbox --limit 100` canary in a real Sandbox.
- **Third-Party Schema IP & Licensing (`R-17`)**: Keep proprietary vendor/ERP scan outputs inside the gitignored `migration-work/` folder and verify licensing/ToS before sharing schema metadata with external AI services.

---

## Quality, Security & Fulfillment Evidence

- **Pre-Implementation Audit & Plan**: [`docs/audit/pre-implementation-audit.md`](docs/audit/pre-implementation-audit.md)
- **Final Fulfillment Report (M0–M5)**: [`docs/audit/fulfillment-report.md`](docs/audit/fulfillment-report.md)
- **Requirements (`REQ-001`..`REQ-018`)**: [`quality/requirements.json`](quality/requirements.json) (`100.0%` coverage, `0` orphans)
- **Test Cases (`TC-001`..`TC-042`)**: [`quality/test-cases.json`](quality/test-cases.json) (`42` mapped cases / `49` xUnit executions)
- **Security Findings & Report**: [`quality/security-findings.json`](quality/security-findings.json) & [`quality/security-report.md`](quality/security-report.md) (`0` open findings, CodeQL `0` alerts)
- **Design Review**: [`quality/design-review-report.md`](quality/design-review-report.md)
- **Standalone HTML Traceability Matrix**: [`quality/traceability-matrix.html`](quality/traceability-matrix.html)

## License

MIT © 2026 [ldo11](LICENSE)
