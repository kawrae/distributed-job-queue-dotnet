# Security and deployment

## Shared demo

Demo mode deliberately allows visitors to submit sample jobs and inspect all jobs, payloads, errors and downloads. Never submit personal information, credentials or confidential data. Manual retry and bulk deletion require the Admin role. Automatic retries and retention run without admin interaction. Rate and capacity limits bound abuse but do not guarantee availability or fairness between visitors.

Docker Compose is a local development stack. Its published port binds to localhost. The example database password is public and must never be reused for deployment. PostgreSQL and Redis have no published host ports.

## Private deployment

Set `Demo__Enabled=false` to require an admin session for every job and worker endpoint. All admins have full workspace access. Public endpoints serve the login page, session/antiforgery information, demo configuration and health checks. There is no public registration. Create accounts through `scripts/Set-Admin.ps1`, which invokes the operator-only `--create-admin` command. The explicit `--reset-admin-password` command supports recovery. Neither command starts an HTTP server. Credentials are passed through temporary environment variables; restrict process/container inspection to trusted operators.

Identity hashes and salts passwords. Sessions use HttpOnly, SameSite=Strict cookies with a fixed 30-minute lifetime. Production adds Secure and the `__Host-` cookie prefix; authentication routes reject plain HTTP. Every authenticated mutation and login/logout request requires ASP.NET Core antiforgery validation. Password changes and signing out update the Identity security stamp, checked on every authenticated request to revoke all existing sessions. Five failed passwords lock an account for 15 minutes. Login and password-change requests share a per-process ten-per-minute limit. A distributed edge limit is recommended across replicas. Account lockout is stored in PostgreSQL.

Use `ASPNETCORE_ENVIRONMENT=Production` for public hosting. Terminate HTTPS at a trusted reverse proxy or Kestrel. When terminating at a proxy, set `Security__TrustedProxies__0` (and further numbered entries) to its actual IP address. Only these proxies may supply `X-Forwarded-Proto`; there is no trust-all setting. Restrict direct backend access. Enforce HTTPS redirects and request limits at the edge; the app emits HSTS on HTTPS responses. Development mode permits local HTTP and is only used by the localhost-bound Compose stack.

Set `Security__KeyPath` to a persistent directory, writable only by the API identity. Compose uses the `api-keys` volume, owned by its non-root app user. All replicas must share the key ring and application name. Restrict backups and encrypt the volume at rest: the file-backed ring is not application-encrypted. Losing it invalidates sessions. Protect the database, which contains password hashes and account/role records, to the same standard.

Before handling real customer data:

- Implement user or tenant ownership and authorization on list, get, download, retry and delete operations, and scope idempotency keys to that owner.
- Replace development database credentials, restrict database and Redis network access, and configure encrypted transport when traffic crosses an untrusted network.
- Separate schema migration credentials from runtime credentials for a hardened deployment; this demo applies Identity migrations and creates queue tables at startup, so its runtime account currently requires DDL privileges.
- Review handler logging and error messages for sensitive data. The echo handler logs submitted payloads.
- Add monitoring, backup/restore procedures and deployment-specific resource limits. Verify handler side effects remain safe under repeated execution.

The repository provides a portfolio demonstration and a protected single-workspace API. Individual visitor ownership and tenant isolation are not implemented. MFA and external SSO are not configured; require MFA through an identity provider before using this as an internet-facing administration system for sensitive data. Security headers and CSV escaping are defense in depth; downloaded demo files should contain sample data.

## Reporting

Report vulnerabilities privately to the repository owner. Do not include live credentials or personal data in public issues. CI audits NuGet dependencies and Dependabot checks package, action and container updates.
