# Playwright (TypeScript) Adapter

Default adapter for web E2E, API integration, accessibility, visual regression, and performance-smoke tests.

## 1. Traceability Tagging Convention

Place `[REQ-###][TC-###]` directly inside the `test(...)` title so Playwright's built-in `junit` reporter emits it in `<testcase name="...">`:

```ts
test('[REQ-001][TC-001] creates a task with valid title', async ({ page }) => {
  // ...
});
```

For multiple requirements covered by one test:

```ts
test('[REQ-001][REQ-002][TC-005] blocks cross-user task editing', async ({ request }) => {
  // ...
});
```

## 2. JUnit Reporter Config (`playwright.config.ts`)

```ts
import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: './tests',
  fullyParallel: true,
  retries: process.env.CI ? 1 : 0,
  reporter: [
    ['list'],
    ['junit', { outputFile: 'quality/results/playwright-junit.xml' }],
  ],
  use: {
    baseURL: process.env.APP_BASE_URL ?? 'http://127.0.0.1:3000',
    trace: 'on-first-retry',
    screenshot: 'only-on-failure',
  },
});
```

## 3. Page Object Model (Keep Thin)

- Use Page Objects (or lightweight fixtures) for repeated navigation/form actions across 3+ specs.
- Prefer **user-facing locators**: `getByRole`, `getByLabel`, `getByPlaceholder`, falling back to `getByTestId`.
- Keep assertions inside the test body (not hidden deep inside helper methods) so failures read clearly.
- For large multi-persona workflows (e.g., admin + member), Screenplay-style actor helpers (`TaskApiActor`) keep auth tokens isolated.

## 4. Test Types Patterns

- **Contract / API**: use Playwright's `request` fixture; validate HTTP status, headers, and required JSON keys/types.
- **Accessibility**: run `@axe-core/playwright` (`new AxeBuilder({ page }).analyze()`) and assert `violations` has zero `critical`/`serious` entries; test keyboard `Tab` + `Enter`/`Escape`.
- **Visual**: `await expect(page).toHaveScreenshot('board.png', { animations: 'disabled', mask: [page.getByTestId('timestamp')] });` with fixed viewport (`{ width: 1280, height: 720 }`).
- **Performance smoke**: capture `Date.now()` or `performance.getEntriesByType('navigation')[0]` against generous CI smoke threshold (avoid flaky micro-benchmarks on shared runners).

## 5. Run Command

```bash
npx playwright test --reporter=list,junit
python3 <quality.py> validate quality
```

See runnable reference files in `examples/automation/playwright/`.
