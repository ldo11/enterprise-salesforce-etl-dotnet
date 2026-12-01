# GitHub Copilot & AI Agent Engineering Instructions (`GuidewireSalesforceEtl`)

All code generated or modified in this repository MUST adhere strictly to the following architectural, performance, resilience, and security invariants.

## 1. C# / .NET 8 Async Streaming & Memory Discipline
- Target `.NET 8` (`net8.0`) with `<Nullable>enable</Nullable>` and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- **Never materialize full ODS tables into `List<T>` or `DataTable` during extraction.** Always stream rows asynchronously from `SqlDataReader` via `IAsyncEnumerable<T>` using `[EnumeratorCancellation] CancellationToken`.
- Pass `CancellationToken` through every async boundary (`SqlConnection`, `SqlCommand`, `SqlBulkCopy`, `HttpClient`, stream writers, and orchestrator loops).
- Keep `Etl.Core` free of infrastructure dependencies (`Microsoft.Data.SqlClient`, `HttpClient`, `Polly`); depend exclusively on clean interfaces (`IGuidewireOdsReader`, `IEtlStateStore`, `ISalesforceBulkClient`).

## 2. SQL Server 2022 Set-Based Indexing & Lock Mitigation
- Every incremental extraction query MUST filter on `LastModifiedUtc > @LastWatermark` backed by a covering nonclustered index `(LastModifiedUtc, <ParentOrBusinessKey>) INCLUDE (...)`.
- **Prevent Salesforce `UNABLE_TO_LOCK_ROW` errors:** Child entity queries (`gw_pc_producer_contact` and `gw_pc_job_submission`) MUST sort by their parent Account External ID (`ORDER BY ParentProducerCode ASC` / `ORDER BY ProducerCode ASC`) so child rows sharing a parent `Account` are co-located in the same Bulk API 2.0 batch.
- Persist Dead-Letter Queue (`dbo.etl_dead_letter_queue`) and Job Audit (`dbo.etl_job_run_history`) records using set-based `SqlBulkCopy` (`EnableStreaming = true`)—never row-by-row `INSERT` loops.
- Advance `dbo.etl_watermarks` only after an entity's Bulk API 2.0 job completes and any `failedResults` / `unprocessedRecords` are durably persisted to `dbo.etl_dead_letter_queue`.

## 3. Salesforce Bulk API 2.0 Protocol Invariants
- **Line Endings:** Always emit strict `LF` (`\n`, `0x0A`) line endings in CSV payloads and specify `"lineEnding": "LF"` when creating Bulk API 2.0 ingest jobs—even when running on Windows hosts.
- **Explicit Null Semantics:** Map SQL `NULL` values on nullable fields (such as `Contact.Email`, `Contact.Phone`, `Contact.FirstName`) to `#N/A` in CSV output so Salesforce clears stale values during `upsert`.
- **External ID Relationships:** Reference parent objects via External ID CSV headers (`Account.Legacy_ID__c`) rather than pre-querying 18-character Salesforce IDs.
- **Payload Sizing:** Automatically split CSV streams so no `PUT /batches` upload approaches Salesforce's 150 MB payload ceiling (default chunk target <= 100 MB), repeating the CSV header row at the top of each chunk.
- **Resilience:** Wrap outbound Salesforce HTTP calls with `IHttpClientFactory` + Polly exponential backoff with jitter for HTTP `429 Too Many Requests`, `5xx`, and transient socket failures.

## 4. Zero-PII & Secret Hygiene
- **Never commit secrets:** `ClientId`, `ClientSecret`, connection passwords, and bearer tokens must be supplied via `dotnet user-secrets` or environment variables—never committed in `appsettings*.json`, tests, or documentation.
- **Zero-PII Logging:** Never log raw `Email`, `Phone`, `FirstName`, `LastName`, or OAuth tokens to `ILogger` or console output. Log only non-PII correlation identifiers (`JobRunId`, `SalesforceJobId`, `Legacy_ID__c`, `ProducerCode`, `JobNumber`, aggregate counts, and Salesforce error codes). Redact PII fields before storing diagnostic JSON in `dbo.etl_dead_letter_queue`.
