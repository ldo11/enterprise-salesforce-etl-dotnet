# Security Code Scanning Report — <Project Name>

- **Date**: `YYYY-MM-DD`
- **Target Scope**: `<repo / branch / commit SHA>` (authorized targets only)
- **Tools Run**: `semgrep` | `codeql` | `dependabot` | `npm-audit` | `pip-audit` | `dotnet-audit` | `gitleaks` | `trivy` | `zap` | `stride` | `manual`
- **Tools Unavailable / Skipped**: <list with reason — never claim unrun scans passed>

> **Honest Limitation**: Security scanning and manual review reduce risk; they cannot guarantee finding every vulnerability.

## Summary

| Severity | Open (New) | Baseline | Fixed | False Positive | Accepted Risk |
|---|---:|---:|---:|---:|---:|
| Critical | 0 | 0 | 0 | 0 | 0 |
| High | 0 | 0 | 0 | 0 | 0 |
| Medium | 0 | 0 | 0 | 0 | 0 |
| Low | 0 | 0 | 0 | 0 | 0 |
| Info | 0 | 0 | 0 | 0 | 0 |

## Findings

### [SEC-001] <Short Finding Title>
- **Severity**: `critical` | `high` | `medium` | `low` | `info`
- **Status**: `open` | `baseline` | `false_positive` | `accepted_risk` | `fixed`
- **Source Tool / Rule**: `<tool>` / `<rule_id>`
- **CWE / OWASP**: `CWE-###` / `<OWASP category>`
- **Evidence**: `<relative/path:line>` — `<redacted evidence; NEVER quote raw secrets>`
- **Exploitability**: `high` | `medium` | `low`
- **Remediation**: <Minimal actionable code/config fix>
- **Triage Reason** *(required for baseline/false_positive/accepted_risk)*:
- **Regression Test**: `[REQ-###][TC-###]`
