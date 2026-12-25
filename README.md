# GuidewireSalesforceEtl (.NET 8 Reference Architecture)

[![CI](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml)

Production-grade **C# / .NET 8** enterprise ETL reference pipeline that extracts **Commercial P&C Insurance** distribution and policy submission data from a simulated **Guidewire PolicyCenter Operational Data Store (ODS)** on **SQL Server 2022** and synchronizes it into **Salesforce** (`Account`, `Contact`, `Opportunity`) using **Salesforce Bulk API 2.0 Upsert**.

---

## Architecture Overview

```mermaid
flowchart LR
    subgraph GW["Guidewire PolicyCenter"]
        PC_CORE["PolicyCenter Core<br/>(Workers' Comp, GL, Auto, Cyber)"]
    end

    subgraph ODS["SQL Server 2022 ODS"]
        T_AGY["dbo.gw_pc_producercode"]
        T_CNT["dbo.gw_pc_producer_contact"]
        T_SUB["dbo.gw_pc_job_submission"]
        T_WM["dbo.etl_watermarks"]
        T_DLQ["dbo.etl_dead_letter_queue"]
        T_HIST["dbo.etl_job_run_history"]
    end

    subgraph WORKER[".NET 8 Streaming ETL Worker"]
        READER["SqlDataReader + IAsyncEnumerable&lt;T&gt;<br/>(High-Watermark + Parent Key Sort)"]
        CHUNKER["Domain Mapper &amp; RFC 4180 CSV Chunker<br/>(UTF-8 No-BOM, Strict LF, #N/A, &lt;150 MB)"]
        ORCH["EtlSyncOrchestrator<br/>(Account -> Contact -> Opportunity)"]
        HTTP["SalesforceBulkApiClient + Polly<br/>(OAuth 2.0 + 429/5xx Backoff + Jitter)"]
        MOCK["MockSalesforceBulkClient<br/>(Default CI / Zero-Secret Simulator)"]
    end

    subgraph SF["Salesforce Org (Bulk API 2.0)"]
        SF_ACC["Account<br/>(Legacy_ID__c)"]
        SF_CON["Contact<br/>(Account.Legacy_ID__c)"]
        SF_OPP["Opportunity<br/>(Account.Legacy_ID__c)"]
    end

    PC_CORE -->|"CDC / Staging"| T_AGY & T_CNT & T_SUB
    T_AGY & T_CNT & T_SUB -->|"Index Seek > @LastWatermark"| READER
    T_WM <-->|"Advance Only on Success"| ORCH
    READER --> CHUNKER --> ORCH
    ORCH -->|"UseMock=false"| HTTP
    ORCH -->|"UseMock=true"| MOCK
    HTTP -->|"5-Step Ingest Upsert"| SF_ACC & SF_CON & SF_OPP
    HTTP & MOCK -->|"failedResults / unprocessed (SqlBulkCopy)"| T_DLQ
    ORCH -->|"Run Telemetry (SqlBulkCopy)"| T_HIST
```

---

## Domain Context & Salesforce Data Mapping

All entities map cleanly to **standard Salesforce objects** using a single custom External ID text field (`Legacy_ID__c`, Unique + External ID) per object so the entire pipeline works out-of-the-box against any **Salesforce Developer Edition** org without custom object proliferation.

|Sync Order|Guidewire ODS Table|Salesforce Object|External ID (`Legacy_ID__c`)|Parent Relationship Header|Field & Domain Transformations|
|:---:|:---|:---|:---|:---|:---|
|**1**|`gw_pc_producercode`<br/>*(Broker Agencies)*|`Account`|`ProducerCode`<br/>*(e.g., `GW-AGY-1001`)*|*(Root Parent)*|`AgencyName` -> `Name`<br/>`AgencyStatus` / `Tier` -> `Type` (`Broker`)<br/>`StateCode` -> `BillingState`<br/>`WrittenPremiumYtd` -> `AnnualRevenue`|
|**2**|`gw_pc_producer_contact`<br/>*(Producers / Underwriters)*|`Contact`|`ContactPublicId`<br/>*(e.g., `GW-CNT-5001`)*|`ParentProducerCode` -> `Account.Legacy_ID__c`|`FirstName` -> `FirstName` (`#N/A` on `NULL`)<br/>`LastName` -> `LastName`<br/>`Email` -> `Email` (explicit SQL `NULL` -> `#N/A`)<br/>`Phone` -> `Phone` (`#N/A` on `NULL`)|
|**3**|`gw_pc_job_submission`<br/>*(Commercial Submissions)*|`Opportunity`|`JobNumber`<br/>*(e.g., `SUB-2026-00001`)*|`ProducerCode` -> `Account.Legacy_ID__c`|`SubmissionTitle` -> `Name`<br/>`QuotedPremiumAmt` -> `Amount`<br/>`EffectiveDate` -> `CloseDate` (`yyyy-MM-dd`)<br/>`LineOfBusiness` -> `Description`<br/>`JobStatus` -> `StageName` *(see below)*|

### Guidewire `JobStatus` -> Salesforce `Opportunity.StageName`
|Guidewire PolicyCenter `JobStatus`|Salesforce `StageName`|
|:---|:---|
|`Draft`, `Underwriting`|`Qualification`|
|`Quoted`|`Proposal/Price Quote`|
|`Bound`, `Issued`|`Closed Won`|
|`Declined`, `Withdrawn`|`Closed Lost`|

---

## Key Engineering Decisions & Trade-Offs

1. **Eliminating Salesforce `UNABLE_TO_LOCK_ROW` Contention via SQL Covering Indexes:**
   When Salesforce Bulk API 2.0 processes child batches (`Contact`, `Opportunity`) in parallel on the server, child rows referencing the same parent `Account` lock that parent record. If rows for `GW-AGY-1001` are scattered across parallel batches, Salesforce throws `UNABLE_TO_LOCK_ROW`. Both `SqlGuidewireOdsReader` and the covering indexes in [01_init_guidewire_ods.sql](sql/01_init_guidewire_ods.sql) sort child deltas by `ParentProducerCode` / `ProducerCode` so siblings co-locate in the same chunk.
2. **Flat `O(1)` Extraction Memory via `SqlDataReader` + `IAsyncEnumerable<T>`:**
   Source tables are never buffered into a `List<T>` or `DataTable`. Rows stream directly from `SqlDataReader` (`CommandBehavior.SequentialAccess`) through `CsvChunkingProcessor`, which flushes UTF-8 BOM-free CSV chunks strictly under Salesforce's 150 MB payload limit (default 100 MiB).
3. **Strict Bulk API 2.0 CSV Protocol (`LF` + `#N/A` + External ID Headers):**
   - Emits `0x0A` (`\n`) line endings regardless of whether the worker runs on Windows or Linux.
   - Maps SQL `NULL` values to `#N/A` so updates clear stale values in Salesforce rather than being silently ignored.
   - Resolves parent `Account` relationships server-side via `Account.Legacy_ID__c` headers—eliminating pre-sync SOQL ID lookup round-trips.
4. **Partial-Failure Isolation (`SqlBulkCopy` DLQ) vs. Atomic Watermark Advancement:**
   Row-level validation errors returned in `failedResults` or `unprocessedRecords` (such as the **12 intentionally malformed rows** created by `--seed`) are isolated into `dbo.etl_dead_letter_queue` via `SqlBulkCopy` with PII redacted, allowing the `3,988` valid records to commit. High-watermarks in `dbo.etl_watermarks` advance **only** after the entire `Account -> Contact -> Opportunity` orchestration completes without fatal transport/job errors.
5. **Dual-Mode Execution (`Mock` Default vs. `Live` Org):**
   `MockSalesforceBulkClient` (`Salesforce:UseMock = true`) validates binary `LF` invariants, headers, External ID foreign keys, `#N/A` field clearing, and `sf__Created` upsert idempotency in-memory—allowing CI pipelines and local evaluations to run 100% green with zero external credentials.

---

## Solution Structure

- [src/Etl.Core](src/Etl.Core): Domain entities, Salesforce DTOs, `GuidewireToSalesforceMapper`, BOM-free `Rfc4180CsvStreamWriter` / `Rfc4180CsvReader`, `< 150 MB` `CsvChunkingProcessor`, and `EtlSyncOrchestrator`.
- [src/Etl.Infrastructure](src/Etl.Infrastructure): `SqlGuidewireOdsReader`, `SqlEtlStateStore` (`SqlBulkCopy`), `SqlGuidewireOdsSeeder`, `SalesforceAuthClient` (OAuth 2.0 Client Credentials), `SalesforceBulkApiClient` (Polly backoff + jitter), and `MockSalesforceBulkClient`.
- [src/Etl.Worker](src/Etl.Worker): `.NET 8` CLI Worker host supporting `--seed`, `--run-sync`, and `--in-memory-ods`.
- [tests/Etl.Tests](tests/Etl.Tests): xUnit test suite covering domain status transitions, binary CSV `LF`/`#N/A` invariants, chunk splitting, Polly HTTP `429`/`503` retries, and 4,000-row end-to-end reconciliation.

---

## Quickstart Guide

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`8.0.x`)
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) *(for SQL Server 2022 ODS; optional when using `--in-memory-ods`)*

