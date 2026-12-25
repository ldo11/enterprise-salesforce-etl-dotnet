---
name: software-design-review
description: Conduct structured, read-only software design and code reviews across four checklists — UI/UX, Database, Security (OWASP-aligned), and Integration — reporting findings with severity, exact file:line evidence, impact, and concrete recommendations. Use when reviewing architecture, PRs, schemas, API routes, frontend components, or before shipping a feature. Do NOT modify production code unless the user explicitly asks to implement fixes.
---

# software-design-review

Evaluate a repository or change set systematically across four checklists. **Default mode is strictly read-only**: do not edit application source files, migrations, or configs unless the user explicitly requests implementation.

> **Boundary vs `security-code-scanning`**: Keep this skill for broad architectural review across UI/UX, DB, security, and integration. For STRIDE threat modeling, automated scanners (Semgrep, CodeQL, SCA, gitleaks, Trivy, ZAP baseline), SARIF triage, and CWE/OWASP regression tests, invoke `security-code-scanning`.

Checklists (load only the domains applicable to the target repo):
- [references/ui-ux-checklist.md](references/ui-ux-checklist.md) — accessibility, responsiveness, loading/empty/error states, forms, typography/contrast.
- [references/database-checklist.md](references/database-checklist.md) — schema, integrity, migrations, indexing, N+1, transactions, backup/restore.
- [references/security-checklist.md](references/security-checklist.md) — OWASP-aligned authn/authz, BOLA/IDOR, injection, secrets, rate limiting, headers/CORS.
- [references/integration-checklist.md](references/integration-checklist.md) — API contracts, idempotency, retries/timeouts, webhooks, pagination, versioning.

## Inputs

- Target repository path (or diff/PR scope).
- Applicable review domains (`ui-ux`, `database`, `security`, `integration`).
- Optional `quality/requirements.json` to cross-check security/NFR compliance.
- Explicit edit permission (`review-only` by default).

## Severity & Applicability Decision Table

| Severity | Definition | Action |
|---|---|---|
| `Critical` | Exploitable security flaw (auth bypass, injection, exposed secret), silent data loss/corruption, or total outage path | Block release; fix immediately |
| `High` | BOLA/IDOR on secondary route, missing DB constraint on money/ownership, unindexed hot query, unhandled external timeout, broken keyboard trap on core form | Fix in current release |
| `Medium` | Missing empty/error state, inconsistent pagination/error schema, weak rate limit, missing idempotency key on non-critical write | Track and schedule |
| `Low` | Minor visual polish, naming inconsistency, missing nice-to-have hardening header | Optional backlog item |

Skip checklists with reason (e.g., "Database: N/A — static CLI with no DB layer") rather than inventing fake findings.

## Workflow

1. **Map architecture first**: identify entry points, auth middleware, DB layer/ORM, frontend components, external HTTP/webhook clients, and config/env loading.
2. **Select applicable checklists** and record `N/A` reasons for inapplicable domains.
3. **Inspect code with evidence**: for every issue found, record the exact `relative/path:line`, quote or describe the problematic construct, verify it isn't mitigated upstream (e.g., global middleware), and write a minimal fix recommendation.
4. **Never quote secrets verbatim**: if a credential/token is found, record **file path + line number + secret type** only (redact the value completely) and flag for rotation.
5. **Write `quality/design-review-report.md`** using `templates/design-review-report.md` (sorted Critical → High → Medium → Low).
6. **Stop before editing code** unless the user explicitly requested applying fixes. If fixes are requested, apply minimal scoped edits and re-verify with tests.

## Outputs

- `quality/design-review-report.md` containing summary table, prioritized findings (`severity`, `file:line` evidence, `impact`, `recommendation`), checklist coverage (`checked`/`N/A`), and open questions.

## Quality Gates

- Every finding cites a verified `file:line` location in the inspected repo (no guessed paths or line numbers).
- Every finding states severity, concrete impact, and a specific remediation step.
- Zero verbatim secret values appear anywhere in the report.
- Production source tree remains untouched when running in default read-only mode.

## Worked Example vs Counter-Example

### Good Finding
```markdown
### [DR-001] Missing object-level ownership check on task deletion
- **Domain**: `security`
- **Severity**: `Critical`
- **Evidence**: `src/routes/tasks.py:74` — `db.execute("DELETE FROM tasks WHERE id = ?", (task_id,))` filters only by `task_id`, never by `current_user.id`.
- **Impact**: Any authenticated user can delete another user's tasks by guessing or enumerating `task_id` (BOLA / OWASP API1:2023).
- **Recommendation**: Scope the query with `AND owner_id = ?` using `current_user.id` (or enforce ownership in a shared policy helper) and return `404` when zero rows are affected. Add a negative integration test `[REQ-002][TC-007]`.
```

### Bad Finding (Counter-Example)
```markdown
- Security could be improved; make sure to validate inputs and add authentication everywhere.
- Consider adding indexes to the database so it is faster.
```
Why it fails: no severity, no `file:line` evidence, no concrete impact, no actionable fix, generic boilerplate that could be pasted into any repo.

## Anti-Patterns

- Reporting hypothetical bugs without checking the actual file and line.
- Flagging `Critical` for stylistic preferences or missing comments.
- Modifying code silently during a review-only request.
- Pasting a discovered API key, password, or token into the markdown report.
- Reviewing a backend-only CLI against UI/UX browser items instead of marking UI/UX `N/A`.

## Definition of Done

- [ ] All four domains explicitly marked `checked` or `N/A` with justification.
- [ ] Every finding has ID, domain, severity, verified `file:line` evidence, impact, and actionable recommendation.
- [ ] Zero raw secrets or PII appear in the report.
- [ ] Read-only contract honored (unless implementation was explicitly requested).
- [ ] Summary counts match the exact list of findings in the report.
