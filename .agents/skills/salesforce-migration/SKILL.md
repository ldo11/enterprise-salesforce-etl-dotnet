---
name: salesforce-migration
description: Agent-agnostic, config-first legacy SQL/ORM-to-Salesforce Bulk API 2.0 migration workflow with deterministic scanning, zero-PII profiling, declarative mapping.yaml proposals, mandatory cryptographic SHA-256 human approval, pre-load DQ gates, Mock dry-runs, sandbox-only execution, and Quality-app-skill post-migration verification. Use when migrating a legacy SQL Server, PostgreSQL, or DDL/ORM application to Salesforce. Do NOT bypass the human approval gate, write to source databases, expose raw PII/secrets, or target production Salesforce orgs.
---

# salesforce-migration (Agent-Agnostic Migration Skill Pack — v1.0)

Execute legacy-to-Salesforce data migrations through deterministic `.NET 8` CLI subcommands (`src/Etl.Worker`) where **AI proposes and a human explicitly approves** every schema mapping before execution.

## Mandatory Safety & Governance Rules

1. **Read-Only Source Access**: Never execute `INSERT`, `UPDATE`, `DELETE`, `ALTER`, `DROP`, or `TRUNCATE` against a customer source database. ETL watermarks, DLQ records, run history, and `sf__Id` manifests live strictly inside `.migration-state/<migrationId>/` (or a dedicated state database).
2. **Zero-PII & Zero-Secret Artifacts**: Never inspect or paste raw database rows, `.env` values, connection string passwords, or bearer tokens into prompts, `inventory.json`, `db-schema-doc.md`, `mapping.yaml`, DLQ payloads, or reports. Always supply source DB credentials via `--connection-env <ENV_VAR>` and Salesforce credentials via `dotnet user-secrets` or environment variables.
3. **Mandatory Human-Approval Gate (`SHA-256` Locked)**: After proposing `mapping.yaml` and running `validate-mapping`, **STOP** and present the mapping table, low-confidence fields (`< 0.80`), picklist mappings, and pre-flight warnings to the human operator. Never run `approve-mapping` autonomously without explicit human confirmation.
4. **Never Target Production Salesforce**: Live mode (`--confirm-sandbox`) allows only `*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, and `*.scratch.my.salesforce.com` over `https://`. Production Salesforce domains are hard-blocked.
5. **Upsert-Only (`v1`)**: `target.operation` must be `upsert`. Bulk `delete` and `hardDelete` are prohibited.
6. **Third-Party Schema Licensing & IP Notice (`R-17`)**: Keep proprietary ERP/CRM scan outputs inside the gitignored `migration-work/` directory. Confirm organizational licensing/ToS authorization before inspecting vendor schemas or sending schema metadata to external AI providers.

## 9-Step Deterministic Migration Workflow

### Step 1 — Deterministic Source Scan (`inventory.json`)
Run offline DDL + codebase scan, or read-only live database introspection:

```bash
# Offline DDL + codebase scan (zero live DB required)
dotnet run --project src/Etl.Worker -- scan \
  --source-dir <path-to-legacy-repo> \
  --ddl <path-to-schema.sql> \
  --out migration-work/inventory.json

# Or read-only live SQL Server / PostgreSQL introspection with sample-free aggregate profiling
export READONLY_SOURCE_CONN="<read-only-connection-string>"
dotnet run --project src/Etl.Worker -- scan \
  --db-provider postgres \
  --connection-env READONLY_SOURCE_CONN \
  --profile \
  --out migration-work/inventory.json
```

### Step 2 — Generate Human-Readable DB Documentation (`db-schema-doc.md`)
```bash
dotnet run --project src/Etl.Worker -- doc \
  --inventory migration-work/inventory.json \
  --out migration-work/db-schema-doc.md
```

### Step 3 — Draft `mapping.yaml` (AI Proposal Phase)
Read **only** `migration-work/inventory.json` and `migration-work/db-schema-doc.md` (plus user domain guidance). Draft `migration-work/mapping.yaml` (`schemaVersion: "1.0"`) adhering to:
- `approval.status: draft`
- Populate `confidence` (`0.0`..`1.0`) and clear `rationale` on **every** field mapping.
- Set `pii: true` on all personal data fields (`FirstName`, `LastName`, `Email`, `Phone`, tax/national IDs, addresses) so DLQ diagnostics redact values automatically.
- Set `nullableClear: true` on nullable fields that should emit `#N/A` in Bulk API 2.0 CSV uploads to clear stale values on delta updates.
- Set `parentSortKey` on child entities (`Contact`, `Opportunity`, `Case`, etc.) to sort extracts by parent key and avoid Salesforce `UNABLE_TO_LOCK_ROW` contention (`R-06`).
- For self-referencing entities (e.g., `Account` with `Parent.Legacy_ID__c`), list the self-lookup header in `selfReferencePass2Fields: ["Parent.Legacy_ID__c"]` so execution splits into a safe 2-pass upsert (`R-11`).
- For picklists (`map_values`), declare explicit `onUnmapped: fail | default | quarantine` (default `fail`) and map RecordTypes via `RecordType.DeveloperName` rather than hardcoded 18-char org IDs (`R-09`).

