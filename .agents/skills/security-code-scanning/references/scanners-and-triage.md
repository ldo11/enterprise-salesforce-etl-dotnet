# Automated Scanners, Commands & False-Positive Triage

## 1. Scanner Matrix & Commands

| Tool | Purpose | Safe Local / CI Command | Output Format |
|---|---|---|---|
| **Semgrep OSS** | Fast polyglot SAST rules | `semgrep scan --config p/owasp-top-ten --config p/secrets --sarif -o quality/results/semgrep.sarif .` | SARIF 2.1.0 |
| **CodeQL** | Deep dataflow taint SAST | Separate `.github/workflows/codeql.yml` (Decision `2B`) | GitHub Code Scanning / SARIF |
| **Dependabot** | Automated dependency PRs | `.github/dependabot.yml` (copy from `templates/dependabot.yml`) | PRs / alerts |
| **npm audit** | JS/TS SCA | `npm audit --audit-level=high` | JSON / exit code |
| **pip-audit** | Python SCA | `pip-audit -r requirements.txt` | JSON / exit code |
| **dotnet SCA** | .NET NuGet vulnerabilities | `dotnet list package --vulnerable --include-transitive` | Text / JSON |
| **gitleaks** | Secret detection (git & dir) | `gitleaks detect --config .gitleaks.toml --report-format sarif --report-path quality/results/gitleaks.sarif --redact` | Redacted SARIF |
| **Trivy** | Container, fs, IaC scan | `trivy fs --severity HIGH,CRITICAL --format sarif -o quality/results/trivy.sarif .` | SARIF 2.1.0 |
| **OWASP ZAP Baseline** | Passive DAST (local/staging ONLY) | `docker run --rm --network host ghcr.io/zaproxy/zaproxy:stable zap-baseline.py -t http://127.0.0.1:3000 -r zap-report.html` | HTML / JSON |

> **Always pass `--redact` to `gitleaks`.** `tools/quality.py` also strips message text from secret-scanner SARIF findings during ingestion and rejects secret patterns in `security-findings.json`.

## 2. DAST Safety Guardrails

- Run `zap-baseline.py` (passive scan only) against `http://127.0.0.1:<port>` or an **explicitly authorized** staging URL.
- **Never** run active exploit scans (`zap-full-scan.py`), brute force, or credential stuffing against production or third-party targets.

## 3. SARIF Ingestion & Deduplication

Drop `*.sarif` files into `quality/results/`. `tools/quality.py` ingests SARIF 2.1.0 automatically and deduplicates against `quality/security-findings.json` by `(source_tool, rule_id, file, line)`:
- Unmatched SARIF findings enter as `status: "open"` ("new") and are enforced by `max_new_critical_security` / `max_new_high_security`.
- Matching entries already recorded in `quality/security-findings.json` retain their triaged status (`baseline`, `false_positive`, `accepted_risk`, or `fixed`).

## 4. Triage Lifecycle

| Status | When to Use | Required Fields | Gate Impact |
|---|---|---|---|
| `open` | New, unfixed, unaccepted vulnerability | All core fields | Blocks if `critical`/`high` (default `0`) |
| `baseline` | Pre-existing debt scheduled for later sprint | `triage_reason`, recommended `review_by` | Excluded from *new* count; tracked visibly |
| `false_positive` | Verified non-vulnerable (e.g., parameterized upstream) | `triage_reason` explaining proof | Excluded from gate |
| `accepted_risk` | Real low/contextual risk explicitly signed off by owner | `triage_reason`, `review_by` (max 90d) | Excluded from gate until reviewed |
| `fixed` | Remediated in code | `regression_tc_id` (recommended; required if gate enabled) | Verified closed |
