---
name: quality-app
description: End-to-end QA orchestrator coordinating 9 capabilities across 6 gated phases — requirements, ISTQB test design, read-only design review, security code scanning (STRIDE/SAST/SCA/secrets/Trivy/ZAP baseline), test automation, performance/load testing (k6/JMeter), flaky test detection & resolution, standalone HTML traceability matrix, and CI/CD quality gates. Use when the user asks to "apply Quality-app-skill to this repo", run a full quality pass, audit security/performance/flakiness, or set up requirements-to-CI traceability. Do NOT skip validation gates, exploit production, or quote discovered secrets.
---

# quality-app (Orchestrator — v1.1)

Route a target repository through all **9 capability skills** across 6 gated phases. Every canonical artifact lives under `<repo>/quality/` and CI workflows live under `<repo>/.github/workflows/` or `azure-pipelines.yml`.

## Tool Resolution

Locate `quality.py` in this order:
1. Bundled install: `<skills_dir>/quality-app/scripts/quality.py` (`.agents/skills`, `.claude/skills`, or `--dest`).
2. Source checkout fallback: `tools/quality.py`.

## Routing Decision Table

| User Request / Repo State | Route | Skip? |
|---|---|---|
| "apply Quality-app-skill to this repo" | Phases 1 → 2 → 3 → 4 → 5 → 6 (all 9 capability skills as applicable) | No |
| "run security scan / find holes" | `security-code-scanning` → `traceability-matrix` → `security.yml`/`codeql.yml` | Other phases if unchanged |
| "run perf/load test / find bottlenecks" | `performance-load-testing` → `traceability-matrix` → `performance.yml` | Other phases if unchanged |
| "detect/fix flaky tests" | `flaky-test-management` (`quality.py flaky`) → `traceability-matrix` → `flaky-detection.yml` | Other phases if unchanged |
| "design review only" | `software-design-review` (read-only) and stop | Phases 1, 2, 4, 5, 6 |
| Real secret or unapproved prod target | **HALT** immediately; never quote secret, never exploit/load-test prod | Hard stop |

## Workflow

6-phase flow coordinating all 9 capability skills:

1. **Phase 1 — Requirement Management** (`requirement-management`):
   - Maintain `quality/requirements.json` (immutable `REQ-###`, MoSCoW, GWT, security/perf/stability NFRs, `version`, `inferred: true` when reverse-engineered).
   - **Gate 1**: schema passes; every `Must` REQ has testable positive + negative GWT.
2. **Phase 2 — ISTQB-Aligned Test Design** (`istqb-test-design`):
   - Map risk-prioritized `TC-###` cases in `quality/test-cases.json` using the 8 techniques + `req_versions`.
   - **Gate 2**: `python3 <quality.py> validate quality` passes with zero orphan active REQs.
3. **Phase 3 — Design Review & Security Scanning**:
   - **3a** (`software-design-review`): read-only UI/UX, DB, security, integration checklists → `quality/design-review-report.md`.
   - **3b** (`security-code-scanning`): STRIDE, Semgrep/CodeQL/SCA/gitleaks/Trivy/ZAP baseline (local/staging only), manual CWE/OWASP audit → `quality/security-findings.json` + `quality/security-report.md`.
   - **Gate 3**: zero unredacted secrets (enforced by `quality.py` secret guard); zero new (`open`) Critical/High security findings by default (Medium advisory).
4. **Phase 4 — Automation, Performance & Flaky Management**:
   - **4a** (`automation-test-implementation`): detect stack, implement/tag `[REQ-###][TC-###]` tests (Playwright TS / Pytest / JUnit 5) emitting JUnit XML.
   - **4b** (`performance-load-testing`): capped k6/JMeter smoke/load tests (authorized targets only, `abortOnFail`) → `quality/perf-results.json` (or `results/*k6*.json` / `*.jtl`).
   - **4c** (`flaky-test-management`): run `python3 <quality.py> flaky` on repeated JUnit history, diagnose root cause (never mislabel product bugs as flaky), time-box quarantine.
   - **Gate 4**: valid JUnit/SARIF/k6/JTL outputs; hard VU/duration caps; quarantine within budget.
5. **Phase 5 — Unified Traceability Matrix HTML** (`traceability-matrix`):
   - Run `python3 <quality.py> matrix quality --out quality/traceability-matrix.html`.
   - **Gate 5**: deterministic zero-CDN single-file HTML displaying REQ ↔ TC ↔ result + Security + Performance + Flaky panels.
6. **Phase 6 — CI/CD Execution & Quality Gates** (`ci-cd-test-execution`):
   - Configure `quality.yml` (or Azure), `security.yml`, separate `codeql.yml`, `performance.yml`, and `flaky-detection.yml` as applicable; upload artifacts with `always()`; enforce `python3 <quality.py> gates quality`.
   - **Gate 6**: all YAML parses cleanly; minimal permissions; OIDC hygiene; `gates` enforced.

## Inputs

- Target repository path, scope (full flow vs targeted capability), authorized staging URLs (only if explicitly approved for ZAP baseline or load testing).

## Outputs

- `quality/{requirements,test-cases,quality-gates,security-findings,perf-results,flaky-report}.json`
- `quality/{design-review-report,security-report,perf-test-plan,flaky-report}.md`
- `quality/traceability-matrix.html`
- Tagged automated tests, k6/JMeter scripts, CI workflows.

## Quality Gates

- `python3 <quality.py> validate quality` exits `0` (includes secret-pattern guard).
- `python3 <quality.py> gates quality` exits `0` (blocks coverage/pass-rate breaches, new Critical/High security findings, perf threshold breaches, and quarantine/flaky budgets when configured).

## Worked Example vs Counter-Example

### Good End-to-End Run
- Runs all 6 phases cleanly; reports unavailable local scanners honestly; runs k6 smoke against local ephemeral server (`127.0.0.1`); runs `quality.py flaky` on 4-run JUnit history; patches a high XSS finding + links regression test `TC-008`; uploads zero-CDN HTML matrix and passes all gates.

### Bad Run (Counter-Example)
- Points ZAP active scan or 5,000-VU k6 test at a production URL.
- Pastes a raw discovered token into `security-findings.json`.
- Calls a test suite "not flaky" after 1 green run.
- Claims "100% vulnerability-free" after running only one scanner.

## Anti-Patterns

- Never fabricate scan, benchmark, or test results.
- Never mask flakiness with retries or mislabel real product bugs as flaky tests.
- Never quote secret values anywhere in JSON, markdown, HTML, or commits.
- Never skip `validate` or `gates` when signing off on a release.

## Definition of Done

- [ ] Applicable phases 1–6 completed with exact counts reported.
- [ ] `quality.py validate` and `quality.py matrix` exit `0` with zero CDN URLs and zero leaked secrets.
- [ ] Security tools skipped/unavailable, perf parity caveats, and flaky history window stated honestly.
- [ ] All CI templates parse cleanly and upload diagnostic artifacts on `always()`.
