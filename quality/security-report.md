# Security Audit & Code Scanning Report — enterprise-salesforce-etl-dotnet (v2.0.0)

- **Date**: `2026-12-25`
- **Project**: `enterprise-salesforce-etl-dotnet` (`.NET 8`, `net8.0`)
- **Open Critical / High / Medium / Low Findings**: `0` (`6/6` historical & audit findings remediated and verified via regression tests)

---

## 1. STRIDE Trust Boundaries & Threat Model

| Trust Boundary | Data Crossing Boundary | Primary STRIDE Threats | Enforced Controls & Evidence |
|---|---|---|---|
| **Source DB / DDL -> Scanner (`M1`)** | SQL Server / PostgreSQL catalog metadata, DDL scripts, C# ORM attributes, `appsettings*.json` | **Information Disclosure** (raw PII rows, `.env` secrets, inline passwords); **Tampering** (writes to legacy source DB) | Read-only connections (`ApplicationIntent=ReadOnly`, `Encrypt=Mandatory`, `default_transaction_read_only=on`), `SELECT`-only aggregate profiler, literal scrubbing in `SqlDdlScanner`, key-only JSON walk in `CodebaseSchemaScanner`, secret-pattern guard in `SchemaInventorySerializer` (`TC-014`..`TC-017`). |
| **AI Agent Proposal -> Execution (`M2/M3`)** | Declarative `mapping.yaml` specification | **Tampering / Integrity** (hallucinated or post-approval modified field mapping); **Elevation / Injection** (malicious table/column identifiers or `delete` operation) | Mandatory human approval locked by canonical UTF-8 SHA-256 (`MappingApprovalGate`, `CryptographicOperations.FixedTimeEquals`), `StrictIdentifierValidator` allowlist reconstruction, `upsert`-only enforcement (`TC-021`, `TC-022`, `TC-025`, `TC-029`, `TC-034`). |
| **ETL Worker -> Salesforce Bulk API 2.0 (`M3`)** | OAuth 2.0 Client Credentials + RFC 4180 CSV batches | **Tampering** (accidental write to Production Salesforce org); **Spoofing / SSRF** (redirected `instance_url`); **Denial of Service** (429/401/150 MB limits) | `SalesforceHostGuard` allowing only HTTPS `*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, `*.scratch.my.salesforce.com` + `--confirm-sandbox`; reactive HTTP 401 token refresh; `<150 MB` chunking (`TC-008`, `TC-012`, `TC-031`, `TC-032`). |
| **ETL Worker -> Local State / Reports (`M3`)** | `.migration-state/<migrationId>/` DLQ, watermarks, manifests, human CSV exports | **Information Disclosure** (PII/tokens in `ErrorMessage` or `RedactedPayloadJson`); **Tampering** (CSV formula/DDE injection, source DB state writes) | Dedicated `FileEtlStateStore` (zero source DB writes), `PiiRedactor.SanitizeErrorMessage`, `pii: true` field redaction, `SafeReportCsvWriter` formula neutralization (`TC-028`, `TC-033`, `TC-036`). |

---

## 2. Scanner Coverage (Honest Execution Log)

| Tool / Gate | Status | Scope & Result |
|---|---|---|
| **GitHub CodeQL (`security-extended`)** | **Run (GitHub Actions)** | `.github/workflows/codeql.yml` across all C# projects (`Etl.Core`, `Etl.Infrastructure`, `Etl.Worker`, `Etl.Tests`). Caught `SEC-006` (`cs/insecure-sql-connection`) during M1 PR #20; remediated and verified at **0 open alerts** across M1–M5. |
| **.NET 8 NuGet Vulnerability Audit (`NU1901`..`NU1904`)** | **Run (GitHub Actions)** | Enforced as build errors via `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`. Caught `YamlDotNet 16.3.0` (`GHSA-r5w3-c3gf-w53h`) during M2 PR #21; upgraded to patched `YamlDotNet 18.1.2` (`0` vulnerable packages). `Npgsql 8.0.9` verified clean (`> 8.0.3` CVE-2024-32655 fix). |
| **`Quality-app-skill` Secret Guard (`quality.py validate`)** | **Run (Local + CI)** | Verified zero high-confidence credential/token patterns across `quality/*.json` and reports (`0` violations). |
| **Manual CWE / OWASP Top 10 Audit** | **Run** | Audited SQLi (`CWE-89`), hardcoded credentials (`CWE-798`), sensitive log/DLQ exposure (`CWE-532`), cleartext transmission (`CWE-319`), access/environment boundaries (`CWE-284`), and CSV formula/JSON injection (`CWE-1236`); all findings (`SEC-001`..`SEC-006`) fixed with regression tests. |
| **Semgrep OSS / Trivy / gitleaks CLI** | **Skipped (Not Installed Locally)** | Local macOS runner lacks `semgrep`, `trivy`, and `gitleaks` binaries; `.gitleaks.toml` is maintained in-repo and secret hygiene is enforced by `StrictIdentifierValidator`, `quality.py`, and manual review. |
| **OWASP ZAP Baseline (DAST)** | **N/A** | Repository is a headless `.NET 8` CLI / batch ETL worker with no listening HTTP web application or browser UI. |

---

## 3. Finding Disposition Summary

All 6 tracked findings (`SEC-001`..`SEC-006`) in [`quality/security-findings.json`](security-findings.json) are **`fixed`** and backed by automated `[REQ-###][TC-###]` regression tests (`TC-017`, `TC-031`, `TC-033`, `TC-034`, `TC-036`, `TC-042`).

> **Honest Limitation**: Passing CodeQL `security-extended`, NuGet vulnerability auditing, and manual OWASP review substantially reduces risk, but cannot mathematically guarantee the absence of all defects in downstream org-specific Salesforce Flows, Triggers, or operator-authored configurations.
