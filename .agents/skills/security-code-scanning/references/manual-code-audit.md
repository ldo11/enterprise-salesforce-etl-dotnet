# Manual Security Code Audit Checklist (CWE & OWASP Mapped)

Automated scanners miss business-logic vulnerabilities, authorization gaps, and subtle design flaws. Inspect every applicable area manually and record findings with exact `file:line` evidence (never quote secret values).

| Category | CWE / OWASP | What to Inspect | Regression Test Pattern (`[REQ-###][TC-###]`) |
|---|---|---|---|
| **AuthN & Sessions** | `CWE-287`, `CWE-384` / `A07:2021` | Default-deny middleware; JWT signature + explicit `alg` allow-list + `exp`/`iss`/`aud`; cookies `HttpOnly`/`Secure`/`SameSite`; single-use hashed reset tokens | Expired, `alg=none`, tampered, and missing token all return `401` |
| **AuthZ & BOLA/IDOR** | `CWE-639`, `CWE-862` / `API1:2023` | Every read/update/delete scopes by `current_user.id` / `tenant_id` server-side; admin checks enforced server-side; mass-assignment allow-lists | User A requesting/deleting User B's ID returns `403` or `404` |
| **Injection (SQL/Cmd/Path)** | `CWE-89`, `CWE-78`, `CWE-22` / `A03:2021` | Parameterized SQL only; subprocess arg arrays (no `shell=True`); canonicalized path checks against base dir; XXE disabled | Payload `' OR 1=1--`, `../etc/passwd`, `;id` safely rejected |
| **XSS** | `CWE-79` / `A03:2021` | Escape untrusted text (`html.escape`, React JSX default); ban raw `innerHTML`, `dangerouslySetInnerHTML`, `\|safe` on user data | `<script>alert(1)</script>` renders literally escaped |
| **CSRF** | `CWE-352` / `A01:2021` | CSRF tokens or `SameSite=Lax/Strict` + Origin check on cookie-authenticated state-changing endpoints | Cross-origin POST without CSRF token returns `403` |
| **SSRF** | `CWE-918` / `A10:2021` | Validate user-supplied URLs against scheme allow-list and block RFC1918/loopback/metadata (`169.254.169.254`) IPs | Request targeting `http://169.254.169.254` rejected `400` |
| **File Upload** | `CWE-434` / `A04:2021` | Enforce size cap, MIME + magic-byte allow-list, random storage filename, serve with `Content-Disposition: attachment` & outside webroot | Oversized or `.php`/`.html` disguised upload rejected `400` |
| **Rate Limiting & Abuse** | `CWE-307`, `CWE-770` / `API4:2023` | Rate limits on login, OTP, reset, search, expensive/AI routes; body-size limits | Burst exceeding quota returns `429` with `Retry-After` |
| **Security Headers & CORS** | `CWE-16`, `CWE-942` / `A05:2021` | Explicit CORS origins (never `*` with credentials); `CSP`, `X-Content-Type-Options: nosniff`, `Referrer-Policy`, `HSTS` | Disallowed `Origin` omitted from `Access-Control-Allow-Origin` |
| **Cryptography** | `CWE-327`, `CWE-328` / `A02:2021` | `Argon2id`/`bcrypt`/`scrypt` for passwords; CSPRNG for tokens; constant-time compare (`hmac.compare_digest`); no MD5/SHA1/ECB | Token comparison rejects mismatched signature safely |
| **PII & Secrets in Logs** | `CWE-532`, `CWE-798` / `A09:2021` | Redact passwords, tokens, cookies, SSN/email/cards in logs, traces, error responses, and CI outputs | Triggered error log omits Authorization header & password |
