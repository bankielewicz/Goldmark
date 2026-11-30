# Goldmark CMDB

> **Status: under development. Not for production use.**
> Slices 1–5 of the MVP: an HTTPS host with health endpoints, a Docker Compose
> deployment with SQL Server 2025 Express or an existing SQL Server 2025, a Windows
> service with Windows authentication to SQL Server, the
> baseline database schema with separate migration and runtime logins, audited
> on every start, a web UI for first-run setup, sign-in with two-factor
> authentication, invitations, user roles and the audit log (filters, CSV
> export, retention), and the first CMDB features: the built-in CI types,
> creating, editing, retiring and restoring CIs by hand, search by name and each
> CI's page. Collectors, relationships, history and impact come later.

Goldmark (a working codename) is a planned self-hosted configuration
management database (CMDB) for Windows- and VMware-heavy IT estates:

- automatic, read-only collection from vCenter, Windows (CIM), Active
  Directory and SQL Server, reconciled into one CI per real-world thing;
- typed relationships with redundancy-aware impact analysis;
- point-in-time history of every CI and relationship;
- a versioned API and webhooks for downstream tools.

The product requirements are in [docs/PRD.md](docs/PRD.md) (a draft).
Approved scope, technical decisions and deviations from the PRD are in
[docs/DECISIONS.md](docs/DECISIONS.md). Build status, the slice plan and working
rules for contributors are in [docs/HANDOFF.md](docs/HANDOFF.md).

## Run it with Docker Compose

Requirements: Docker Engine 25+ with Compose v2.24+, on x64 (SQL Server has no
ARM64 image), and about 4 GB of free RAM.

```sh
cp deploy/.env.example deploy/.env
chmod 600 deploy/.env
# Edit deploy/.env and fill in every REQUIRED value (there are no defaults):
#   SQLSERVER_ACCEPT_EULA=Y   (accepts the SQL Server Express license terms)
#   SQLSERVER_SA_PASSWORD=... (e.g. from: openssl rand -base64 30)
# Goldmark's own database logins are generated on the first start.
docker compose -f deploy/docker-compose.yml up -d --build
```

The first start takes a few minutes (image build, SQL Server initialization).
Then open <https://localhost:8443/>. Your browser will warn about the
self-signed certificate that Goldmark generated for this installation; see
[docs/ops/tls-certificates.md](docs/ops/tls-certificates.md) to trust it or
replace it with your own.

Until Goldmark is set up, the sign-in page links to first-run setup, which asks
for a setup token. The app logs a new one each time it starts, until setup is
complete; enter the newest:

```sh
docker compose -f deploy/docker-compose.yml logs app | grep "Setup token"
```

Setup then creates the first administrator account, with two-factor
authentication through an authenticator app and a set of recovery codes.

| URL | Meaning |
|---|---|
| `https://localhost:8443/health/live` | `Healthy` when the app process is serving requests |
| `https://localhost:8443/health/ready` | `Healthy` when the app can query its database and the schema version matches this build, otherwise `503 Unhealthy` |

What starts:

| Service | Purpose |
|---|---|
| `sql-volume-init` | One-shot: prepares the SQL Server TLS volumes (no network, `CAP_CHOWN` only) |
| `sqlserver` | SQL Server 2025 **Express**, internal network only, encryption required (TDS 8 strict). Its healthcheck signs in with a CONNECT-only login, not `sa` |
| `db-init` | One-shot, on every start: audits the SQL Server instance and both logins (the principal audit), creates the `Goldmark` database, the least-privilege runtime login and the migration login (`db_owner` of that database only) with generated names and passwords, then applies the schema migrations as the migration login. On the first start it signs in as `sa`, creates Goldmark's own administrator login and **disables `sa`**; later starts sign in as that administrator. It refuses, changing nothing, if the audit finds a problem or if a login or user already exists and was not created by Goldmark (see `GOLDMARK_DB_ADOPT_EXISTING_LOGIN`) |
| `app` | Goldmark (HTTPS on port 8443), non-root, read-only root filesystem. Holds only the runtime login, read from a credential file: DML on Goldmark's tables, no DDL, no UPDATE or DELETE on the audit log (old entries go only through the retention procedure, DEC-041) |

Stop with `docker compose -f deploy/docker-compose.yml down`. Add `-v` to also
delete all data, including the database, certificates and generated credentials.

