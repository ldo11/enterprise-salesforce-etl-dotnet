# Test Design Techniques, Risk Prioritization, Levels & Entry/Exit Criteria

Original, practitioner-focused reference aligned with established software-testing techniques. Does not copy ISTQB syllabus text and does not claim certification.

---

## 1. Risk-Based Prioritization Matrix

Score each requirement on **Business Impact** (1–3) × **Failure Likelihood** (1–3):

| Score | Priority | Meaning | Testing Depth |
|---|---|---|---|
| 9 or auth/data-loss | `P0` | Critical path, security, irreversible data corruption | Full EP + BVA + negative + automated CI gate |
| 6 | `P1` | Core feature, complex business rules, external integration | Positive + negative + boundary + automated |
| 3–4 | `P2` | Secondary feature, low likelihood, workaround exists | Happy path + key error case |
| 1–2 | `P3` | Cosmetic/rare edge case | Smoke or exploratory charter |

---

## 2. Worked Mechanics for All 8 Techniques

### 2.1 Equivalence Partitioning (`equivalence-partitioning`)
Split input space into groups expected to behave identically; pick one representative per valid and invalid partition.
- **Example** (discount coupon):
  - Valid: active non-expired code (`SAVE10`).
  - Invalid: unknown code (`NOPE`), expired code (`OLD2020`), blank/null (`""`), wrong casing/whitespace if case-sensitive.
- **Mistake to avoid**: picking 3 different expired codes while skipping blank/null.

### 2.2 Boundary Value Analysis (`boundary-value-analysis`)
Defects cluster at edges. Prefer **3-value BVA** (`boundary-1`, `boundary`, `boundary+1`) for `P0`/`P1` numeric/length rules and **2-value BVA** (`on`, `just-outside`) for lower risk.
- **Example** (title length `1..120` chars):
  - Lower edge: `0` (invalid), `1` (valid), `2` (valid).
  - Upper edge: `119` (valid), `120` (valid), `121` (invalid).
- **Check also**: off-by-one dates (Feb 28/29, midnight UTC), empty array vs 1 item vs max items, file size `max` vs `max+1 byte`.

### 2.3 Decision Table (`decision-table`)
Enumerate conditions and resulting actions so contradictory or missing rule combinations become visible.
- **Example** (task delete authorization):

| Condition / Action | R1 | R2 | R3 | R4 |
|---|---|---|---|---|
| Authenticated? | N | Y | Y | Y |
| Owner of task? | - | Y | N | N |
| Admin role? | - | - | Y | N |
| **Expected HTTP** | `401` | `204` | `204` | `403` |

Create one test case (or parameterized row) per distinct rule column. Collapse don't-care (`-`) columns only when code truly short-circuits.

### 2.4 State Transition (`state-transition`)
Model valid states, events, and **forbidden transitions**. Cover all valid transitions (0-switch) and high-risk invalid jumps (e.g., `done → in_progress` or deleting an archived record).
- **Example** (task status: `todo` → `in_progress` → `done` → `archived`):
  - Valid: `todo`→`in_progress`, `in_progress`→`done`, `done`→`archived`.
  - Invalid: `todo`→`archived` (must return `409 Conflict`), `archived`→`in_progress` (must return `409`).
- **Tip**: also test repeating an idempotent transition (`done`→`done`) and concurrent conflicting updates.

### 2.5 Use-Case Testing (`use-case`)
Capture an end-to-end actor goal with: **main flow**, **alternative flows**, and **exception flows**.
- **Example** (password reset):
  - Main: request token → receive email → submit valid token + new password → login succeeds.
  - Alternative: request reset for non-existent email (returns generic `202` — no account enumeration).
  - Exception: expired token, already-used token, mismatched password confirmation.

### 2.6 Pairwise / Combinatorial (`pairwise`)
When 3+ factors explode multiplicatively (e.g., `3 × 3 × 3 = 27`), cover every **pair** of factor values at least once (typically 9 cases) to catch most interaction defects at a fraction of the cost.
- **Example** (report export: `format ∈ {CSV, JSON, PDF}` × `scope ∈ {all, filtered, empty}` × `locale ∈ {en, vi, ja}`):
  1. `(CSV, all, en)` 2. `(CSV, filtered, vi)` 3. `(CSV, empty, ja)`
  4. `(JSON, all, vi)` 5. `(JSON, filtered, ja)` 6. `(JSON, empty, en)`
  7. `(PDF, all, ja)` 8. `(PDF, filtered, en)` 9. `(PDF, empty, vi)`
- Note: still add explicit full combinations for `P0` legal/security/payment rules.

### 2.7 Error Guessing (`error-guessing`)
Apply structured experience to target defects specs forget to mention:
- **Inputs**: `null`, `undefined`, whitespace-only, Unicode/emoji/RTL, SQL/HTML/script payloads (`<script>alert(1)</script>`), negative numbers, `NaN`, leading zeros.
- **State/Timing**: double-submit / duplicate POST, stale optimistic lock, request timeout, partial failure halfway through a transaction, clock skew across midnight/DST.
- **Auth/Access**: swapped resource ID (BOLA/IDOR), expired/tampered JWT, missing CSRF header, role downgrade mid-session.

### 2.8 Exploratory Charter (`exploratory-charter`)
Time-boxed (30–60 min), goal-driven charter for discovering unknown risks:
```text
Charter: Explore <target feature/area>
With:    <tools, personas, test data, network conditions>
To discover: <specific risk hypothesis, e.g., keyboard trap or lost edits on offline reconnect>
Time-box: 45 minutes
Exit notes: bugs logged, areas deferred, follow-up automated TC-### candidates
```

---

## 3. Test Levels & Types Quick Guide

| Level | Primary Focus | Typical Speed | Target Share |
|---|---|---|---|
| `unit` | Pure functions, validators, state machines, parsers | < 10 ms | ~60–70% |
| `integration` | API routes, DB queries, migrations, contracts, external mocks | 10–500 ms | ~20–30% |
| `system` | End-to-end UI + backend flows in running app | 1–10 s | ~5–15% |
| `acceptance` | Stakeholder GWT scenarios / release smoke | 1–30 s | Selective `Must` |

Test types complement levels: `functional`, `security`, `performance`, `accessibility`, `visual`, `contract`, `usability`, `exploratory`.

---

## 4. Entry & Exit Criteria

**Entry Criteria** (before executing a cycle):
- Target build deployed or runnable locally with clean seed data.
- `quality/requirements.json` and `quality/test-cases.json` pass `quality.py validate`.
- `P0` requirements have no unresolved Critical design-review blockers.
- Required test environment secrets/fixtures use synthetic non-production accounts.

**Exit Criteria** (before release sign-off):
- All `Must` requirements covered and passing (`require_all_must_verified: true`).
- Zero open Critical/High defects without explicit documented waiver from owner.
- `quality.py gates quality` exits `0` (or explicit waived thresholds documented in PR/release notes).
- Standalone `quality/traceability-matrix.html` archived as CI build artifact.
