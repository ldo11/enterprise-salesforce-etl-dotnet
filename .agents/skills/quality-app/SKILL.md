---
name: quality-app
description: End-to-end QA orchestrator that coordinates requirement management, ISTQB-aligned test design, read-only software design review, test automation, HTML traceability matrix generation, and CI/CD quality gates. Use when the user asks to "apply Quality-app-skill to this repo", run a full quality pass, audit a product end-to-end, or set up requirements-to-CI traceability. Do NOT use when the user asks for a single trivial typo fix or pure brainstorm unrelated to software quality.
---

# quality-app (Orchestrator)

Route a target repository through all six QA capabilities in order, enforcing explicit gates between phases. Every artifact lives under `<repo>/quality/` (canonical JSON + generated HTML) and `<repo>/.github/workflows/` or `azure-pipelines.yml`.

## Tool Resolution

Before running CLI commands, locate `quality.py` in this order:
1. Bundled install: `<skills_dir>/quality-app/scripts/quality.py` (where `<skills_dir>` is `.agents/skills`, `.claude/skills`, or the `--dest` directory used during install).
2. Source checkout fallback: `tools/quality.py`.

## Inputs

- Target repository path (default: current workspace root).
- Requested scope: full flow (steps 1–6) or a specific subset (e.g., review only, matrix only).
- Product context: README, docs/PRDs, existing tests, database schemas, API routes, CI config.
- Explicit permission flag for code edits (`implement` vs `review-only` — Step 3 is **read-only** unless the user explicitly asks to apply fixes).

## Routing Decision Table

| User Request / Repo State | Route | Skip? |
|---|---|---|
| "apply Quality-app-skill to this repo" | Run Steps 1 → 2 → 3 → 4 → 5 → 6 sequentially | No |
| Existing `quality/requirements.json` is valid | Validate first; update changed REQs only, then proceed to Step 2 | Never skip validation |
| No specs/PRD exist (code-only repo) | Reverse-engineer REQs with `"inferred": true`; never invent undocumented product claims | No |
| User asks for "design review only" | Run Step 3 (`software-design-review`) read-only and stop | Steps 1, 2, 4, 5, 6 |
| User asks to "add CI gates" with tests already tagged | Verify tags, run Steps 5 → 6 | Steps 1–3 if already current |
| Secret or real PII discovered in repo | **HALT** changes touching that file; report repo + file path only (never quote the secret) | Block commit/push |

## Workflow

1. **Discover & classify the repo**: inspect language/framework, package manifests, existing tests, CI files, database/API layers, and whether `quality/` already exists. State findings before authoring artifacts.
2. **Step 1 — Requirement Management** (`requirement-management`):
   - Create or update `quality/requirements.json` with immutable `REQ-###` IDs, MoSCoW priority, lifecycle status, measurable Given/When/Then acceptance criteria, NFRs, owner/source, and `version`.
   - **Gate 1**: schema validation passes; every active REQ has ≥1 testable GWT criterion; reverse-engineered items carry `"inferred": true`.
3. **Step 2 — ISTQB-Aligned Test Design** (`istqb-test-design`):
   - Map risk-prioritized test cases (`TC-###`) to `REQ-###` in `quality/test-cases.json`, selecting the right technique per risk/rule (EP, BVA, decision table, state transition, use-case, pairwise, error guessing, exploratory charter).
   - **Gate 2**: `python3 <quality.py> validate quality` passes with zero orphan active REQs and zero unknown `REQ-###` links (use `--allow-orphans` only during mid-session drafting, never at final gate).
4. **Step 3 — Software Design Review** (`software-design-review`):
   - Run the four checklists (`ui-ux`, `database`, `security`, `integration`) as applicable to the stack. Emit `quality/design-review-report.md` with severity + `file:line` evidence + concrete fix recommendation.
   - **Gate 3**: zero unacknowledged Critical/High findings; **read-only** unless the user explicitly requested implementation of fixes.
5. **Step 4 — Automation Test Implementation** (`automation-test-implementation`):
   - Detect stack first, select adapter (Playwright TS default for web E2E/API, Pytest, or JUnit 5), and write/tag tests with `[REQ-###][TC-###]` so JUnit XML maps automatically back to specs.
   - **Gate 4**: automated tests execute and emit JUnit XML (and optional JSON) into `quality/results/`; quarantined flaky tests have `quarantine_reason`.
