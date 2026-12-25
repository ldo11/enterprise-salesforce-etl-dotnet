# TC-###: <Short Observable Test Title>

- **Requirement IDs**: `["REQ-###"]`
- **Requirement Versions**: `{ "REQ-###": 1 }`
- **Level**: `unit` | `integration` | `system` | `acceptance`
- **Test Type**: `functional` | `security` | `performance` | `accessibility` | `visual` | `contract` | `usability` | `exploratory`
- **Technique**: `equivalence-partitioning` | `boundary-value-analysis` | `decision-table` | `state-transition` | `use-case` | `pairwise` | `error-guessing` | `exploratory-charter`
- **Risk Priority**: `P0` | `P1` | `P2` | `P3`
- **Automation Status**: `automated` | `manual` | `planned` | `quarantined` | `deprecated`
- **Quarantine Reason** *(required when `quarantined`)*:

## Preconditions

- <Required test user, seed data, feature flag, or service state>

## Steps

1. <Single concrete action with exact input values>
2. <Next concrete action>

## Expected Result (Oracle)

- <Exact observable HTTP status, return value, DB state, or UI state>

## Automation Tagging Convention

Include `[REQ-###][TC-###]` in the test title, annotation, or JUnit property so results map automatically into the traceability matrix.
