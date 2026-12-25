# 7-Layer Bottleneck Diagnosis Playbook

Never optimize blindly. When a load test misses latency, error-rate, or RPS budgets, check all seven layers in order and attach the measured evidence.

| Layer | Symptom | Exact Metrics & Logs to Collect | Common Fixes |
|---|---|---|---|
| **1. Client / Load Generator** | RPS plateaus while server CPU stays low | Load-gen CPU %, RAM %, open sockets (`ss -s`), dropped iterations (`k6` `dropped_iterations`) | Distribute load gen, trim response logging, raise `ulimit -n` |
| **2. Network / TLS / Proxy** | High `http_req_connecting` / `tls_handshaking`, low app time | k6 timing breakdown (`blocked`, `connecting`, `tls_handshaking`, `waiting`, `receiving`), LB 502/504 logs | Keep-alive pooling, regional co-location, check NAT/egress caps |
| **3. App CPU / Memory / GC** | `waiting` time rises linearly with VUs; CPU ~100% or periodic p99 spikes | Process CPU %, RSS/heap, GC pause duration/count, thread/event-loop lag, CPU flamegraph | Fix hot loops, avoid sync I/O on async event loop, tune worker/GC |
| **4. Database** | High `waiting` time, low app CPU, timeouts acquiring connections | Slow query log, `EXPLAIN ANALYZE`, pool active/waiting/timeout counts, lock waits/deadlocks, query count per request (**N+1**) | Add matching indexes, fix N+1 with joins/batching, bound pagination, tune pool + statement timeout |
| **5. Cache** | Spike hits DB directly; p95 jumps during cold start or TTL expiry | Cache hit/miss ratio, eviction rate, memory %, command latency, stampede frequency | Fix key granularity, add jittered TTL/single-flight, warm hot keys |
| **6. Queue / Async Workers** | Write endpoints fast but end-to-end delay grows unbounded | Queue depth/backlog, oldest message age, consumer lag, dead-letter count, worker crash logs | Scale consumers, batch processing, add backpressure/idempotency |
| **7. Downstream Dependency** | Errors/p95 match external API latency or `429`/`503` spikes | Outbound HTTP duration histogram, status breakdown, retry count, circuit-breaker state | Strict connect/read timeouts, bounded backoff+jitter, caching, graceful fallback |

## Triage Sequence (5 Minutes)

1. Verify load generator was **not** saturated first (`dropped_iterations == 0`).
2. Split `http_req_duration` into connect/TLS vs `http_req_waiting` (TTFB) vs transfer.
3. Compare **error codes**: `429` (rate limit), `502`/`504` (proxy/timeout), `503` (pool/overload), `500` (app exception).
4. Correlate timestamp of p95 inflection with CPU, GC, DB pool wait, and slow-query spikes.
5. Apply **one** targeted fix, re-run the exact same workload, and compare p95/p99/error % against the previous baseline.
