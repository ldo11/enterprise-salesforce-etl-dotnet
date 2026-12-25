# Requirement Lifecycle, NFR Taxonomy & Change-Impact Analysis

## 1. Status Lifecycle & Allowed Transitions

| Status | Meaning | Typical Transition From | Required Evidence Before Entering |
|---|---|---|---|
| `draft` | Newly captured or reverse-engineered, awaiting review | *(new)* | Atomic statement, owner, source, ≥1 GWT criterion |
| `approved` | Agreed by product/tech owner, ready for design & test | `draft` | Measurable GWT criteria, priority confirmed, negative cases noted |
| `implemented` | Code merged covering the behavior | `approved` | Implementation PR/commit exists; review findings triaged |
| `verified` | All mapped active non-quarantined `TC-###` pass | `implemented` | Latest test run shows rollup `pass` in traceability matrix |
| `deprecated` | Retired or replaced; kept for history | `draft`, `approved`, `implemented`, `verified` | `superseded_by` (if replaced) + `change_log` note |

Disallowed shortcut: moving directly from `draft` to `verified` without test execution evidence.

## 2. MoSCoW Prioritization Criteria

| Priority | Criterion | Default Gate Expectation |
|---|---|---|
| `Must` | Product cannot ship safely or legally without it; core user journey, auth, data integrity | 100% test design coverage and 100% verified before release |
| `Should` | High-value capability with a temporary manual workaround if delayed | Included in release scope; target ≥90% coverage |
| `Could` | Desirable polish or convenience improvement | Included only when capacity allows |
| `Wont` | Explicitly deferred out of current release | Kept visible to prevent scope creep; usually `draft` or `deprecated` |

## 3. NFR Measurement Guide

Always convert vague quality goals into numeric or binary testable statements:

| `nfr_category` | Weak Statement (Reject) | Measurable Statement (Accept) |
|---|---|---|
| `performance` | "API is fast" | "p95 latency of `GET /items` ≤ 300 ms at 50 concurrent users" |
| `security` | "App is secure" | "Unauthenticated requests to `/api/*` (except `/api/health`) return HTTP 401" |
| `reliability` | "System handles failures" | "Webhook consumer retries up to 3 times with exponential backoff and dead-letters after 3rd failure" |
| `usability` | "Errors are clear" | "Invalid form fields highlight inline with specific corrective text; focus moves to first error" |
| `accessibility` | "Accessible UI" | "All interactive controls are keyboard-reachable with visible focus and WCAG 2.1 AA contrast (≥4.5:1)" |
| `maintainability` | "Clean CLI" | "`--help` exits 0 on every subcommand and invalid inputs return documented exit codes 1–3" |
| `compatibility` | "Works everywhere" | "Renders without horizontal overflow at 375 px mobile and 1440 px desktop viewports" |
| `compliance` | "Privacy compliant" | "Audit logs redact passwords, tokens, and session cookies before persistence" |

### v1.1 Security, Performance & Reliability NFR Templates

- **Security scan gate**: `"Zero new (open) Critical/High findings across Semgrep, gitleaks, SCA, and manual CWE/OWASP audit; every fixed Critical/High finding links a passing [REQ-###][TC-###] regression test."`
- **Performance budget**: `"Under a capped 5-VU / 10s CI smoke (or 25-VU staging load), GET /api/tasks meets p95 <= 300 ms, error rate <= 1.0%, and regresses <= 25% vs baseline."`
- **Test stability**: `"PR suite keeps flaky rate <= 5% and quarantined test count within quality-gates.json budget with 14-day max quarantine expiry."`

## 4. Versioning & Change-Impact Analysis Procedure

When a requirement changes materially:

1. Increment `version` by `1` (monotonic integer).
2. Append `{ "version": <new>, "date": "YYYY-MM-DD", "summary": "<what changed and why>" }` to `change_log`.
3. Walk `depends_on` in reverse: every requirement listing this `REQ-###` in `depends_on` is a **potentially impacted requirement**.
4. Inspect `quality/test-cases.json`: every `TC-###` referencing this `REQ-###` whose `req_versions[REQ-###]` is missing or `< REQ.version` is flagged **stale**.
5. Re-review stale test cases, update steps/assertions (and automated tests), then update `req_versions[REQ-###]` to the new `REQ.version`.
6. Check `quality/design-review-report.md` if the change touches UI, DB schema, auth/security, or external integrations.

### Impact Summary Format

```markdown
## Change Impact: REQ-002 (v1 → v2)
- Change: Raised max upload size from 5 MB to 10 MB
- Downstream REQs (`depends_on`): REQ-007 (storage quota alert)
- Stale TCs: TC-004 (BVA boundary 5 MB / 5 MB+1), TC-005 (error message assertion)
- Required actions: Update TC-004/TC-005 + Playwright spec; re-run `quality.py validate` and `matrix`
```
