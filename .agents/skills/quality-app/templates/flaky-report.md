# Flaky Test Triage Report — <Project Name>

- **History Window**: `<N runs / date range>`
- **Runs Analyzed**: `<integer>`
- **Flaky Count / Rate**: `<count>` (`<pct>%`)

> **Honest Limitation**: Flaky detection requires repeated execution history across unchanged commits. A single green run proves nothing.

## Ranked Flaky Tests

| Test Key | REQ / TC | Runs | Pass / Fail | Flips | Flip Rate % | Top Failure Cluster | Verdict |
|---|---|---:|---|---:|---:|---|---|
| `...` | `REQ-### / TC-###` | 5 | 3 / 2 | 3 | 75.0% | `timeout waiting for element` | `flaky` |

## Quarantine Register

| Test ID | Root-Cause Category | Issue | Owner | Review By (max 14d) | Exit Criteria |
|---|---|---|---|---|---|
| `TC-###` | `timing-async` | `#id` | `<handle>` | `YYYY-MM-DD` | 10 consecutive green CI runs |

## Resolution Notes

- Distinguish **intermittent product bugs** (race condition / backend crash) from test harness flakiness — never mask a real product defect with quarantine or retries.
