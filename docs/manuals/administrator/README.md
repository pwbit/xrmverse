# Administrator manual

[← Manuals](../README.md)

## Introduction

This manual is for the people who install xrmverse Core on their own infrastructure and keep it running: they create
organizations, choose the database and the identity provider, give people access, import the applications and watch the
server day after day. It assumes you know Docker and the basics of a database server, and explains, step by step, what is
specific to xrmverse.

The manual follows the life of an installation. Read [Your first installation](#your-first-installation) below, then the
pages of the part you need.

| Part | When you need it | Content |
|---|---|---|
| Install | Once, then at every upgrade | The server, the CLI, the Microsoft SDK when an organization uses it, SQL Server or PostgreSQL, several organizations, configuration keys |
| Identity and security | When people and services get access | Entra ID or the local identity provider, roles and business units, field security, auditing |
| Run the platform | Every day | The web admin, the CLI, health and monitoring, mailboxes and queues, currencies, duplicate detection |
| Bring data in | Once, when you move from Dataverse | The one-off migration of an application and its data |

### Compared with Dataverse

| Topic | Dataverse | xrmverse Core |
|---|---|---|
| Where it runs | Microsoft's cloud | Your servers, a private data center or the cloud you choose |
| Who upgrades it | Microsoft | You, with `xrmd server upgrade` |
| Database | Managed, no direct access | Your SQL Server or PostgreSQL, with direct access for backup and monitoring |
| Administration | Power Platform admin center | The web admin (`/manage`) and the `xrmd` CLI |
| Identity | Entra ID | Entra ID, or the local identity provider with no cloud service |

## How an installation is made

```mermaid
flowchart LR
  CLI[xrmd CLI<br/>your laptop or a CI agent] -- Admin API --> H
  subgraph S[Your server]
    H[xrmd host<br/>one container per organization]
    DB[(SQL Server or PostgreSQL<br/>one database per organization)]
    F[(File and image store)]
    H --> DB
    H --> F
  end
  U[Users<br/>apps in the browser] --> H
  A[Administrators<br/>web admin /manage] --> H
  I[Entra ID or the<br/>local identity provider] -.sign-in.-> H
```

| Component | What it is | Where it is described |
|---|---|---|
| `xrmd` CLI | The command line that installs, upgrades and manages the server and its organizations | [CLI `xrmd`](cli.md) |
| Organization | One environment: one database, one `xrmd` process, its own users, data and solutions | [Multiple organizations](multiple-organizations.md) |
| Database | SQL Server (Express by default) or PostgreSQL 16 or later | [SQL Server editions](sql-server-editions.md), [PostgreSQL organizations](postgresql.md) |
| Identity | Entra ID, or the server's own local identity provider | [Installing xrmverse](install.md), [Local identity provider](local-idp.md) |
| Web admin | The administration pages at `/manage` | [Web admin](web-admin.md) |

## Your first installation

The order is always the same, for every organization and every application (see
[Deployment lifecycle](../../architecture.md#deployment-lifecycle-of-an-application)): create the organization, import the
default solution if there is one, then the application's own solution. Nothing is customized by hand in between.

| Step | What you do | Command or page |
|---|---|---|
| 1. Install the CLI | Download it from the release, check the checksum, put it on the PATH | [Installing xrmverse](install.md#2-install-the-cli) |
| 2. Create the server | Choose the database, the identity provider, the host names and the first organization | `xrmd server init`, then `xrmd server up` |
| 3. Check it | The health endpoint answers `ok`, `xrmd server doctor` shows no problem | [Observability](observability.md) |
| 4. Sign in to the web admin | Open `/manage` as the seeded administrator | [Web admin](web-admin.md#signing-in) |
| 5. Give people access | Create or sync the users, give them security roles and business units | [Security](security.md) |
| 6. Import the application | Import its solution (and run its setup step, if it has one) | `xrmd solution import`, [Solutions](../developer/solutions.md) |
| 7. Plan the backups | Back up every organization, its database and its files | [CLI `xrmd`](cli.md), [PostgreSQL organizations](postgresql.md#backup-and-restore) |

### What you see at each step

The screenshots come from a sample organization with invented data, made by the scripts in `eng/manuals/`.

After step 4, the **Environment** page of the web admin shows the health, the version and the schema of the organization.

![The Environment page of the web admin](images/manage-environment.png)

At step 5, **Users** lists the people of the organization and **Security roles** the roles you give them.

![The Users page](images/manage-users.png)

![The Security roles page](images/manage-security-roles.png)

At step 6, **Solutions** lists the imported solutions, and **Tables** shows what each one brought: columns, relationships,
views and forms, with the switches for auditing, change tracking and duplicate detection.

![The Solutions page with the sample application imported](images/manage-solutions.png)

![A table in the Tables page](images/manage-table.png)

Once the application runs, **Audit** turns auditing on for the organization and searches the audit log
(see [Auditing](auditing.md)).

![The Audit page](images/manage-audit.png)

## Contents

**Install**

| Page | What it covers |
|---|---|
| [Installing xrmverse](install.md) | Production install from a release: requirements, host names on 443, certificates, your own reverse proxy, offline install, upgrade |
| [Getting started](getting-started.md) | Quick start with Docker, the repository compose file, development tokens, notes (SDK clients, Apple Silicon) |
| [Deploy to Azure](deploy-to-azure.md) | One-click ARM template for one VM from the xrmd image in a community Compute Gallery (preview) |
| [Installing the Microsoft SDK](microsoft-sdk.md) | Bring your own SDK: `xrmd sdk install`, what needs it and what does not |
| [SQL Server editions](sql-server-editions.md) | Express by default, `MSSQL_PID`, licensing |
| [PostgreSQL organizations](postgresql.md) | Organizations on PostgreSQL 16 or later: `server init --database postgresql`, your own server, backup and restore, text comparison and sorting, known limits |
| [Multiple organizations](multiple-organizations.md) | Several organizations on one SQL Server: one database and one `xrmd` process each |
| [Configuration](configuration.md) | Configuration keys and environment variables of `xrmd` |

**Identity and security**

| Page | What it covers |
|---|---|
| [Local identity provider](local-idp.md) | Sign-in without Entra: `server init --auth local`, users and TOTP, service clients, Web API clients with MSAL, HTTPS and proxy, keys and backups, limits, no `pac` |
| [Security](security.md) | Roles, privileges and depth, business units, teams, sharing, hierarchy security, access teams |
| [Field-level security](field-security.md) | Secured columns, field security profiles, field sharing, known limits |
| [Auditing](auditing.md) | The `audit` table, switches, audit messages, retention, known limits |

**Run the platform**

| Page | What it covers |
|---|---|
| [Web admin](web-admin.md) | The `/manage` UI: who can use it, sections, sign-in, look and feel, the view and form designers, deleting a solution, development loop |
| [CLI `xrmd`](cli.md) | Install, command groups, server setup, profiles, exit codes, backups, publishers and the prefix rule, schema files, every command group |
| [Observability](observability.md) | Health checks, Prometheus metrics, OTLP tracing, `xrmd logs` |
| [Email and queues](email-and-queues.md) | Queues and queue items, mailboxes, outgoing and incoming email: the messages, default queues, privacy, security, sync and correlation, the `xrmd queue` and `xrmd mailbox` commands, contact center use, what is not yet verified |
| [Currencies](currencies.md) | Base currency, currencies and rates, `exchangerate` and `_base` columns, precision and formatting, `RetrieveExchangeRate`, known limits |
| [Duplicate detection](duplicate-detection.md) | The three switches, rules and their conditions, publishing, the `SuppressDuplicateDetection` check and its `0x80040333` / 412 error, `RetrieveDuplicates`, `BulkDetectDuplicates`, known limits |
| [SQL endpoint (removed)](sql-endpoint.md) | What happened to the read-only SQL (TDS) endpoint, and what to use instead |

**Bring data in**

| Page | What it covers |
|---|---|
| [Migrating from Dataverse](migration.md) | One-off migration of an application and its data into xrmverse: export, the encrypted package, import, verification, `xrmd migrate run`, `activate` and the MCP tools |

## Known limits

The limits of each feature are at the end of its page; the full list, with the outlook of each entry, is in
[Known issues and limitations](../../known-issues.md).

## See also

- [User manual](../user/README.md)
- [Developer manual](../developer/README.md)
- [Architecture](../../architecture.md)
