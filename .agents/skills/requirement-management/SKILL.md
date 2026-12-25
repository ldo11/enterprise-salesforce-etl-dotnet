---
name: requirement-management
description: Capture, structure, version, and impact-analyze software requirements in canonical JSON with immutable REQ-### IDs, MoSCoW priorities, lifecycle status, measurable Given/When/Then acceptance criteria, and NFRs. Use when creating requirements from a PRD/spec, reverse-engineering requirements from an existing codebase, updating changed requirements, or preparing change-impact analysis. Do NOT use for writing test code or editing production source files.
---

# requirement-management

Maintain a single machine-readable catalog at `quality/requirements.json` conforming to `schemas/requirements.schema.json`. Deep rules for lifecycle transitions, versioning, NFR categories, and change-impact graphs live in [references/lifecycle-and-impact.md](references/lifecycle-and-impact.md). A complete synthetic example lives in [templates/requirements.example.json](templates/requirements.example.json).

## Inputs

- Source material: PRD, user stories, ADRs, issues, API specs, or existing source code/README.
- Existing `quality/requirements.json` (if updating).
- Known non-functional constraints (latency, auth/security, reliability, accessibility, compliance).

## Decision Table: New vs Version Bump vs Deprecate

| Change Type | Action | ID | `version` | Notes |
|---|---|---|---|---|
| Brand-new capability or NFR | Append new requirement | Next unused `REQ-###` | `1` | Never reuse deleted/deprecated IDs |
| Clarification / wording fix that preserves behavior | Edit description | Same `REQ-###` | Same | Record in commit message |
| Acceptance criterion, threshold, or contract changed | Update REQ in place | Same `REQ-###` | `+1` | Add `change_log` entry; run impact check for stale `TC-###` |
| Behavior replaced by a fundamentally different design | Mark old `deprecated` + add new REQ | Old kept + new `REQ-###` | Old unchanged, new `1` | Set `superseded_by` on old REQ |
| Reverse-engineered from code (no written spec) | Add with `"inferred": true` | Next unused `REQ-###` | `1` | Never invent SLA/business rules not visible in code |

## Workflow

1. **Inventory sources**: list every document, route, CLI command, or schema inspected. Distinguish documented intent from inferred behavior.
2. **Decompose atomically**: write one testable behavior or measurable constraint per `REQ-###`. Split compound "and" statements into separate requirements so pass/fail traceability stays unambiguous.
3. **Classify type & priority**:
   - `type`: `"functional"` or `"nfr"` (when `"nfr"`, set `nfr_category`).
   - `priority` (MoSCoW): `Must`, `Should`, `Could`, or `Wont` (see [references/lifecycle-and-impact.md](references/lifecycle-and-impact.md)).
4. **Author measurable Given/When/Then criteria**:
   - Include at least 1 happy-path GWT and 1 boundary/negative GWT for every `Must` requirement.
   - Replace vague adjectives ("fast", "secure", "user-friendly") with observable assertions (latency budget, HTTP status, DOM state, schema constraint).
5. **Attach metadata**: `owner` (role or handle, no PII), `source` (doc/issue/file path), `status`, `version`, `depends_on` (for impact graph), and `inferred: true` when reverse-engineered.
6. **Run change-impact check** on edits: list all `depends_on` downstream REQs and every `TC-###` in `quality/test-cases.json` whose `req_versions[REQ-###] < REQ.version`.
7. **Validate**: run `python3 <quality.py> validate quality --allow-orphans` (if tests are not yet designed) or without `--allow-orphans` once `test-cases.json` is ready.

## Outputs

- `quality/requirements.json` passing `schemas/requirements.schema.json`.
- Short impact summary listing newly added IDs, version bumps, deprecated IDs, downstream `depends_on` REQs, and any stale `TC-###` IDs.

## Quality Gates

- Schema validation passes with zero errors.
- Every `REQ-###` ID is unique and matches `^REQ-[0-9]{3,}$`.
- Every `type: "nfr"` defines `nfr_category`.
- Zero vague acceptance criteria (no unquantified "fast", "robust", "secure", "nice").
- Deprecated REQs with `superseded_by` reference an existing non-self REQ.

## Worked Example vs Counter-Example

### Good Requirement
```json
{
  "id": "REQ-003",
  "title": "Enforce password minimum length and reject blank input",
  "type": "nfr",
  "nfr_category": "security",
  "description": "Account registration rejects passwords shorter than 12 characters or consisting solely of whitespace.",
  "status": "approved",
  "priority": "Must",
  "acceptance_criteria": [
    {
      "given": "A new user submits the registration form",
      "when": "The password has 11 characters or only spaces",
      "then": "The API returns HTTP 400 with field error 'password' and does not create a user record"
    },
    {
      "given": "A new user submits the registration form",
      "when": "The password has 12 valid characters",
      "then": "Registration succeeds with HTTP 201 and the password is stored only as a salted hash"
    }
  ],
  "owner": "security-lead",
  "source": "docs/auth-spec.md#passwords",
  "version": 1,
  "tags": ["auth", "validation"]
}
```

### Bad Requirement (Counter-Example)
```json
{
  "id": "REQ-3",
  "title": "Login and dashboard should be fast and secure",
  "type": "functional",
  "description": "The app must work well for users.",
  "status": "done",
  "priority": "High",
  "acceptance_criteria": [
    { "given": "user uses app", "when": "clicks", "then": "it works" }
  ],
  "owner": "alice@example.com",
  "source": "meeting",
  "version": 1
}
```
Why it fails: invalid ID pattern (`REQ-3`), bundles 2+ concerns, vague non-measurable adjectives, invalid `status` (`done`) and `priority` (`High`), missing `nfr_category`, weak GWT, personal email in `owner`, untraceable `source`.

## Anti-Patterns

- Never renumber or reuse an existing `REQ-###` ID (breaks historical traceability and git blame).
- Never delete deprecated requirements from `requirements.json`; set `status: "deprecated"`.
- Never write "TBD" or "works as expected" inside `then`.
- Never invent product SLAs, compliance standards, or business rules when reverse-engineering code — mark `"inferred": true` and stick to observable behavior.
- Never put real customer names, emails, or tokens in `owner`, `source`, or examples.

## Definition of Done

- [ ] `quality/requirements.json` validates against `schemas/requirements.schema.json`.
- [ ] All functional and applicable NFR categories are represented with explicit owners and sources.
- [ ] Every `Must` requirement has testable positive and negative/boundary GWT criteria.
- [ ] Reverse-engineered requirements are flagged `"inferred": true`.
- [ ] Any version bump includes a `change_log` entry and flags affected downstream REQs / stale `TC-###` IDs.