### Option A: Instant Zero-Docker Demo (In-Memory ODS + Mock Salesforce)
Run the full 4,000-record seed + parent-to-child Bulk API 2.0 sync immediately on any machine:

```bash
dotnet build GuidewireSalesforceEtl.sln -c Release
dotnet test GuidewireSalesforceEtl.sln -c Release
dotnet run --project src/Etl.Worker -c Release -- --in-memory-ods --seed --run-sync
```

### Option B: Full Local Stack (SQL Server 2022 Docker + Mock Salesforce)
1. **Start SQL Server 2022 ODS:**
   ```bash
   docker compose up -d
   ```
   Wait ~15 seconds for `docker ps` to report `(healthy)` on `guidewire-ods-sql2022`.

2. **Seed 4,000 Guidewire Commercial P&C Rows (300 Agencies, 1,200 Producers, 2,500 Submissions + 12 DLQ Test Rows):**
   ```bash
   dotnet run --project src/Etl.Worker -- --seed
   ```
   *Note: `--seed` automatically creates `GuidewireOds`, all staging/audit tables, and covering indexes if not yet initialized, or you can run `sql/01_init_guidewire_ods.sql` directly.*

3. **Execute Parent-to-Child Synchronization & Print Reconciliation Table:**
   ```bash
   dotnet run --project src/Etl.Worker -- --run-sync
   ```
   Expected reconciliation output:
   - `Account`: `300` Extracted | `300` Inserted | `0` Failed -> DLQ
   - `Contact`: `1,200` Extracted | `1,192` Inserted | `8` Failed -> DLQ *(4 missing `LastName`, 4 malformed `Email`)*
   - `Opportunity`: `2,500` Extracted | `2,496` Inserted | `4` Failed -> DLQ *(2 unknown `GW-AGY-9999`, 2 missing `Name`)*

