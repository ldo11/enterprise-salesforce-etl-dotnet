# Workload Modeling, Test Types & Baseline Comparison

## 1. Workload Modeling Checklist

Define four numbers before writing a single script:
1. **User Journeys & Traffic Mix**: e.g., 55% list/browse, 25% detail read, 15% create/update, 5% search/export.
2. **Concurrency & Arrival Rate**: steady-state RPS and peak RPS (convert via Little's Law: `L = λ × W` — concurrent VUs ≈ RPS × (avg response time + think time)).
3. **Data Volume**: seed tables to realistic order of magnitude (e.g., 10k–100k rows) so indexes and pagination behave honestly.
4. **Think Time**: add realistic `sleep(1..3)` pauses between user actions so scripts simulate human pacing rather than synthetic hammer loops.

## 2. Test Profile Reference

| Test Type | Shape | Typical Cap (Staging) | Key Question |
|---|---|---|---|
| `smoke` | Flat low VUs (`2–5`) for `10–30s` | `<= 5 VUs`, `<= 30s` | Did this PR break latency or trigger 5xx under light load? |
| `load` | Ramp → steady plateau → ramp down | `<= 50–200 VUs`, `5–15m` | Do p95/p99, error %, and RPS meet SLA? |
| `stress` | Step-up past expected peak → hold → recover | Authorized staging only | How gracefully does it shed load and recover? |
| `spike` | Sudden vertical jump (e.g., 5x) → return | Authorized staging only | Do autoscalers, pools, and retries survive bursts? |
| `soak` | Moderate load (60–70% peak) for 1–4 hours | Scheduled / manual | Do memory, DB connections, or queues leak slowly? |
| `breakpoint` | Incremental ramp until threshold breaks | Authorized isolated env | What is the exact capacity ceiling and first bottleneck? |

## 3. Baseline Comparison & Regression Math

Track latency regression % against a known-good baseline captured on the **same hardware class**:

```text
regression_pct = ((current_p95_ms - baseline_p95_ms) / baseline_p95_ms) * 100
```

- Example: baseline `100 ms`, current `110.5 ms` → `+10.5%` (passes a `<= 25%` gate).
- Compare PR runs only against baselines collected on equivalent runner hardware — never compare a local laptop baseline to a shared CI runner.

## 4. Environment Parity & Cloud Cost Warnings

- **Shared CI runners** share CPU/IO neighbors; expect 15–40% jitter. Use PR `smoke` to catch 5xx and severe (2x–5x) regressions, not 5 ms micro-regressions.
- **Cloud cost**: long `soak` or high-VU `load` runs generate egress, load-balancer, NAT, and autoscaling bills. Always set hard `MAX_DURATION_S`, `MAX_VUS`, and `abortOnFail` before starting a run.
