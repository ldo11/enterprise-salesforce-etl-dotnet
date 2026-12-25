---
name: traceability-matrix
description: Generate a zero-dependency, single-file standalone HTML traceability matrix linking requirements (REQ-###), test cases (TC-###), and latest execution results (pass/fail/blocked/not-run) with coverage %, orphan requirements, orphan tests, stale-test detection, search/filter controls, and print-friendly deterministic output. Use when creating QA evidence reports, auditing coverage gaps, inspecting orphan or stale tests, or archiving CI traceability artifacts. Do NOT use external CDNs or omit failing/orphan entries.
---

# traceability-matrix

Produce one self-contained, deterministic, print-friendly HTML file (`quality/traceability-matrix.html`) directly from `quality/requirements.json`, `quality/test-cases.json`, and ingested JUnit XML / JSON results under `quality/results/`.

## Inputs

- `quality/requirements.json`
- `quality/test-cases.json`
- Optional `quality/results/*.xml` (JUnit), `*.json` (test results or k6 summary export), `*.sarif` (SARIF 2.1.0 security findings), and `*.jtl` (JMeter CSV)
- Optional `quality/security-findings.json`, `quality/perf-results.json`, and `quality/flaky-history/*.xml`
- Optional `--generated-at <ISO-8601>` (omitted by default so repeated runs produce byte-identical output).

When present, v1.1 automatically appends **Security Findings**, **Performance & Load Summary** (with baseline delta %), and **Flaky Test Detection** (ranked by flip rate with `[REQ-###][TC-###]` links) panels to the same single standalone HTML file.

## Triage Decision Table (Matrix Findings)

| Finding | Meaning | Required Action |
|---|---|---|
| **Orphan Requirement** (`orphan`) | Active `REQ-###` has 0 active mapped `TC-###` | Design ≥1 `TC-###` (or deprecate the REQ if retired) |
| **Orphan Test** | Spec `TC-###` targets missing/deprecated REQ, OR JUnit result lacks valid `[TC-###]` / mismatches `REQ-###` | Fix tag/ID mapping or remove dead test |
| **Stale Test** | `TC.req_versions[REQ-###] < REQ.version` | Re-review steps/oracle against updated REQ, update test, bump `req_versions` |
| **Blocked** | `<skipped>` with `blocked` in type/message, or JSON status `"blocked"` | Resolve environment/dependency blocker; do not treat as pass |
| **Fail** | `<failure>`/`<error>` in JUnit XML or JSON status `"fail"` | Triage defect vs test bug; fix or quarantine with reason if genuinely flaky |
| **Quarantined** | `automation_status: "quarantined"` | Excluded from PR pass-rate rollup only; tracked against `max_quarantined_tests` |

## Workflow

1. **Validate inputs first**: run `python3 <quality.py> validate quality` (or `--allow-orphans` only when inspecting a broken repo's diagnostics).
2. **Generate standalone HTML**:
   ```bash
   python3 <quality.py> matrix quality --out quality/traceability-matrix.html
   ```
3. **Verify standalone & deterministic invariants**:
   - Contains zero external `http://`, `https://`, or CDN `<script>`/`<link>` references.
   - Regenerating without `--generated-at` yields byte-identical output.
4. **Interpret & report**: summarize exact KPI counts (active REQs, design coverage %, Must coverage %, verified REQ %, TC pass rate %, failed, blocked, not-run, orphan REQs, orphan tests, stale TCs) and triage actions using the decision table above.
5. **Enforce gates** (when applicable): run `python3 <quality.py> gates quality`.

## Outputs

- `quality/traceability-matrix.html` (single UTF-8 file, inline CSS + `@media print`, inline vanilla JS search/filter, server-side HTML-escaped table rows).

## Quality Gates

- Zero external network dependencies (works completely offline and inside CI artifact viewers).
- All user/test-supplied strings escaped with `html.escape(..., quote=True)` (zero markup/XSS injection).
- `matrix` still renders diagnostic output on broken repos (failing tests, orphan REQs, orphan tests) instead of refusing to generate.
- Deterministic output across repeated runs on identical inputs.

## Worked Example vs Counter-Example

### Good Matrix Run
```bash
python3 tools/quality.py matrix examples/demo-app/quality --out /tmp/m1.html
python3 tools/quality.py matrix examples/demo-app/quality --out /tmp/m2.html
diff -u /tmp/m1.html /tmp/m2.html   # exit 0 — byte-identical
```
Shows 11 active REQs (1 deprecated), 24 active TCs (1 quarantined), pass/fail/blocked/not-run badges, 1 stale TC banner, filter buttons, search box, and clean print layout.

### Bad Matrix (Counter-Example)
- Loads Bootstrap/Chart.js from a CDN (breaks offline and in strict CSP artifact viewers).
- Embeds `datetime.now()` in the HTML header (creates noisy git diffs on every run).
- Inserts JUnit failure message `<img src=x onerror=alert(1)>` unescaped into `innerHTML` (XSS vulnerability).
- Silently hides orphan requirements or failing tests to make coverage look like 100%.

## Anti-Patterns

- Editing `traceability-matrix.html` by hand instead of regenerating from canonical JSON + results.
- Treating `not-run` or `blocked` tests as passed when computing pass rate.
- Leaving `deprecated` requirements mixed into the active coverage denominator.

## Definition of Done

- [ ] `quality/traceability-matrix.html` generated via `quality.py matrix` with exit `0`.
- [ ] Zero external URLs / CDN references verified.
- [ ] Byte-identical regeneration confirmed when inputs are unchanged.
- [ ] Coverage %, orphan REQs, orphan tests, and stale TCs reviewed and accurately reported.
