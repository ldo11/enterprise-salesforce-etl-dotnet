---
name: istqb-test-design
description: Design risk-prioritized test cases (TC-###) mapped to requirements using ISTQB-aligned black-box and experience-based techniques (equivalence partitioning, boundary value analysis, decision tables, state transitions, use-case, pairwise, error guessing, exploratory charters), with test levels, types, and entry/exit criteria. Use when converting requirements into test cases, improving test coverage, eliminating orphan requirements, or designing negative/edge-case tests. Do NOT copy copyrighted syllabus prose or claim ISTQB certification.
---

# istqb-test-design

Translate `quality/requirements.json` into rigorous, traceable test cases in `quality/test-cases.json` conforming to `schemas/test-cases.schema.json`. Deep worked mechanics, examples, risk scoring, levels/types, and entry/exit criteria live in [references/techniques.md](references/techniques.md).

> **Note**: This skill aligns with widely taught software-testing design techniques in original wording. It does not reproduce copyrighted ISTQB syllabus text and does not confer or claim ISTQB certification.

## Inputs

- Validated `quality/requirements.json` (active `REQ-###` IDs, priorities, GWT criteria, `version`).
- Relevant code/API schemas/UI flows (to confirm concrete boundaries, enums, and state transitions).
- Existing `quality/test-cases.json` (if extending or updating stale tests).

## Technique Selection Decision Table

| Requirement Shape | Primary Technique | Secondary Technique |
|---|---|---|
| Numeric, date, length, or size range | `boundary-value-analysis` | `equivalence-partitioning` |
| Categorical inputs / valid vs invalid classes | `equivalence-partitioning` | `error-guessing` |
| Multiple boolean/enum conditions combining into rules | `decision-table` | `equivalence-partitioning` |
| Workflow with statuses, lifecycle, or allowed/forbidden transitions | `state-transition` | `error-guessing` |
| Multi-step user journey across actors/systems | `use-case` | `error-guessing` |
| 3+ independent configuration/filter factors | `pairwise` | `equivalence-partitioning` |
| Known failure modes (auth bypass, null, race, encoding, retry) | `error-guessing` | `boundary-value-analysis` |
| Complex UX, novel feature, or unclear edge behavior | `exploratory-charter` | `use-case` |

## Workflow

1. **Prioritize by risk**: combine impact (auth/data loss/revenue/core flow) and likelihood (new/complex/integration code) to assign `risk_priority` (`P0`–`P3`). `Must` requirements always yield at least one `P0` or `P1` test case.
2. **Select test level & type** using the test pyramid: push rule/boundary checks down to `unit` or `integration`, keep `system`/`acceptance` for cross-layer journeys, and cover applicable NFRs (`security`, `accessibility`, `performance`, `contract`, `visual`).
3. **Apply techniques systematically**: follow [references/techniques.md](references/techniques.md) to cover valid partitions, invalid partitions, exact boundaries (min-1, min, max, max+1), forbidden state transitions, and high-value error guesses.
4. **Record exact version mapping**: populate `req_versions` (e.g., `{"REQ-001": 1}`) so `quality.py` automatically detects stale tests whenever a requirement version increments.
5. **Define entry/exit criteria** for the test cycle (see [references/techniques.md](references/techniques.md)).
6. **Validate zero orphans**: run `python3 <quality.py> validate quality` and verify every active `REQ-###` has ≥1 active mapped `TC-###` and zero unknown `REQ-###` references exist.

## Outputs

- `quality/test-cases.json` passing `schemas/test-cases.schema.json`.
- Brief coverage summary: TC count by `level`, `test_type`, `technique`, and `risk_priority`, plus entry/exit criteria notes.

## Quality Gates

- Every active `REQ-###` maps to ≥1 active `TC-###` (zero orphan requirements).
- Every `Must` requirement has both positive and negative/boundary coverage.
- Every `TC-###` uses one of the 8 allowed `technique` enums and records concrete, repeatable `steps` + deterministic `expected_result`.
- Every `automation_status: "quarantined"` entry carries a non-empty `quarantine_reason`.
- `python3 <quality.py> validate quality` exits `0`.

## Worked Example vs Counter-Example

### Good Test Case
```json
{
  "id": "TC-004",
  "title": "Reject task title exceeding 120-character boundary",
  "req_ids": ["REQ-001"],
  "req_versions": { "REQ-001": 1 },
  "level": "integration",
  "test_type": "functional",
  "technique": "boundary-value-analysis",
  "risk_priority": "P1",
  "automation_status": "automated",
  "preconditions": ["Valid bearer token obtained for synthetic user A"],
  "steps": [
    "Send POST /api/tasks with title = 'a'.repeat(120) and assert HTTP 201",
    "Send POST /api/tasks with title = 'a'.repeat(121) and assert HTTP 400"
  ],
  "expected_result": "120 chars succeeds (HTTP 201); 121 chars returns HTTP 400 with field error 'title' and stores no row"
}
```

### Bad Test Case (Counter-Example)
```json
{
  "id": "TC-4",
  "title": "Check task creation",
  "req_ids": ["REQ-001"],
  "level": "system",
  "test_type": "functional",
  "technique": "guessing",
  "risk_priority": "high",
  "automation_status": "done",
  "steps": ["Try creating a task"],
  "expected_result": "Works properly"
}
```
Why it fails: invalid ID (`TC-4`), invalid enums (`guessing`, `high`, `done`), missing `req_versions`, vague steps with no input values, untestable oracle ("Works properly"), unnecessarily pushed to slow `system` level.

## Anti-Patterns

- Testing only happy paths and leaving invalid/boundary partitions uncovered.
- Duplicating the exact same unit check 5 times at the slow E2E layer.
- Writing "Verify it works" or "No errors" as `expected_result`.
- Leaving `req_versions` blank when requirements are versioned (disables stale-test detection).
- Marking unimplemented/unrun tests as passing.
- Copying syllabus definitions verbatim or claiming certification.

## Definition of Done

- [ ] `quality/test-cases.json` passes `python3 <quality.py> validate quality` with exit `0`.
- [ ] Zero active orphan requirements; zero unknown `REQ-###` links.
- [ ] All `Must` requirements include positive + negative/boundary cases at `P0`/`P1`.
- [ ] Technique choice matches the requirement shape (not everything labeled `use-case`).
- [ ] Test pyramid balance is justified (most tests at `unit`/`integration`, selective `system`/`acceptance`).