The generated credentials live in Docker volumes
([docs/ops/database-credentials.md](docs/ops/database-credentials.md)). Keep
`SQLSERVER_SA_PASSWORD` in `deploy/.env` (the SQL Server image needs it on every
start) and back up the `goldmark-db-admin` volume: if it is lost, follow
[docs/ops/database-recovery.md](docs/ops/database-recovery.md). Back up the
`goldmark-keys` volume too, and restore it together with the database: it holds
the keys that encrypt sign-in cookies and every user's authenticator secret.
Without it, everyone signs in again and authenticator codes stop working until
each person signs in with a recovery code and sets up the app again.

An administrator resets a forgotten password from Users & roles: the person gets a
link and a separate code and proves their authenticator to finish; ticking "Also
reset two-factor" covers a person who also lost their authenticator. Signed-in
people change their own password from the account menu (DEC-042).

Keep at least two administrators. A new invitation, and a reset of both password and
two-factor, then need a second administrator's approval: the one who asks gets the
link, the one who approves gets the code, so no single administrator holds both.
Goldmark sends no email, so tell the other administrator yourself when you ask; a
request ends if nobody approves it within the link lifetime (24 hours by default).
With only one administrator, they get both values at once.

Keep an emergency administrator too, as Microsoft advises for its own cloud: an Admin
account not tied to one person (for example `emergency.admin`), whose password and
recovery codes are written down and kept in a safe, used only when no other Admin can
sign in. Every sign-in shows in the audit log, so check it there, and every 90 days
check that the account still signs in.

If no administrator can sign in at all, set two values in `deploy/.env` and restart the
app: `GOLDMARK_RECOVER_ADMIN`, the username of an enabled Admin, and
`GOLDMARK_RECOVER_CODE`, a code you choose (12 to 64 letters and digits; spaces and
hyphens are ignored).

```sh
docker compose -f deploy/docker-compose.yml up -d app
docker compose -f deploy/docker-compose.yml logs app | grep RecoveryLink
```

The app log then shows, once, a link path for that Admin; the code is never logged, so
reading the log alone is not enough. Within an hour, open the path on Goldmark's address
in a browser, enter your code, and set a new password and authenticator; that ends every
session of theirs. Nothing changes on the account until then. While the setting is set,
each start prints a new link and the previous one stops working. Once the Admin can sign
in, empty both values and restart: every start ends any unused recovery link, so the
link printed before stops working. An Admin whom another administrator locked stays locked: name another Admin. The
reset is recorded in the audit log (DEC-042).

The audit log keeps each entry for 365 days by default
(`GOLDMARK_AUDIT_RETENTION_DAYS`: 365 to 36500, or 0 to keep entries
indefinitely). `db-init` writes the period to the database on every start, and the
app deletes older entries once a day through a procedure that can never delete
anything younger than 365 days; each deletion is itself recorded in the log
(DEC-041). To change the period, set it in `deploy/.env` and run `docker compose up`
again; setting it on the app does nothing. An entry's IP address is the one that
connected to Goldmark: behind a reverse proxy, every entry shows the proxy's address
until trusted proxies can be configured (#31).

Configuration items (slice 5, DEC-044): Admins and Editors create a CI from
**Search** (New CI) and edit, retire or restore it on its page; everyone signed in
can search and read every CI. Retired CIs stay, hidden from search unless "Show
retired" is on. Links to a CI (`/ci/{id}`) and to a search (`/search?q=…`) are a
stable contract: [docs/integration/deep-links.md](docs/integration/deep-links.md).
Goldmark ships the CI types of the PRD (§9.3) with the few attributes it names;
until the Types & attributes screen (slice 5b), an Admin adds custom attributes
only through the API (`POST /api/v1/types/{type}/attributes`, signed in from a
browser, since API tokens come in slice 8). A number attribute keeps every digit
of a .NET `decimal` (28 to 29 significant digits, up to ±79,228,162,514,264,337,593,543,950,335):
the API returns it as a decimal string (`"1125899906842624"`, `"0.1"`) and accepts a
JSON number or a decimal string; a number it can't keep exactly is refused
(`TooPrecise`, `NumberOutOfRange`), never rounded (DEC-044 item 12).

Without the required values, Compose refuses to start and names the missing
variable. Every variable is documented in
[deploy/.env.example](deploy/.env.example). Backups are not covered yet (US-60, slice 24).

### With an existing SQL Server

To use a SQL Server 2025 instance you already run, fill in the "Existing SQL
Server" section of `deploy/.env` (host, a dedicated administrator login with
CONTROL SERVER, never `sa`, and the server certificate) and use the other
Compose file:

```sh
docker compose -f deploy/docker-compose.external-sql.yml up -d --build
```

A DBA can also create the database and both logins in advance
(`GOLDMARK_DB_BOOTSTRAP_MODE=Existing`); `db-init` then creates nothing. On a
shared server, `db-init` refuses findings such as `guest` access to other
databases until they are fixed or accepted by ID. Details, the DBA script and
every finding: [docs/ops/external-sql-server.md](docs/ops/external-sql-server.md).

## Run it as a Windows service

On Windows Server 2022 or 2025, against SQL Server 2025 on the same server or another: unpack
`goldmark-win-x64.zip` (built by `deploy/windows/New-GoldmarkZip.ps1`) and run `.\Install-Goldmark.ps1` in an
elevated PowerShell. It asks for what it needs (or takes parameters), creates the service under a gMSA, a domain
user or, for a local SQL Server, `NT SERVICE\Goldmark`, sets up the database with Windows authentication as you,
and starts it. SQL Server must present a certificate Goldmark can check (a trusted CA, or one you pin). The
choices, upgrades, `Rotate-GoldmarkCredentials.ps1`, backups and the gMSA check:
[docs/ops/windows-service.md](docs/ops/windows-service.md).

## Develop

Pinned toolchain (CI and the Dockerfile use exactly these):