### Step 4 — Validate Mapping & Generate Salesforce Metadata Plan
```bash
dotnet run --project src/Etl.Worker -- validate-mapping \
  --inventory migration-work/inventory.json \
  --mapping migration-work/mapping.yaml \
  --out-metadata-plan migration-work/salesforce-metadata-plan.md
```
Fix all validation errors before proceeding. Review all warnings (field-length truncation `DQ-05`, heuristic FKs `< 0.80`, low-confidence mappings, missing `parentSortKey`).

### Step 5 — MANDATORY HUMAN GATE (STOP FOR REVIEW)
Present to the human operator:
1. Entity topological load order (including any 2-pass self-reference steps).
2. Field mappings with `confidence < 0.80` or heuristic FK dependencies.
3. Required target org custom External ID fields and picklist values from `salesforce-metadata-plan.md`.
4. All validation warnings (e.g., source `VARCHAR(254)` vs Salesforce `Contact.Email(80)`).

Wait for the human operator to confirm approval or request edits.

### Step 6 — Lock Cryptographic Human Approval (`approve-mapping`)
Only after explicit human sign-off, stamp `approval.status: approved`, `approvedBy`, `approvedAtUtc`, and `approval.specSha256`:

```bash
dotnet run --project src/Etl.Worker -- approve-mapping \
  --mapping migration-work/mapping.yaml \
  --approver "<human-approver-name-or-handle>"
```
Any subsequent edit to `mapping.yaml` invalidates `specSha256` and blocks `run` until re-validated and re-approved.

### Step 7 — Pre-Load Data Quality Plan & Mock Dry-Run
Run deterministic `DQ-01`..`DQ-10` checks + API/Developer-Edition storage budget estimation, then execute a full dry-run against `MockSalesforceBulkClient` and generate a reconciliation report:

```bash
dotnet run --project src/Etl.Worker -- plan \
  --inventory migration-work/inventory.json \
  --mapping migration-work/mapping.yaml \
  --out migration-work/dq-report.json

dotnet run --project src/Etl.Worker -- run \
  --mapping migration-work/mapping.yaml \
  --mock \
  --state-dir .migration-state

dotnet run --project src/Etl.Worker -- reconcile \
  --run-dir .migration-state/<migrationId> \
  --out migration-work/reconciliation-report.md
```

### Step 8 — Optional Sandbox / Developer Org Canary & Execution
1. Provision required `Legacy_ID__c` External ID fields and picklist values from `salesforce-metadata-plan.md` in the target Sandbox/Developer org.
2. Configure Connected App credentials via `dotnet user-secrets` (never commit to `appsettings.json`).
3. Run a small canary first (`--limit 100`) to surface org-specific Flows, Triggers, Validation Rules, or Duplicate Rules (`R-07`), then run the full sandbox load:

```bash
dotnet run --project src/Etl.Worker -- run \
  --mapping migration-work/mapping.yaml \
  --confirm-sandbox \
  --limit 100
```

### Step 9 — Post-Migration QA (`Quality-app-skill`)
Verify count reconciliation (`Extracted == Inserted + Updated + FailedToDlq`), parent-child lookup integrity, `#N/A` null-clearing behavior, idempotent re-run stability, zero PII in DLQ/logs, and traceability gates:

```bash
python3 .agents/skills/quality-app/scripts/quality.py validate quality
python3 .agents/skills/quality-app/scripts/quality.py matrix quality --out quality/traceability-matrix.html
python3 .agents/skills/quality-app/scripts/quality.py gates quality
```

## Optional Extension Boundary: BYO-Key LLM Provider Adapter

`v1` deliberately embeds **zero LLM API SDKs and zero API keys** inside the `.NET` runtime so CI remains 100% deterministic, zero-cost, and secret-free. Teams wishing to automate draft `mapping.yaml` generation outside an interactive coding agent can implement an external pre-processor (`IMappingProposalProvider`) that consumes `inventory.json` (never raw DB rows) and emits a `draft` `mapping.yaml` that still passes through `validate-mapping` and the mandatory human `approve-mapping` SHA-256 gate.
