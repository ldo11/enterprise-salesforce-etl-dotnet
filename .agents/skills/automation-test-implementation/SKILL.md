---
name: automation-test-implementation
description: Implement automated unit, integration, contract, accessibility, visual, performance-smoke, and E2E tests mapped to requirements and test cases via [REQ-###][TC-###] tags. Detects the project stack first and applies adapters for Playwright (TypeScript default for web E2E/API), Pytest, or JUnit 5, enforcing test pyramid balance, deterministic fixtures, and a flaky-test quarantine policy. Use when automating TC-### specs, adding test harnesses, emitting JUnit XML for traceability, or quarantining flaky tests. Do NOT write untagged tests or replace assertions with blind sleeps.
---

# automation-test-implementation

Turn `quality/test-cases.json` entries into reliable, self-contained automated tests whose execution emits JUnit XML tagged with `[REQ-###][TC-###]` so `quality.py` maps results back automatically.

Adapters & policy:
- [references/adapter-playwright.md](references/adapter-playwright.md) — TypeScript default for web E2E, API, axe-core a11y, visual & performance smoke.
- [references/adapter-pytest.md](references/adapter-pytest.md) — Python unit/integration/API with `@pytest.mark.trace` + JUnit `<property>` emission.
- [references/adapter-junit.md](references/adapter-junit.md) — Java/Kotlin JUnit 5 with `@DisplayName` + Maven Surefire/Gradle XML.
- [references/flaky-quarantine-policy.md](references/flaky-quarantine-policy.md) — quarantine lifecycle, root-cause classes, SLA, and exit criteria.

## Inputs

- Target repository source tree and package manifests (`package.json`, `pyproject.toml`, `requirements.txt`, `pom.xml`, `build.gradle`).
- Validated `quality/test-cases.json` (target `TC-###` IDs with `req_ids`, `level`, `test_type`, `steps`, `expected_result`).
- Running app or mocked boundary configuration.

## Stack Detection Decision Table

| Detected Files / Stack | Default Adapter | Primary Coverage |
|---|---|---|
| `package.json` with web app (React/Next/Vue/Astro/Express) | **Playwright (TypeScript)** | Web E2E, API, accessibility, visual, perf-smoke |
| `pyproject.toml`, `setup.py`, `requirements.txt` (FastAPI/Django/CLI) | **Pytest** | Unit, integration, API, CLI, contract |
| `pom.xml`, `build.gradle`, `build.gradle.kts` | **JUnit 5** | Unit, integration, Spring/service contract |
| Polyglot (e.g., FastAPI backend + React frontend) | Pytest for backend + Playwright TS for web E2E | Keep unit/API checks in Pytest, critical journeys in Playwright |
| Pure Python stdlib / zero-dep repo | Python `unittest` + optional JSON result emitter | Respect zero-dependency constraint |

## Workflow

1. **Detect stack first**: inspect manifests and existing test runners; reuse existing test tooling instead of introducing redundant frameworks.
2. **Respect the test pyramid**: implement rule/boundary checks as `unit`/`integration` tests first; reserve `system`/`acceptance` E2E specs for high-value user journeys.
3. **Design isolated fixtures & test data**: each test creates its own unique synthetic data (or runs inside a rolled-back transaction), cleans up reliably, and never depends on execution order or production data.
4. **Tag every automated test**: include `[REQ-###][TC-###]` in the test title (Playwright), `@pytest.mark.trace(...)` emitting JUnit `<property>` (Pytest), or `@DisplayName("[REQ-###][TC-###] ...")` (JUnit 5).
5. **Apply NFR checks where applicable**:
   - **Contract**: assert status codes, response JSON schema, and error envelope.
   - **Accessibility**: run automated axe-core scan + keyboard tab/focus assertions on core screens.
   - **Visual**: screenshot comparison with pinned viewport, disabled animations, and masked dynamic timestamps.
   - **Performance smoke**: measure endpoint/page p95 or single-request budget with warm-up; fail only on severe regressions in CI.
6. **Configure JUnit XML output** targeting `quality/results/<runner>.xml`.
7. **Quarantine flaky tests properly** per [references/flaky-quarantine-policy.md](references/flaky-quarantine-policy.md) — set `automation_status: "quarantined"` and `quarantine_reason` in `quality/test-cases.json`, never silently delete or skip assertions.
8. **Run tests & validate mapping**: run the suite, then run `python3 <quality.py> validate quality` to confirm zero untagged/unknown/mismatched JUnit results.

## Outputs

- Automated test files carrying `[REQ-###][TC-###]` tags matching `quality/test-cases.json`.
- Runner JUnit XML configuration writing to `quality/results/`.
- Updated `automation_status` (and `automation_ref`) in `quality/test-cases.json`.

## Quality Gates

- Every automated test emits matching `[REQ-###]` and `[TC-###]` identifiers in JUnit XML.
- Zero `sleep()` / `waitForTimeout()` used for synchronization; use deterministic condition waits (`expect(...)` auto-retry, explicit event wait).
- Zero tests depend on live production APIs, real credentials, or shared mutable global state.
- `python3 <quality.py> validate quality` exits `0` against the emitted JUnit XML.

## Worked Example vs Counter-Example

### Good Automated Test (Playwright TS)
```ts
test('[REQ-001][TC-004] rejects task title exceeding 120 characters', async ({ request }) => {
  const validTitle = 'a'.repeat(120);
  const okRes = await request.post('/api/tasks', { data: { title: validTitle } });
  expect(okRes.status()).toBe(201);

  const tooLongRes = await request.post('/api/tasks', { data: { title: 'a'.repeat(121) } });
  expect(tooLongRes.status()).toBe(400);
  expect((await tooLongRes.json()).error).toMatch(/title/i);
});
```

### Bad Automated Test (Counter-Example)
```ts
test('test task form', async ({ page }) => {
  await page.goto('https://prod.example.com/login');
  await page.locator('.btn-blue').click();
  await page.waitForTimeout(5000);
  expect(true).toBe(true);
});
```
Why it fails: missing `[REQ-###][TC-###]` tags (creates orphan result), hits production, brittle CSS class selector, hard 5-second sleep, tautological assertion `expect(true).toBe(true)`.

## Anti-Patterns

- Pushing 100% of validation rules into slow browser E2E tests.
- Using brittle positional XPath or CSS styling classes instead of accessible roles (`getByRole`, `getByLabel`) or `data-testid`.
- Leaving skipped tests without ticket/reason (hides missing coverage).
- Retrying failing tests 5 times to hide race conditions instead of quarantining and fixing root cause.
- Hardcoding secrets/tokens inside spec files instead of env vars or ephemeral test accounts.

## Definition of Done

- [ ] Stack detected and matching adapter applied (reusing existing repo conventions).
- [ ] All targeted `TC-###` tests implemented with explicit `[REQ-###][TC-###]` tags.
- [ ] JUnit XML emitted to `quality/results/` and parses cleanly in `quality.py validate`.
- [ ] Flaky tests (if any) quarantined in both code and `quality/test-cases.json` with `quarantine_reason`.
- [ ] Tests pass locally with deterministic fixtures and zero hardcoded secrets.
