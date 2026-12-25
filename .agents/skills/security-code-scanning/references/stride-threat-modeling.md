# Lightweight STRIDE Threat Modeling

Complete this worksheet in 10–15 minutes before running scanners or deep manual code audits so effort targets real attack paths instead of noisy low-risk files.

## 1. Identify Trust Boundaries & Data Flows

Draw or list:
1. **External Actors**: anonymous internet users, authenticated members, admins, webhooks, CI runners.
2. **Entry Points**: HTTP API routes, HTML forms, file uploads, CLI flags, env vars, queue consumers.
3. **Sensitive Assets**: credentials/JWT signing keys, PII, payment/financial balances, tenant-scoped records.
4. **Trust Boundaries**: Internet → Reverse Proxy/API; App → Database; App → External APIs/Webhooks.

## 2. STRIDE Matrix

| Threat | Question to Ask | Typical CWE / OWASP | Control to Verify |
|---|---|---|---|
| **S — Spoofing** | Can a caller impersonate another user, service, or webhook sender? | `CWE-287`, `CWE-345` / `A07:2021` | Strong auth, JWT `alg`/exp/iss/aud check, webhook HMAC + timestamp |
| **T — Tampering** | Can input modify queries, prices, roles, HTML DOM, or serialized data? | `CWE-89`, `CWE-79`, `CWE-915` / `A03:2021` | Parameterized SQL, output escaping, field allow-lists, integrity checks |
| **R — Repudiation** | Can a privileged action occur without a tamper-evident audit trail? | `CWE-778` / `A09:2021` | Structured audit log (actor, action, target, timestamp, request ID; NO secrets/PII) |
| **I — Information Disclosure** | Can errors, logs, URLs, or BOLA routes leak secrets, PII, or other users' data? | `CWE-200`, `CWE-639`, `CWE-798` / `A01:2021` | Ownership filters, redacted logs, generic auth errors, secret scanning |
| **D — Denial of Service** | Can unbounded uploads, queries, regexes, or unthrottled auth exhaust resources? | `CWE-400`, `CWE-770` / `A04:2021` | Rate limits, body/page size caps, HTTP/DB timeouts, non-backtracking regex |
| **E — Elevation of Privilege** | Can a regular user hit admin routes or flip `role`/`is_admin`? | `CWE-269`, `CWE-862` / `A01:2021` | Default-deny middleware, server-side RBAC on every route |

## 3. Output

Promote every credible unmitigated threat into `quality/security-findings.json` with `"source_tool": "stride"`, exact CWE/OWASP, exploitability, remediation, and linked `REQ-###` / `TC-###`.