### Option C: Live Salesforce Developer Edition Org Mode
1. **Configure Custom External ID Field in Salesforce Setup -> Object Manager:**
   On **`Account`**, **`Contact`**, and **`Opportunity`**, create a custom field:
   - **Data Type:** `Text(64)`
   - **Field Label:** `Legacy ID` / **Field Name:** `Legacy_ID` (`Legacy_ID__c`)
   - Check **External ID** and **Unique (Treat "ABC" and "abc" as duplicate values)**.

2. **Configure Connected App / External Client App (OAuth 2.0 Client Credentials Flow):**
   Enable **Client Credentials Flow** in your Salesforce Developer Edition org (`https://orgfarm-723f4284e3-dev-ed.develop.my.salesforce.com` or your custom My Domain URL) and assign an integration user with API & Bulk API 2.0 permissions.

3. **Store Secrets Securely via `dotnet user-secrets` (Never Commit Secrets):**
   ```bash
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:DomainUrl" "https://orgfarm-723f4284e3-dev-ed.develop.my.salesforce.com"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientId" "<YOUR_CONSUMER_KEY>"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientSecret" "<YOUR_CONSUMER_SECRET>"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:UseMock" "false"
   ```

4. **Run Live Synchronization:**
   ```bash
   dotnet run --project src/Etl.Worker -- --seed --run-sync
   ```

---

## Quality & Traceability (`Quality-app-skill`)

This repository applies [`Quality-app-skill`](https://github.com/ldo11/Quality-app-skill) under [`quality/`](quality/):

- **Requirements**: [`quality/requirements.json`](quality/requirements.json) (7 inferred functional/NFR requirements).
- **Test Cases**: [`quality/test-cases.json`](quality/test-cases.json) (13 xUnit tests mapped 1:1 with zero orphans).
- **Design Review (Read-Only)**: [`quality/design-review-report.md`](quality/design-review-report.md).
- **Traceability Matrix**: [`quality/traceability-matrix.html`](quality/traceability-matrix.html) (regenerated in CI from live `dotnet test` TRX results converted to tagged JUnit XML via `quality/trx_to_junit.py`).
- **Quality Gates**: [`quality/quality-gates.json`](quality/quality-gates.json) enforced on every PR and push to `main`.

## License

MIT © 2026 [ldo11](LICENSE)
