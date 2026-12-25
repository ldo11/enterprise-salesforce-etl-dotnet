# Time-Boxed Quarantine Policy & CI Integration

## 1. Quarantine Entry Rules

Quarantine is a **temporary containment valve**, not a graveyard:
1. Update `quality/test-cases.json`:
   - `"automation_status": "quarantined"`
   - `"quarantine_reason": "<root-cause category> | owner: <handle> | issue: #<id> | review-by: YYYY-MM-DD"` *(max 14 days out)*.
2. Tag the test in code so PR gates run it separately (non-blocking) while nightly still executes it:
   - Playwright: `@quarantine` tag excluded in PR (`--grep-invert @quarantine`).
   - Pytest: `@pytest.mark.quarantine("...")` excluded in PR (`-m "not quarantine"`).
   - JUnit 5: `@Tag("quarantine")` excluded in PR (`-DexcludedGroups=quarantine`).
3. Enforce a hard ceiling via `quality/quality-gates.json`: `"max_quarantined_tests": 2`.

## 2. Exit Criteria (Un-Quarantine)

A test exits quarantine only when **one** holds:
- **Fixed**: passes **10 consecutive runs** in CI (isolated + parallel), root-cause PR merged, marker removed, `automation_status` restored to `"automated"`.
- **Product bug fixed**: underlying race/defect fixed with regression assertion verified.
- **Obsolete**: requirement deprecated and owner approves deprecating the TC.

If `review-by` expires without resolution, escalate during sprint triage — never extend silently.

## 3. CI Integration (Nightly + PR)

- **Nightly / Manual** (`templates/flaky-detection.yml`): executes the suite `N` repeated times (default `3`), saves each run's JUnit XML as `run-01.xml`, `run-02.xml`, ..., runs `quality.py flaky`, and uploads `flaky-report.json` + `traceability-matrix.html` with `if: always()`.
- **Pull Request**: enforces `max_quarantined_tests` (and optional `max_flaky_tests` / `max_flaky_rate_pct` when history is present).
- **Traceability**: `quality.py matrix` reads `quality/flaky-history/*.xml` automatically and renders the **Flaky Test Detection** panel mapped to `[REQ-###][TC-###]`.
