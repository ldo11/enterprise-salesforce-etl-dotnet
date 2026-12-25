# Root-Cause Taxonomy & Systematic Reproduction Playbook

## 1. Eight-Category Root-Cause Taxonomy

| Category | Signature | Likely Cause | Product Bug or Test Bug? |
|---|---|---|---|
| **1. Timing / Async Waits** | `Timeout waiting for ...`, element detached/stale | Fixed sleeps, unawaited API/render/animation | Usually test (occasionally slow app) |
| **2. Test-Order / State Pollution** | Passes alone, fails in full suite | Mutated singleton, cached auth, leftover DB row, global env var | Test isolation bug |
| **3. Shared Test Data** | Fails only in parallel runs | Two workers edit/delete the same email, username, or record ID | Test data bug |
| **4. Network / External Dependency** | `ECONNRESET`, `502`/`503`, DNS timeout | Live third-party API, CDN, webhook sandbox called during PR tests | Test boundary / env issue |
| **5. Parallel / Resource Contention** | CPU spikes, port collision, SQLite lock, OOM | Too many workers for runner vCPUs, fixed port binding | Infra / test config |
| **6. Nondeterministic Time / Random / Seed** | Fails near midnight, DST, or random string collision | `Date.now()`, unseeded Faker, locale/timezone drift | Test (or real app clock bug) |
| **7. Environment Differences** | Passes macOS local, fails Linux CI | Font metrics, case-sensitive filesystem, headless vs headed rendering | Env parity / snapshot drift |
| **8. Intermittent Product Bug** | Real 500, deadlock, double-charge, lost update | Race condition, missing DB lock/transaction, unhandled concurrency | **PRODUCT BUG — DO NOT mask as flaky!** |

> Always inspect server logs and stack traces before assigning categories 1–7. If the app itself returned `500`, corrupted data, or violated an invariant under concurrency, file a **product defect** (`REQ-###` / `TC-###`) instead of quarantining the test.

## 2. Systematic Reproduction Playbook

Run in order — stop at the step that reliably triggers the failure:

1. **Repeat N times**:
   - Playwright: `npx playwright test path/to.spec.ts --repeat-each=20`
   - Pytest: `pytest path/to/test.py --count=20` *(or shell loop emitting separate JUnit XML files for `quality.py flaky`)*
   - JUnit 5: `@RepeatedTest(20)`
2. **Run in isolation** (passes alone but fails in suite → Category 2: order/state pollution).
3. **Shuffle execution order** (`pytest-randomly` or reversed file list → exposes hidden ordering dependencies).
4. **Parallel stress** (`--workers=4` / `pytest -n 4` → exposes Categories 3 & 5: shared data, locks, ports).
5. **Freeze clock, timezone, and random seed** (`TZ=UTC`, fixed Faker seed, fake timers → isolates Category 6).
6. **Check container/CI parity**: capture traces (`trace: 'on-first-retry'`), HAR/network logs, CPU/RAM metrics, and exact container image digest.
