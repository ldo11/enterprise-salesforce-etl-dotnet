# Flaky-Test Quarantine Policy

A flaky test gives contradictory results (pass and fail) on the exact same commit without code changes. Flaky tests erode trust in CI gates faster than missing tests — manage them visibly rather than ignoring or blindly retrying them.

## 1. Quarantine Trigger

Quarantine a test **immediately** when:
- It fails non-deterministically ≥ 2 times within 7 days on unchanged code, OR
- Its failure depends on an unresolved third-party sandbox outage or timing race outside the current PR.

## 2. How to Quarantine

1. Update `quality/test-cases.json`:
   - Set `"automation_status": "quarantined"`.
   - Set `"quarantine_reason": "<root-cause hypothesis> | owner: <handle> | review-by: YYYY-MM-DD | issue: #<id>"`.
2. Tag the test in code so CI runs it non-blocking (nightly / quarantine job) rather than deleting assertions:
   - Playwright: `test.fixme('[REQ-###][TC-###] ...', ...)` or `@quarantine` grep tag.
   - Pytest: `@pytest.mark.quarantine("...")` excluded from PR gate (`-m "not quarantine"`).
   - JUnit 5: `@Tag("quarantine")` excluded from PR gate (`-DexcludedGroups=quarantine`).
3. Enforce a strict ceiling via `quality-gates.json`: `"max_quarantined_tests": 2`.

## 3. Common Root Causes & Fixes

| Symptom | Likely Root Cause | Fix |
|---|---|---|
| Passes locally, fails in CI | Shared timing assumption / slower CPU | Replace fixed waits with condition assertions; await API responses |
| Fails only in parallel runs | Shared DB row, port, temp file, or static state | Isolate data per test with unique IDs / transactional rollback |
| Intermittent `401` / date error | Clock skew or token expiry near midnight/boundary | Freeze/inject deterministic clock (`vi.useFakeTimers`, `freezegun`) |
| Visual snapshot diff by 1–2 px | Font rendering, animation, live timestamp | Pin container image, disable animations, mask dynamic regions |
| External webhook/API timeout | Unmocked network call in PR suite | Mock/stub external service at boundary; run live check nightly |

## 4. Exit from Quarantine (SLA: 14 days)

A test leaves quarantine only after passing **10 consecutive runs** in CI (or being fixed/retired with owner sign-off):
- **Fixed**: remove quarantine marker, restore `automation_status: "automated"`, delete `quarantine_reason`.
- **Obsolete**: mark both requirement (if retired) and TC as `deprecated`.
- **Expired (>14 days)**: treat as a CI gate warning and escalate to owner during triage.
