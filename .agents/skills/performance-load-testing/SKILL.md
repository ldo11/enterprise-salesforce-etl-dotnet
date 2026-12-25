---
name: performance-load-testing
description: Design and run bounded performance and load tests to uncover bottlenecks using workload modeling, load/stress/spike/soak/breakpoint test types, k6 (primary runnable scripts) and JMeter templates, p95/p99/error-rate/throughput thresholds, baseline regression %, and a 7-layer bottleneck diagnosis playbook. Use when writing k6 or JMeter tests, adding PR perf smoke checks, diagnosing latency or throughput regressions, or authoring performance NFRs. Do NOT load-test production or third-party hosts without explicit owner approval.
---

# performance-load-testing

Measure latency (`p95`, `p99`), error rate, and throughput (`rps`) against realistic, safely capped workloads and diagnose root-cause bottlenecks before users feel them. Store canonical run records in `quality/perf-results.json` (or auto-ingest k6 summary JSON / JMeter JTL CSV from `quality/results/`).

Deep references & examples:
- [references/workload-and-test-types.md](references/workload-and-test-types.md) — workload modeling, 6 test types (`smoke`, `load`, `stress`, `spike`, `soak`, `breakpoint`), baseline comparison & regression math.
- [references/bottleneck-playbook.md](references/bottleneck-playbook.md) — 7-layer bottleneck diagnosis table with exact metrics and logs to collect.
- Runnable examples: `examples/demo-app/server.py`, `examples/performance/k6/{smoke,load}.js`, `examples/performance/jmeter/taskboard-smoke.jmx`.
- CI template: `skills/ci-cd-test-execution/templates/performance.yml`.

## Safety Rules (Hard Boundaries)

- **Authorized targets only**: run against `http://127.0.0.1:<port>`, ephemeral CI stacks, or explicitly approved staging targets. **Never** load-test production or third-party APIs without written owner sign-off.
- **Hard VU & duration caps**: every script enforces `MAX_VUS` and `MAX_DURATION_S` plus `abortOnFail` circuit breakers (abort immediately if error rate spikes).
- **Cloud cost & environment parity**: warn clearly before scaling beyond PR smoke VUs; shared GitHub Actions runners are noisy and smaller than production — treat PR CI numbers as smoke/regression signals, not production capacity guarantees.

## Test Type Selection Decision Table

| Question to Answer | Test Type | Run Frequency | Threshold Focus |
|---|---|---|---|
| Does a PR crash under tiny concurrency or regress drastically? | `smoke` | Every PR (`<= 5 VUs`, `<= 30s`) | Error rate `< 1%`, generous p95 ceiling |
| Does the system meet SLA at expected peak traffic? | `load` | Nightly / pre-release (staging) | p95/p99, error %, throughput, baseline delta % |
| What happens above peak and does it recover? | `stress` | Pre-release / manual (staging) | Graceful `429`/`503`, recovery time |
| Can autoscaling/pools survive a sudden traffic burst? | `spike` | Manual / staging | Burst errors, queue drain time |
| Are there memory leaks, pool leaks, or disk growth? | `soak` | Weekly / manual (1–4h staging) | Flat heap, FD count, latency slope |
| At what concurrency does the system collapse? | `breakpoint` | Capacity planning (staging) | Knee of curve, first failing resource |

## Inputs

- Authorized target base URL and environment (`local`, `ci-ephemeral`, `staging`, `authorized-target`).
- Target user journeys, expected concurrency, data volume, and think time.
- Latency/error/throughput NFRs from `quality/requirements.json` and optional previous baseline metrics.

## Workflow

1. **Verify target authorization & safety caps**: reject any non-local host without explicit authorization; pin `MAX_VUS`, `MAX_DURATION_S`, and `abortOnFail` thresholds.
2. **Model realistic workload**: mix read/write journeys with realistic think time and representative data volume (never hammer a single uncached health endpoint and extrapolate capacity).
3. **Select tool & run**:
   - Primary: `k6 run --summary-export quality/results/k6-smoke-summary.json examples/performance/k6/smoke.js`
   - JMeter option: `jmeter -n -t examples/performance/jmeter/taskboard-smoke.jmx -l quality/results/jmeter-smoke.jtl`
4. **Record & compare against baseline**: compute p95 delta `((current - baseline) / baseline) * 100` in `quality/perf-results.json` (or auto-ingest k6 JSON / JTL CSV).
5. **Diagnose bottlenecks** using [references/bottleneck-playbook.md](references/bottleneck-playbook.md) — gather metrics across client, network, app, DB, cache, queue, and downstream layers before proposing optimizations.
6. **Validate & enforce gates**: run `python3 <quality.py> validate quality` and `python3 <quality.py> gates quality`.

## Outputs

- `quality/perf-results.json` (or `quality/results/*k6*.json` / `*.jtl`).
- `quality/perf-test-plan.md` from `templates/perf-test-plan.md` when planning load/stress/soak runs.
- Bottleneck diagnosis notes backed by collected metrics/logs.

## Quality Gates

- Hard `MAX_VUS`, `MAX_DURATION_S`, and `abortOnFail` guards present in runnable scripts.
- Target environment is `local`, `ci-ephemeral`, `staging`, or explicitly `authorized-target`.
- Inline `thresholds` and any configured `max_perf_p95_ms`, `max_perf_error_rate_pct`, `min_perf_rps`, or `max_perf_latency_regression_pct` pass in `quality.py gates`.

## Worked Example vs Counter-Example

### Good k6 Script (Capped, Authorized-Target Guard, Abort-On-Fail)
```js
const BASE = __ENV.APP_BASE_URL || 'http://127.0.0.1:8089';
const VUS = Math.min(Number(__ENV.VUS || 5), 20);
export const options = {
  vus: VUS,
  duration: '10s',
  thresholds: {
    http_req_failed: [{ threshold: 'rate<0.01', abortOnFail: true, delayAbortEval: '5s' }],
    http_req_duration: ['p(95)<500'],
  },
};
```

### Bad Load Test (Counter-Example)
```js
export const options = { vus: 5000, duration: '30m' };
export default function () {
  http.get('https://api.some-vendor.com/search');
}
```
Why it fails: targets a third-party/production host (effectively a DoS), no VU/duration caps, no think time, no `thresholds`, no `abortOnFail`, no summary export for traceability.

## Anti-Patterns

- Treating a single 2-vCPU GitHub Actions runner p95 as proof of production capacity.
- Benchmarking empty database tables instead of realistic data volumes.
- Guessing bottleneck causes ("add Redis!") before measuring DB/CPU/pool/downstream telemetry.
- Omitting think time so closed-loop VUs create unrealistic thundering herds.

## Definition of Done

- [ ] Target explicitly authorized with hard VU/duration caps and `abortOnFail` configured.
- [ ] Environment-parity and cloud-cost caveats documented for non-local runs.
- [ ] Real metrics exported (k6 summary JSON, JTL CSV, or `quality/perf-results.json`).
- [ ] Baseline comparison and regression % computed where a baseline exists.
- [ ] `quality.py validate` and `quality.py gates` pass (or bottleneck triage report delivered with exact metrics).