6. **Step 5 — Traceability Matrix HTML** (`traceability-matrix`):
   - Run `python3 <quality.py> matrix quality --out quality/traceability-matrix.html`.
   - **Gate 5**: standalone single-file HTML generated with zero external CDN URLs, deterministic output, accurate pass/fail/blocked/not-run counts, coverage %, orphan counts, and stale-test flags.
7. **Step 6 — CI/CD Test Execution & Gates** (`ci-cd-test-execution`):
   - Add or update GitHub Actions or Azure Pipelines YAML executing tests, generating the matrix on `if: always()`, uploading artifacts, and enforcing `python3 <quality.py> gates quality`.
   - **Gate 6**: YAML parses cleanly; CI template references `traceability-matrix.html` and `quality.py gates`; no static secrets where OIDC applies.

## Outputs

- `quality/requirements.json`
- `quality/test-cases.json`
- `quality/quality-gates.json`
- `quality/design-review-report.md`
- `quality/results/*.xml` (and optional `*.json`)
- `quality/traceability-matrix.html`
- Automated test files tagged `[REQ-###][TC-###]`
- CI workflow file (`.github/workflows/quality.yml` or `azure-pipelines.yml`)

## Quality Gates

| Gate | Command / Check | Blocks |
|---|---|---|
| Schema & integrity | `python3 <quality.py> validate quality` exits `0` | Steps 4–6 final sign-off |
| Security & secrets | No credentials, tokens, PII, or local absolute paths in `quality/` or diffs | Any commit/push |
| Traceability | `python3 <quality.py> matrix quality` exits `0` and has zero `http://`/`https://` CDN links | Step 6 |
| Threshold policy | `python3 <quality.py> gates quality` exits `0` (or explicit failure triage report if repo has known failing tests) | Release / merge |

## Worked Example vs Counter-Example

### Good (Orchestrated, Evidence-Backed Run)
1. Detects FastAPI + React + PostgreSQL repo; notes no existing `quality/` dir.
2. Creates 8 functional + 3 NFR requirements in `quality/requirements.json` (marking inferred ones `"inferred": true`).
3. Designs 19 `TC-###` cases covering BVA, decision table, state transition, and error guessing; verifies `validate` exits `0`.
4. Outputs read-only `quality/design-review-report.md` citing `api/orders.py:84` (missing ownership check → Critical BOLA).
5. Adds Pytest API tests using `@pytest.mark.trace("REQ-004", "TC-009")` emitting JUnit XML, generates `quality/traceability-matrix.html`, and adds `.github/workflows/quality.yml` running `gates` with `if: always()` artifact upload.

### Bad (Counter-Example)
- Invents marketing claims as requirements ("99.999% uptime SLA") when the codebase has no SLA or retry logic.
- Jumps straight to writing E2E tests without `REQ-###`/`TC-###` IDs or `validate` check.
- Silently edits production database code during a read-only design review.
- Generates an HTML matrix referencing a CDN stylesheet and omits `if: always()` in CI, hiding failure reports.

## Anti-Patterns

- Never skip `validate` before claiming traceability is complete.
- Never fabricate test execution results; unrun tests must remain `not-run` or `manual`.
- Never claim ISTQB certification or copy syllabus prose.
- Never put credentials, production URLs with tokens, or customer records into fixtures or reports.
- Never silently rewrite requirements to match buggy code; flag the discrepancy as a review finding or failing test.

## Definition of Done

- [ ] All requested steps (1–6 for full flow) completed in order.
- [ ] `quality/requirements.json`, `quality/test-cases.json`, and `quality/quality-gates.json` pass schema + semantic validation.
- [ ] Design review findings include severity, `file:line` evidence, and actionable recommendations.
- [ ] Automated tests carry `[REQ-###][TC-###]` tags matching `quality/test-cases.json`.
- [ ] `quality/traceability-matrix.html` regenerated from actual test results with zero CDN dependencies.
- [ ] CI workflow parses as valid YAML, uploads the matrix artifact on `always()`, and runs `quality.py gates`.
- [ ] Final summary reports exact counts (REQs, TCs, pass/fail/blocked/not-run, orphans, stale, review findings by severity) and any unresolved blockers.
