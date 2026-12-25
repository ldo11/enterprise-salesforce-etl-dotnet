---
name: security-code-scanning
description: Find and triage security vulnerabilities in code, dependencies, secrets, containers/IaC, and local/staging web apps using STRIDE threat modeling, Semgrep OSS, CodeQL, SCA (Dependabot, npm audit, pip-audit, dotnet vulnerable packages), gitleaks, Trivy, OWASP ZAP baseline (passive), and manual CWE/OWASP auditing. Use when running security scans, auditing auth/injection/XSS/SSRF/CSRF/BOLA/crypto/PII flaws, triaging SARIF findings, or adding security regression tests and CI gates. Do NOT scan unauthorized targets, exploit production, brute-force credentials, or quote discovered secrets.
---

# security-code-scanning

Systematically identify, classify, triage, and remediate security holes across code, dependencies, secrets, containers/IaC, and authorized local/staging endpoints. Record canonical redacted findings in `quality/security-findings.json` conforming to `schemas/security-findings.schema.json`.

> **Boundary vs `software-design-review`**: Use `software-design-review` for broad architectural review across UI/UX, DB, security, and integration. Use `security-code-scanning` for STRIDE threat modeling, automated scanner orchestration, SARIF ingestion/deduplication, CWE/OWASP vulnerability triage, and security regression tests.
>
> **Honest Limitation**: Automated scanning and manual auditing reduce risk significantly; they **cannot** guarantee finding every vulnerability.

Deep references & templates:
- [references/stride-threat-modeling.md](references/stride-threat-modeling.md) — lightweight STRIDE worksheet & trust-boundary mapping.
- [references/scanners-and-triage.md](references/scanners-and-triage.md) — Semgrep, CodeQL, SCA, gitleaks, Trivy, ZAP baseline (local/staging only), SARIF triage & baseline workflow.
- [references/manual-code-audit.md](references/manual-code-audit.md) — authn/authz/BOLA-IDOR, injection, XSS, CSRF, SSRF, file upload, rate limiting, headers/CORS, crypto, PII in logs with CWE + OWASP mappings.
- [templates/dependabot.yml](templates/dependabot.yml) · [templates/gitleaks.toml](templates/gitleaks.toml)
- CI templates: `security.yml` and separate `codeql.yml` under `skills/ci-cd-test-execution/templates/`.

## Safety Rules (Hard Boundaries)

- **Authorized targets only**: run DAST (OWASP ZAP baseline) exclusively against `localhost` or explicitly authorized staging targets.
- **Zero production exploitation**: never send exploit payloads, run active fuzzing, brute-force, or credential-stuffing attacks against live or third-party systems.
- **Never quote discovered secrets**: record **file path + line + rule/secret type** only; replace evidence snippets with `[REDACTED]`. `tools/quality.py validate` rejects high-confidence secret patterns inside `evidence`.

## Tool Selection Decision Table

| Surface / Stack | Automated Tool | Manual Audit Focus |
|---|---|---|
| Code patterns (polyglot) | Semgrep OSS (`p/owasp-top-ten`, `p/secrets`) | Business-logic authz, BOLA/IDOR, state-flow bypasses |
| Deep dataflow taint (GitHub) | CodeQL (`codeql.yml`) | Complex multi-file source → sink paths |
| Dependencies (JS / Py / .NET) | Dependabot + `npm audit` / `pip-audit` / `dotnet list package --vulnerable` | Reachability & upgrade compatibility |
| Secrets in git / working tree | `gitleaks` (`templates/gitleaks.toml`) | Rotate immediately if real; never print value |
| Containers / Dockerfiles / IaC | `Trivy` (`fs` / `config` / `image`) | Non-root user, pinned digests, minimal privileges |
| Running local/staging web app | OWASP ZAP **baseline** (passive only) | Security headers, cookies, CORS, error leaks |

## Inputs

- Target repository path (and authorized local/staging URL only if running ZAP baseline).
- Existing `quality/security-findings.json` (to preserve triaged `baseline` / `false_positive` entries).
- Optional scanner outputs under `quality/results/*.sarif`.

## Workflow

