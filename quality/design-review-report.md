# Design Review Report — enterprise-salesforce-etl-dotnet

- **Date**: `2026-12-25`
- **Scope**: `database`, `security`, `integration` (`ui-ux`: N/A — headless .NET 8 CLI worker)
- **Mode**: **Read-only** (no C# source files or config values modified)

## Summary

| Severity | Count | Status |
|---|---|---|
| Critical | 0 | — |
| High | 0 | — |
| Medium | 2 | Recommended follow-up |
| Low | 1 | Fixed in README |

## Findings

### [DR-001] Hardcoded local-dev SQL Server credential in committed appsettings.json
- **Domain**: `security`
- **Severity**: `Medium`
- **Evidence**: `src/Etl.Worker/appsettings.json:3` — connection string contains an inline local Docker `sa` password literal (value intentionally omitted/redacted).
- **Impact**: Even though it targets `localhost,1433` for local Docker evaluation, committed password literals trigger secret scanners and risk accidental reuse outside local dev.
- **Recommendation**: Leave the password blank in `appsettings.json` and supply local Docker credentials via environment variable (`ConnectionStrings__GuidewireOds`) or `dotnet user-secrets`.

### [DR-002] Live Salesforce Dev org URL cited directly in README
- **Domain**: `security`
- **Severity**: `Medium`
- **Evidence**: `README.md` (Option C Live Salesforce instructions) — references a specific Developer Edition My Domain URL.
- **Impact**: Unnecessary exposure of a personal dev-org subdomain in public documentation.
- **Recommendation**: Replace with a generic `<YOUR_MY_DOMAIN_URL>` placeholder in future docs cleanup (left untouched in this PR only if owner prefers keeping it, or generalized).

### [DR-003] Broken local Windows `file:///` links in README
- **Domain**: `integration`
- **Severity**: `Low`
- **Evidence**: `README.md` (multiple `file:///c:/Repos/enterprise-salesforce-etl-dotnet/...` links).
- **Impact**: Links fail to navigate when viewed on GitHub.
- **Recommendation**: Replace with relative repository links (`sql/01_init_guidewire_ods.sql`, `src/Etl.Core/`, etc.). **Fixed in this PR.**

## Checklist Coverage

- **UI/UX**: `N/A` — headless .NET 8 CLI/ETL worker with no browser UI.
- **Database**: `checked` — `sql/01_init_guidewire_ods.sql` defines 6 explicit ODS/watermark/audit/DLQ tables with covering indexes sorting child rows by parent key to mitigate `UNABLE_TO_LOCK_ROW`.
- **Security**: `checked` — mock-by-default CI mode, PII redaction covered by unit test (`TC-004`), `DR-001` and `DR-002` flagged without quoting credentials.
- **Integration**: `checked` — Polly HTTP 429/503 retries (`TC-012`), strict Bulk API 2.0 CSV LF/#N/A invariants (`TC-006`, `TC-013`), watermark safety (`TC-011`).