| Tool | Version | Pinned in |
|---|---|---|
| .NET SDK | 10.0.404 | `global.json` (and the Dockerfile's SDK image: `tests/toolchain/check-sdk-pins.sh`) |
| Node.js | 24.21.0 | `.node-version`, `web/package.json` `engines` |
| pnpm | 11.28.5 | `web/package.json` `packageManager` (enable with `corepack enable pnpm`) |

### Back end

```sh
dotnet restore Goldmark.slnx --locked-mode
dotnet build Goldmark.slnx -c Release
dotnet test --project tests/Goldmark.Api.Tests -c Release              # in-process, no Docker
dotnet test --project tests/Goldmark.Api.IntegrationTests -c Release   # needs Docker (SQL Server 2025)
dotnet format Goldmark.slnx --verify-no-changes   # lint / format check
```

The integration tests start one SQL Server 2025 container (the image pinned in
`deploy/docker-compose.yml`, with the same TLS entrypoint) and remove it
afterwards; the first run pulls about 1.5 GB.

The CI list, search and detail have a performance check on 25,000 synthetic CIs
(NFR-PERF-2; DEC-044): it runs only on request, from the **Performance** workflow's
"Run workflow" in GitHub Actions (the p95 figures are in the job summary), or
locally with `GOLDMARK_PERF=1 dotnet test --project tests/Goldmark.Api.IntegrationTests -c Release --filter-class Goldmark.Api.IntegrationTests.PerformanceTests`.

### Database migrations

Schema changes are forward-only T-SQL scripts in `db/migrations/`
(`NNNN_lower_snake.sql`), embedded in the API and applied by the `migrate`
command in `db-init` (DbUp, one transaction per script). **Never edit a
merged script**: add a new one and record its hash, which CI checks:

```sh
sha256sum db/migrations/NNNN_lower_snake.sql >> db/migrations.sha256
db/check-migrations.sh origin/main
```

The app's readiness turns `503` until the database has exactly the schema
version the build expects.

To run the API locally (`dotnet run --project src/Goldmark.Api`), give it a
database password, e.g. `dotnet user-secrets --project src/Goldmark.Api set
Goldmark:Database:Password '<password>'`. Without a reachable SQL Server it
still starts; `/health/ready` reports `Unhealthy`. In Development it writes
its certificate to `src/Goldmark.Api/.goldmark/tls/` (git-ignored). Build the
web app first (below) and copy `web/dist/*` to `src/Goldmark.Api/wwwroot/` to
serve the UI from the API.

### Front end

```sh
cd web
node scripts/check-dependency-policy.mjs   # dependency policy (no install needed)
pnpm install --frozen-lockfile
pnpm run lint && pnpm run typecheck && pnpm run format:check
pnpm run build && pnpm test
```

### End-to-end smoke test

`tests/smoke/compose-smoke.sh` starts the real Compose stack with generated
secrets on port 18443, checks HTTPS, health (including readiness failure and
recovery when SQL Server stops), the UI, security headers, first-run setup and
sign-in, SQL Server Express, least privilege and logs, runs the browser test,
and tears everything down.

```sh
GOLDMARK_E2E_CHANNEL=chrome tests/smoke/compose-smoke.sh
# or: GOLDMARK_E2E_CHROMIUM=/path/to/chromium tests/smoke/compose-smoke.sh
```

### Changing dependencies

Dependencies are deliberately few and locked. Add one only when a slice uses
it, and ask first if the PRD did not anticipate it.

- **npm:** add the package to `web/dependency-allowlist.json` with a
  justification, then `pnpm add --save-exact <name>`. pnpm refuses versions
  published less than 7 days ago and never runs install scripts. Commit
  `package.json`, `pnpm-lock.yaml` and the allow-list together; CI rejects
  anything not on the allow-list and any SSR/RSC package. To force a transitive
  package to a patched version until its dependents move on, list it under
  `overrides` in the allow-list (exact version, why, and when to remove it) and
  in `pnpm-workspace.yaml`'s `overrides`, then `pnpm install` (DEC-011). An
  advisory with no fix yet that only reaches tooling can be skipped by the audit:
  list it under `auditIgnores` (package, exact version, why, when to remove it,
  and a `reviewBy` date at most 30 days away) and, by hand, in
  `pnpm-workspace.yaml`'s `auditConfig.ignoreGhsas`; don't use
  `pnpm audit --ignore`, which rewrites that file. Past the date, the policy check
  and CI fail until the advisory is re-checked; the image build doesn't (DEC-011).
  After any update, `pnpm run policy:dedupe` must pass: it fails when pnpm could
  merge two versions of a package into one, and `pnpm dedupe` removes the older
  versions an update (Dependabot's included) can leave behind. Versions that
  dependents need side by side stay, so a pass doesn't mean one version of
  everything (DEC-011).
- **NuGet:** add a `PackageVersion` to `Directory.Packages.props` and a
  versionless `PackageReference` to the project, then
  `dotnet restore Goldmark.slnx -p:RestoreLockedMode=false --force-evaluate`, and
  `dotnet restore tests/sql-gate/fixture -p:RestoreLockedMode=false --force-evaluate`
  (that fixture references the API but isn't in the solution; then run
  `tests/sql-gate/check-sql-gate.sh`). Commit the updated `packages.lock.json` files. Restore fails on any package
  with a known vulnerability, or without a valid nuget.org signature.

## Repository layout

```
src/Goldmark.Api/        ASP.NET Core host: HTTPS, health, logging, SPA hosting, sign-in and users, audit trail, CIs and their types, container commands
db/migrations/            forward-only schema migrations (DbUp) and their hash manifest
tests/Goldmark.Api.Tests/ in-process tests (xUnit v3)
tests/Goldmark.Api.IntegrationTests/ tests against a real SQL Server 2025 container
tests/smoke/              Compose smoke test (real containers + browser)
tests/windows/            Windows service smoke test, SQL Server Express and test-certificate setup (CI)
tests/sql-gate/           proves non-constant SQL to DbSession fails the build (NFR-SEC-3)
tools/common-passwords/   rebuilds the bundled common-password list from its pinned source
tools/openapi/            the OpenAPI document's update script, response validator and breaking-change check
spec/openapi/             v1.json, the API's OpenAPI 3.1 document, and the accepted breaking changes
web/                      React + TypeScript + Vite SPA, browser-only; dependency policy
deploy/                   docker-compose.yml (bundled SQL Server), docker-compose.external-sql.yml,
                          .env.example, SQL Server scripts; windows/: the service installer, uninstall,
                          rotation and zip scripts
docs/                     PRD, decisions, design system and screens, operations, security and integration notes
```

Other projects from the PRD's proposed layout (`Goldmark.Core`, `.Data`,
`.Jobs`, `.Contracts`, `collectors/`, the rest of `spec/`) are added by the
slices that need them.

## Security

See [SECURITY.md](SECURITY.md) to report a vulnerability, and
[docs/security/endpoint-access.md](docs/security/endpoint-access.md) for
endpoint access policies.

## Licensing

No license has been granted yet. The licensing decision is pending.