1. **Map trust boundaries & run STRIDE**: identify entry points, auth boundaries, sensitive data stores, and external calls using [references/stride-threat-modeling.md](references/stride-threat-modeling.md).
2. **Run available automated scanners** (skip unavailable tools **honestly** — never report unrun scans as passing): Semgrep, CodeQL template, SCA matching detected stack, gitleaks, Trivy, and ZAP baseline on local/staging only.
3. **Conduct manual vulnerability audit** across all applicable categories in [references/manual-code-audit.md](references/manual-code-audit.md).
4. **Normalize & triage into `quality/security-findings.json`**:
   - Every finding needs `id` (`SEC-###`), `severity`, `source_tool`, `cwe`, `owasp`, `file`, `line`, **redacted** `evidence`, `exploitability`, `remediation`, and `status`.
   - Use `status: "open"` for new unresolved findings; require `triage_reason` for `baseline`, `false_positive`, or `accepted_risk` (plus `review_by` for risk acceptance/baseline).
   - Link affected `req_ids` and add a `[REQ-###][TC-###]` regression test for every `fixed` Critical/High finding.
5. **Validate & enforce gates**: run `python3 <quality.py> validate quality` (triggers secret guard) and `python3 <quality.py> gates quality` (default blocks new `open` Critical/High; Medium is advisory).
6. **Write `quality/security-report.md`** from `templates/security-report.md` listing both tools **run** and tools **skipped/unavailable**.

## Outputs

- `quality/security-findings.json` passing `schemas/security-findings.schema.json` + secret guard.
- `quality/security-report.md` (redacted, honest tool coverage).
- Security regression tests tagged `[REQ-###][TC-###]`.
- Optional `.github/dependabot.yml`, `.gitleaks.toml`, `.github/workflows/security.yml`, `.github/workflows/codeql.yml`.

## Quality Gates

- Zero unredacted secrets in `quality/security-findings.json`, reports, or commits (`quality.py validate` exits `0`).
- Zero new (`status: "open"`) **Critical** or **High** findings (`max_new_critical_security: 0`, `max_new_high_security: 0`). Medium findings are advisory by default unless `max_open_medium_security` is set.
- Every `baseline`, `false_positive`, or `accepted_risk` finding carries a concrete `triage_reason`.

## Worked Example vs Counter-Example

### Good Finding
```json
{
  "id": "SEC-004",
  "title": "Unescaped user task title allows stored XSS",
  "severity": "high",
  "source_tool": "semgrep",
  "rule_id": "python.lang.security.audit.raw-html",
  "cwe": "CWE-79",
  "owasp": "A03:2021",
  "file": "app/views/tasks.py",
  "line": 61,
  "evidence": "Interpolates raw task.title directly into HTML f-string without html.escape().",
  "exploitability": "high",
  "remediation": "Wrap interpolated fields with html.escape(..., quote=True) and add regression test TC-008.",
  "status": "fixed",
  "req_ids": ["REQ-003"],
  "regression_tc_id": "TC-008"
}
```

### Bad Finding (Counter-Example)
```json
{
  "id": "SEC-4",
  "title": "Maybe a secret or XSS somewhere",
  "severity": "bad",
  "source_tool": "scanner",
  "cwe": "xss",
  "owasp": "web",
  "file": "repo",
  "evidence": "Found key <RAW_SECRET_PASTED_HERE>",
  "status": "false_positive"
}
```
Why it fails: invalid ID/severity/tool/CWE, unredacted secret pasted into evidence (critical safety failure), missing `triage_reason`, vague location, no exploitability/remediation/regression TC.

## Anti-Patterns

- Running ZAP active scans or brute-force scripts against production or third-party hosts.
- Marking every real finding `false_positive` just to turn CI green.
- Claiming "zero vulnerabilities exist" or "100% secure" after running only one scanner.
- Pasting raw API keys, passwords, or JWTs into findings, PRs, or chat summaries.

## Definition of Done

- [ ] STRIDE scope and trust boundaries documented.
- [ ] Available scanners run; unavailable scanners explicitly listed as skipped.
- [ ] Manual vulnerability audit completed for applicable categories.
- [ ] `quality/security-findings.json` passes `quality.py validate` (including secret guard).
- [ ] Zero new (`open`) Critical/High findings (or explicit failure triage report delivered).
- [ ] `fixed` Critical/High items linked to `[REQ-###][TC-###]` regression tests.
