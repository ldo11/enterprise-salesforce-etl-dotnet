---
name: flaky-test-management
description: Detect, diagnose, reproduce, fix, and quarantine flaky tests using repeated JUnit XML run history, flip-rate ranking, failure clustering, an 8-category root-cause taxonomy (distinguishing intermittent product bugs from test flakiness), deterministic resolution patterns, and time-boxed quarantine policies with CI gates. Use when investigating intermittent CI failures, analyzing flaky test history, fixing race/timing/state-pollution tests, or setting up nightly flaky-detection workflows. Do NOT mask flakiness with retries, delete failing tests silently, or mislabel intermittent product bugs as flaky.
---

# flaky-test-management

Turn unreliable CI suites back into trustworthy release gates. Use `python3 <quality.py> flaky <history_dir>` (zero external deps) to ingest repeated JUnit XML runs, compute per-test flip rates and normalized failure clusters, and rank flaky tests automatically.

> **Honest Limitation**: Flaky detection requires **repeated run history** across unchanged code. A single green run proves nothing.

Deep references & CI template:
- [references/root-cause-and-reproduction.md](references/root-cause-and-reproduction.md) — 8-category taxonomy (incl. intermittent product bugs) + systematic reproduction playbook.
- [references/resolution-patterns.md](references/resolution-patterns.md) — concrete fixes with good vs bad code examples for Playwright, Pytest, and JUnit.
- [references/quarantine-and-ci.md](references/quarantine-and-ci.md) — time-boxed quarantine SLA, budget gate, exit criteria, and GitHub Actions nightly repeat-run setup.
- CI template: `skills/ci-cd-test-execution/templates/flaky-detection.yml`.

## Verdict Decision Table

| Observed Pattern Across ≥3 Runs | Verdict | Action |
|---|---|---|
| Both `pass` and `fail` on unchanged code | `flaky` | Reproduce → classify root cause → fix or time-box quarantine (never ignore) |
| `fail` on 100% of runs (`flips = 0`) | `stable-fail` | Deterministic defect or broken test — fix immediately; do **not** quarantine as flaky |
| `pass` on 100% of runs (`flips = 0`) | `stable-pass` | Healthy (if only 1 run exists, note insufficient history) |
| Only `skipped` / `blocked` | `inconclusive` | Resolve dependency blocker before classifying |

## Inputs

- Directory containing repeated JUnit XML files (e.g., downloaded GitHub Actions run artifacts or `quality/flaky-history/`).
- Optional `quality/` directory to enrich output with `[REQ-###][TC-###]` mappings.
- Failure logs/traces/screenshots for top-ranked flaky tests.

## Workflow

1. **Collect repeated runs** on the same commit (≥3–5 runs minimum; nightly runs recommended).
2. **Run detection & ranking**:
   ```bash
   python3 <quality.py> flaky quality/flaky-history --quality-dir quality --out quality/flaky-report.json
   ```
3. **Reproduce deterministically** using [references/root-cause-and-reproduction.md](references/root-cause-and-reproduction.md) (repeat N×, run isolated, shuffle order, parallel stress, fixed seed/clock).
4. **Classify root cause** across the 8 categories — explicitly verify whether the failure is an **intermittent product bug** (race condition, deadlock, transient 500) before labeling the test flaky.
5. **Apply minimal fix** from [references/resolution-patterns.md](references/resolution-patterns.md) (web-first waits, deterministic clock/seed, isolated fixtures, boundary stubs, resource caps).
6. **Quarantine only if time-boxed**: set `automation_status: "quarantined"` + `quarantine_reason` (root cause + owner + issue + 14-day `review-by`) in `quality/test-cases.json`, keep PR gate enforcing `max_quarantined_tests`, and exit only after 10 consecutive green runs.
7. **Regenerate matrix**: `quality.py matrix` auto-displays `quality/flaky-history/` inside the **Flaky Test Detection** panel linked to `[REQ-###][TC-###]`.

## Outputs

- `quality/flaky-report.json` matching `schemas/flaky-report.schema.json`.
- Updated `quality/flaky-report.md` from `templates/flaky-report.md`.
- Root-cause fix PR (or time-boxed quarantine entry with issue + owner + expiry).

## Quality Gates

- Retries are **diagnostic only** (capture traces on retry); never turn failing gates green via blind retries.
- Flaky rate and quarantine count stay within `quality-gates.json` (`max_flaky_tests`, `max_flaky_rate_pct`, `max_quarantined_tests`).
- Zero silently deleted or reasonless skipped tests.

## Worked Example vs Counter-Example

### Good Triage & Fix
- `flaky` CLI ranks `[REQ-002][TC-002] flaky_checkout_toast` #1: `runs=4 (2P/2F), flips=3 (100.0%)`, cluster `Timeout waiting for toast after <N>ms`.
- Reproduces under parallel load (`--workers=4`). Root cause: fixed `waitForTimeout(500)` before asserting toast.
- Fix: replace fixed sleep with auto-waiting `await expect(page.getByRole('status')).toContainText('Saved')`. Re-run 10× cleanly in isolation and parallel.

### Bad Handling (Counter-Example)
- Raises `retries: 5` in `playwright.config.ts` so the flaky test eventually passes green.
- Marks a real checkout double-charge race condition as `test.skip()` with no issue or owner.
- Calls a test "not flaky" after running it **once**.

## Anti-Patterns

- Using CI retries to hide real product bugs or test races from quality gates.
- Labeling intermittent backend 500s or race conditions as "just flaky tests" instead of product defects.
- Deleting flaky tests or leaving them skipped indefinitely with no expiry.
- Claiming stability from a single green execution.

## Definition of Done

- [ ] `quality.py flaky` run across ≥3 repeated JUnit XML runs with ranked output.
- [ ] Every top flaky test assigned a root-cause category (product bug vs test harness explicitly verified).
- [ ] Fix verified with repeated isolated + parallel runs, OR quarantined with owner, issue, and 14-day review date.
- [ ] Matrix regenerated and CI gate checks `max_quarantined_tests` / `max_flaky_tests`.
