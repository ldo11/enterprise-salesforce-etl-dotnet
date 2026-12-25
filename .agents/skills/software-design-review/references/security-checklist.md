# Security Design Review Checklist (OWASP-Aligned)

Aligns with common OWASP Top 10 / API Security risk categories in original wording. **Never copy secret values into findings — report file path + line + secret type only.**

## 1. Authentication & Session Management
- [ ] Every non-public endpoint enforces authentication via centralized middleware (default-deny).
- [ ] Passwords hashed using strong adaptive KDF (`Argon2id`, `scrypt`, or `bcrypt` with appropriate cost); never MD5/SHA1/SHA256.
- [ ] JWTs verify signature with explicit allow-listed algorithm (reject `none` and key-confusion), plus `exp`, `iss`, `aud`.
- [ ] Session cookies set `HttpOnly`, `Secure`, `SameSite=Lax` (or `Strict`).
- [ ] Password-reset / magic-link tokens are CSPRNG-generated, single-use, short-lived, and stored hashed.
- [ ] Login / reset endpoints resist account enumeration (generic responses + uniform handling).

## 2. Authorization (BOLA / IDOR / Privilege Escalation)
- [ ] Every read/update/delete on a user- or tenant-scoped object verifies ownership/tenant server-side (prevents OWASP API1:2023 BOLA/IDOR).
- [ ] Admin/role checks happen on the server for every privileged action — never trust client-supplied `role`, `is_admin`, or `user_id` fields.
- [ ] Explicit allow-lists prevent mass assignment (never bind raw request JSON directly onto ORM models).
- [ ] Bulk/export endpoints enforce per-row authorization filters.

## 3. Injection & Output Encoding
- [ ] SQL queries are parameterized (no string interpolation/f-strings/concatenation into SQL).
- [ ] Shell commands avoid `shell=True` / string concatenation; pass argument arrays or avoid subprocess entirely.
- [ ] HTML/SVG/template rendering escapes untrusted data (no raw `innerHTML`, `dangerouslySetInnerHTML`, `|safe`, or `mark_safe` on user input).
- [ ] XML parsers disable external entities (XXE) where untrusted XML is accepted.
- [ ] File paths validate/canonicalize against allowed root directory (prevent path traversal `../`).
- [ ] Outbound URLs supplied by users are validated against private IP/metadata ranges (prevent SSRF, e.g., `169.254.169.254`).

## 4. Secrets, Supply Chain & Data Exposure
- [ ] Zero hardcoded API keys, tokens, private keys, DB passwords, or `.env` files committed to git.
- [ ] Secret comparison uses constant-time equality (`hmac.compare_digest` / `crypto.timingSafeEqual`).
- [ ] Error responses and logs never expose stack traces, SQL queries, passwords, bearer tokens, cookies, or PII.
- [ ] Dependencies are locked (lockfile committed) and scanned in CI; untrusted archives/pickles are not deserialized (`pickle.loads`, `yaml.load` without SafeLoader).

## 5. Abuse Protection, Transport & Headers
- [ ] Rate limiting applied to auth, password reset, OTP, search, and expensive/AI endpoints.
- [ ] Request body size, upload file size, and file type allow-list are strictly enforced.
- [ ] CORS specifies explicit origins (never `*` combined with `credentials: true`).
- [ ] Security headers configured where serving web content (`Content-Security-Policy`, `X-Content-Type-Options: nosniff`, `Referrer-Policy`, `Strict-Transport-Security`).
- [ ] CSRF protection present for cookie-authenticated state-changing requests.
