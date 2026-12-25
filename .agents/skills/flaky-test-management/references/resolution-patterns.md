# Flaky-Test Resolution Patterns (Good vs Bad)

## 1. Timing & Async Waits
- **Bad**:
  ```ts
  await page.getByRole('button', { name: 'Save' }).click();
  await page.waitForTimeout(2000);
  expect(await page.getByRole('status').textContent()).toBe('Saved');
  ```
- **Good** (web-first auto-waiting assertion):
  ```ts
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status')).toHaveText('Saved');
  ```

## 2. Shared Test Data & Isolation
- **Bad**: Every test logs in as `test@example.com` and mutates the single shared task `id=1`.
- **Good**: Each test creates its own unique synthetic identifier (`task-${testInfo.workerIndex}-${randomUUID()}`) or runs inside a rolled-back DB transaction with cleanup in `finally`/fixture teardown.

## 3. Deterministic Clock & Seed
- **Bad**: Asserts `dueDate === '2026-12-31'` using system clock `new Date()` (breaks on timezone/midnight rollover).
- **Good**: Pin `TZ=UTC`, inject an explicit clock (`page.clock.install(...)` / `freezegun` / `Clock.fixed(...)`), and seed pseudo-random generators (`faker.seed(42)`).

## 4. External Dependencies
- **Bad**: Calls live Stripe/SendGrid/webhook endpoints directly inside PR CI tests.
- **Good**: Stub/mock external HTTP calls at the boundary (`page.route`, `responses`, WireMock) for deterministic PR gates; run thin contract smoke checks against authorized sandboxes nightly.

## 5. Idempotent Setup & Teardown
- **Bad**: Setup assumes table is empty and crashes if a previous aborted run left a row behind.
- **Good**: Use unique scoped keys, transactional rollback, or idempotent reset fixtures before assertions run.

## 6. Resource Limits & Sharding
- **Bad**: Launches 12 Chromium workers on a 2-vCPU CI runner causing random timeouts.
- **Good**: Cap workers to runner cores (`workers: process.env.CI ? 2 : undefined`), shard horizontally across CI matrix jobs (`--shard=1/4`), and bind ephemeral OS port `0` instead of hardcoded ports.

## 7. Diagnostic Retries (Never Mask Flakiness)
- Configure `retries: process.env.CI ? 1 : 0` **solely** to capture a failure trace (`trace: 'on-first-retry'`).
- Track any test that fails once and passes on retry as **flaky** — never report a retried failure as a clean green pass in flaky history.
