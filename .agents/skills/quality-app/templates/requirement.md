# REQ-###: <Short Imperative Title>

- **Type**: `functional` | `nfr`
- **NFR Category** *(required when `type: nfr`)*: `performance` | `security` | `reliability` | `usability` | `accessibility` | `maintainability` | `compatibility` | `compliance`
- **Status**: `draft` | `approved` | `implemented` | `verified` | `deprecated`
- **Priority (MoSCoW)**: `Must` | `Should` | `Could` | `Wont`
- **Version**: `1`
- **Owner**: `<role or handle>`
- **Source**: `<PRD/ADR/issue/code path>`
- **Depends On**: `[]`
- **Superseded By**: *(only when `deprecated`)*
- **Inferred**: `true` | `false` *(set `true` when reverse-engineered from code rather than an explicit spec)*

## Description

State one testable behavior or measurable quality constraint. Avoid bundling unrelated behaviors into a single requirement.

## Acceptance Criteria (Given / When / Then)

1. **Given** <explicit precondition and state>
   **When** <single user or system action>
   **Then** <observable, measurable outcome>

2. **Given** <invalid/boundary/error condition>
   **When** <action>
   **Then** <specific failure response without leaking sensitive internals>

## Change Log

| Version | Date | Summary |
|---------|------|---------|
| 1 | YYYY-MM-DD | Initial draft |

## Impact Notes

- Dependent requirements:
- Affected test cases (`TC-###`):
- Design review areas touched: `ui-ux` | `database` | `security` | `integration`
