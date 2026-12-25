# Performance & Load Test Plan — <Project Name>

- **Environment**: `local` | `ci-ephemeral` | `staging` | `authorized-target` *(NEVER unapproved production or third-party hosts)*
- **Authorized Target URL**: `<url>`
- **Owner / Sign-Off**: `<handle>`
- **Cost & Parity Warning**: <Document hardware delta vs production and expected cloud runner/egress cost>

## Workload Model

| User Journey / Endpoint | Weight % | Target Concurrency (VUs) | Think Time | Data Volume |
|---|---:|---:|---|---|
| `GET /api/health` | 20% | 5 | 0.5 s | N/A |
| `GET /api/tasks` | 60% | 15 | 1–2 s | 10,000 rows |
| `POST /api/tasks` | 20% | 5 | 2–3 s | Synthetic only |

## Safety Caps & Abort Conditions

- **Hard VU Cap (`MAX_VUS`)**: `<= 50` (CI smoke: `<= 5`)
- **Hard Duration Cap (`MAX_DURATION_S`)**: `<= 300s` (CI smoke: `<= 30s`)
- **Abort on Fail**: Error rate `> 5%` for 15s OR p95 `> 2000 ms`

## Thresholds & Baselines

| Scenario | Test Type | p95 Budget (ms) | p99 Budget (ms) | Max Error % | Min RPS | Baseline p95 (ms) |
|---|---|---:|---:|---:|---:|---:|
| Smoke | `smoke` | 500 | 1000 | 1.0 | 5 | — |
| Load | `load` | 300 | 600 | 0.5 | 25 | — |

## Bottleneck Telemetry Checklist

- **Client / Load Generator**: CPU %, memory %, open sockets
- **Network**: DNS/TLS/connect timing, packet loss, egress saturation
- **App Runtime**: CPU, heap/GC pauses, thread/event-loop lag
- **Database**: slow queries (`EXPLAIN ANALYZE`), pool wait/exhaustion, lock waits, N+1 count
- **Cache / Queue / Downstream**: hit ratio, queue depth/lag, third-party HTTP timeouts/429s
