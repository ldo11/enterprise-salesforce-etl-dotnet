---
name: ci-cd-test-execution
description: Generate secure CI/CD YAML workflows (GitHub Actions and Azure Pipelines) that run automated tests with PR gate + nightly schedules, sharding, JUnit XML + standalone HTML traceability matrix artifacts (even on failure), quality-gate threshold enforcement, and OIDC/secrets hygiene. Use when adding test execution pipelines, enforcing quality gates in CI, or setting up nightly regression runs. Do NOT embed static secrets or suppress failure artifacts.
---

# ci-cd-test-execution

Automate test execution, traceability matrix generation, artifact archival, and threshold enforcement in CI/CD.

Ready-to-adapt templates:
- [templates/github-actions-quality.yml](templates/github-actions-quality.yml) — PR gate + nightly schedule, matrix sharding, fan-in `if: always()` matrix & artifact upload, OIDC example, minimal permissions.
- [templates/azure-pipelines-quality.yml](templates/azure-pipelines-quality.yml) — Azure Pipelines equivalent with `strategy.parallel`, `PublishTestResults@2`, `condition: always()` artifact upload, and Workload Identity OIDC note.
- [templates/security.yml](templates/security.yml) — gitleaks (redacted), Semgrep OSS, Trivy FS/IaC, and commented ZAP baseline (local/authorized staging only).
- [templates/codeql.yml](templates/codeql.yml) — separate CodeQL workflow (Owner Decision 2B) with `security-events: write`.
- [templates/performance.yml](templates/performance.yml) — capped PR k6 smoke (local ephemeral) vs nightly/manual staging load test with cost/parity guards.
- [templates/flaky-detection.yml](templates/flaky-detection.yml) — nightly/manual repeated JUnit XML runs + `quality.py flaky` ranked report artifact.

## Inputs

- Target CI platform (`github-actions` or `azure-pipelines`).
- Test runner command and shard count (Playwright, Pytest, JUnit 5, or `unittest`).
- Path to `quality/` directory and `quality/quality-gates.json`.
- Cloud auth requirement (prefer OIDC / Workload Identity over long-lived secrets).

## CI Strategy Decision Table

| Trigger | Scope | Sharding | Gate Behavior |
|---|---|---|---|
| Pull Request (`pull_request`) | Fast unit + integration + critical P0/P1 E2E (exclude `@quarantine`) | 2–4 shards if > 3 min | **Blocking** (`quality.py gates` must exit `0`) |
| Push to `main` | Full non-quarantined suite + traceability HTML upload | 2–4 shards | **Blocking**; publish `traceability-matrix.html` artifact |
| Nightly (`schedule` cron) | Full suite + performance smoke + quarantined flaky tracking | 4+ shards | Upload matrix artifact; report flaky regressions without breaking PRs |

## Workflow

1. **Copy the matching template** from `templates/` into `.github/workflows/quality.yml` or `azure-pipelines.yml`.
2. **Pin minimal permissions**: GitHub Actions starts with `permissions: { contents: read }`; grant `id-token: write` only on jobs that actually request OIDC tokens.
3. **Replace runner placeholders** with the project's actual install + test command emitting JUnit XML into `quality/results/` (or an artifact downloaded by the fan-in job).
4. **Always generate & upload the matrix in a fan-in job** guarded by `if: always()` (GitHub) or `condition: always()` (Azure) so failing PRs still preserve diagnostic artifacts.
5. **Run `quality.py validate` and `quality.py gates`** inside the fan-in job **after** downloading all shard XML artifacts.
6. **Verify YAML syntax** before committing (`ruby -ryaml -e 'YAML.safe_load(File.read(ARGV[0]))' <file>` or `yamllint`).

## Outputs

- `.github/workflows/quality.yml` or `azure-pipelines.yml` passing YAML syntax validation.
- Documented required secrets/OIDC variables (never secret values!).

## Quality Gates

- Valid YAML syntax (zero parse errors).
- Uploads BOTH JUnit XML results and `traceability-matrix.html` as build artifacts with `always()`.
- Runs `quality.py gates` to enforce thresholds (returns non-zero exit `2` on breach).
- Uses minimal `permissions:` and avoids interpolating untrusted PR fields directly in shell commands (`run:` uses `env:` instead of `${{ github.event.pull_request.title }}`).
- Contains zero hardcoded tokens, passwords, or long-lived cloud keys.

## Worked Example vs Counter-Example

### Good CI Step (Safe & Always Uploads Matrix)
```yaml
- name: Generate traceability matrix
  if: always()
  run: python3 tools/quality.py matrix quality --out quality/traceability-matrix.html

- name: Upload traceability matrix
  if: always()
  uses: actions/upload-artifact@v4
  with:
    name: traceability-matrix
    path: quality/traceability-matrix.html
    retention-days: 30

- name: Enforce quality gates
  run: python3 tools/quality.py gates quality
```

### Bad CI Step (Counter-Example)
```yaml
permissions: write-all
steps:
  - run: echo "Testing PR ${{ github.event.pull_request.title }}"
  - run: npm test -- --api-key=<HARDCODED_TOKEN_REDACTED>
  - uses: actions/upload-artifact@v4
    with:
      name: report
      path: report.html
```
Why it fails: overly broad `write-all` permission, shell-injection risk from untrusted PR title interpolation, hardcoded secret in YAML, missing `if: always()` (hides reports on failure), no JUnit XML or `quality.py gates`.

## Anti-Patterns

- Uploading artifacts only when tests pass (loses debugging evidence when you need it most).
- Disabling exit codes (`|| true`) on `quality.py gates` so broken builds turn green.
- Using static `AWS_SECRET_ACCESS_KEY` / client secrets when OIDC federation is available.
- Leaving `actions/*` or runner setup unpinned on major versions without Dependabot/review.
- Running unsharded 20-minute E2E suites sequentially on every PR.

## Definition of Done

- [ ] CI YAML parses cleanly with zero syntax errors.
- [ ] Both PR gate and nightly schedule triggers are configured.
- [ ] Sharding pattern included (adjustable to suite duration).
- [ ] Fan-in job downloads shard JUnit XML, generates `traceability-matrix.html`, uploads artifacts with `always()`, and runs `quality.py gates`.
- [ ] Minimal permissions and OIDC/secrets hygiene verified.
