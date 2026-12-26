# xrmverse

> *Build with any AI. Run on your own infrastructure. Own your applications and your data.*
>
> xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. Microsoft, Dataverse, Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies.

![xrmverse — Build with any AI. Run on your own infrastructure. Own your applications and your data.](docs/images/xrmverse-logo-dark-bg-1200.png)

**An open-source, self-hosted enterprise application platform for the AI era.**

AI can write business applications quickly; putting them into production still needs identity, permissions, data, hosting, auditing and maintenance. xrmverse is evolving into the platform that brings AI-built business applications into a governed environment you control, with the coding agent of your choice. Its foundation is **xrmverse Core**, available today: a self-hosted data and application platform, open source under Apache 2.0, that also speaks Dataverse's language so what you already built there can come in. The **xrmverse App Runtime** is the next step and is being designed: it is not available yet.

**[Quick Start](#quick-start)** · **[Try a local demo](#try-a-local-demo)** · **[Download v0.2.0](https://github.com/pwbit/xrmverse/releases/tag/v0.2.0)** · **[Manuals](docs/manuals/README.md)** · **[Compatibility](docs/dataverse-comparison.md)** · **[Known limits](docs/known-issues.md)**

Compatibility with Dataverse has a defined scope: supported clients, plug-ins and solution components are described in the documentation; this is not a guarantee that every Dataverse application runs unchanged. Microsoft first-party Dynamics 365 solutions are not supported, and licensed Dynamics 365 applications are not migrated by xrmverse. Power Automate, canvas apps, Copilot in Power Apps and Power Pages are not replacements provided by xrmverse.

## Quick Start

For a local evaluation, you need Docker Engine/Desktop with Compose v2 and the **released `xrmd` CLI** for your machine. The server image is Linux x86-64; Apple Silicon uses emulation. Download the matching CLI archive from [v0.2.0](https://github.com/pwbit/xrmverse/releases/tag/v0.2.0), verify it against that release's `SHA256SUMS`, extract it and put `xrmd` on your PATH. See [installation and checksum instructions](docs/manuals/administrator/install.md#2-install-the-cli). NuGet.org, Homebrew and winget installation are not available yet.

The public CLI binaries are attached to the [releases of this repository](https://github.com/pwbit/xrmverse/releases) (releases up to 0.1.10 are in `pwbit/xrmverse-releases`). The matching server image, **`ghcr.io/pwbit/xrmd:0.2.0`**, is public and can be pulled without a GHCR login:

```bash
docker pull ghcr.io/pwbit/xrmd:0.2.0
xrmd server init --dir ./xrmd-server
xrmd sdk install --dir ./xrmd-server
xrmd server up --dir ./xrmd-server
curl --fail http://localhost:5001/healthz
```

`init` asks you to accept SQL Server's license terms; `sdk install` asks for Microsoft's SDK terms. Accept only after reading them; both default to no. The Microsoft SDK is installed by you and is not shipped in xrmverse. If `init` already installed it, the separate SDK step is unnecessary. SQL Server Express is the default; the server still needs Internet access to fetch third-party dependencies. For an offline image download, use the public server archive and checksum described in [Offline install](docs/manuals/administrator/install.md#9-offline-install); checksums detect corruption, not release authenticity.

Expected result: `/healthz` returns `ok`. This is development authentication for evaluation on your machine; use [Installing xrmverse](docs/manuals/administrator/install.md) for production identity, TLS and backups. For a source build or troubleshooting, see [Getting started](docs/manuals/administrator/getting-started.md).

## Try a local demo

After the Quick Start:

1. Open `http://localhost:5001/manage`. Sign in with the `AUTH_DEV_SIGNING_KEY` from your local `xrmd-server/.env`, the seeded administrator object id `00000000-0000-0000-0000-000000000001` and a display name. Keep the signing key private. See [web admin sign-in](docs/manuals/administrator/web-admin.md#signing-in).
2. Browse **Tables** and **Solutions** to inspect the organization. For an app demo, import a solution you own that includes an app, its forms and views, then open `http://localhost:5001/apps`. A fresh organization is not a preloaded sample app. See [Model-driven apps](docs/manuals/developer/model-driven-apps.md).
3. To evaluate a migration, follow the separate [migration guide](docs/manuals/administrator/migration.md) with a licensed source environment and test data. Migration is not part of this local walkthrough.

This is a guided local demo; no hosted demo or video is linked here. Share reproducible feedback through [GitHub Issues](https://github.com/pwbit/xrmverse/issues), following the [contribution guide](CONTRIBUTING.md). Report security vulnerabilities through [SECURITY.md](SECURITY.md).

## Project status

**Status as of December 26, 2026**: phases 1 (MVP), 2 (platform), 3 (extensibility and UI) and 4 (email and queues) are complete, the last item of phase 2 being PostgreSQL organizations with every feature of SQL Server ones and the last item of phase 3 the workflow studio (3.7); SDK independence is done: S.1 to S.4, so an organization created with `--sdk-free` uses the xrmverse SDK, never loads the Microsoft SDK and is extended with native plug-ins and webhooks, while new organizations keep the Microsoft SDK by default; the migration from Dataverse is done (M1–M6) and accepted on a real Dataverse environment; the latest public binary release is [`v0.2.0`](https://github.com/pwbit/xrmverse/releases/tag/v0.2.0). The roadmap below describes the source tree, which can be ahead of those binaries.

This page is the entry point: what xrmverse is, why it exists and where it is going. Everything else is in the [documentation](#documentation), one page per topic.

To try it, start with [Getting started](docs/manuals/administrator/getting-started.md).

## What xrmverse is

| | xrmverse Core | xrmverse App Runtime |
|---|---|---|
| **What** | The self-hosted data and application platform: tables and metadata, security, Web API, plug-ins, workflows, solutions, model-driven apps, the `xrmd` CLI and a built-in MCP server | A governed runtime for applications generated by coding agents: publishing, identity, permissions, versions and audit on your infrastructure |
| **State** | Available: open source (Apache 2.0), released as `xrmd` | Being designed: a direction, not a product; no release and no date |
| **Dataverse** | Accepts what comes from Dataverse, within the [documented scope](docs/dataverse-comparison.md) | Not a requirement |

xrmverse Core is a server you install **on your own servers**, on premises or in the cloud you choose. Within the [documented compatibility scope](docs/dataverse-comparison.md):
- code built on the Web API (OData v4) connects with an OAuth token from Entra or the [local identity provider](docs/manuals/administrator/local-idp.md); the SOAP organization service is not served, so `ServiceClient`, `CrmServiceClient` and tools built on them do not connect (see [SOAP organization service](docs/manuals/administrator/microsoft-sdk.md#soap-organization-service));
- in an organization on the Microsoft SDK, existing **.NET plugins** run in the same pipeline (PreValidation, PreOperation, PostOperation), with their in-process organization service;
- plug-ins are registered with `xrmd plugin register`, the Web API or MCP, and solutions move with `xrmd solution import/export`: the Plugin Registration Tool and `pac` do not connect;
- **solutions** in the Dataverse format are imported, and kept in git as source.

Underneath are your database, your network and your rules.

**Dataverse is a way in, not the centre.** You can start from scratch and build natively, or bring what you built on Dataverse: solutions, data and clients come in; exporting back to Dataverse is not a goal (see [Philosophy](docs/philosophy.md#dataverse-is-an-input)).

The name comes from **xRM** ("anything Relationship Management"), the term the Dynamics community has long used for the platform behind the CRM, which lives on in `Microsoft.Xrm.Sdk` and in XrmToolBox. The server process and the CLI are called `xrmd`, "the Xrm daemon".

### Three ways to extend

Each organization uses one of two SDKs, chosen when it is created (see [Organizations on the xrmverse SDK](docs/manuals/administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)); the way you extend it follows from that:

| | Organization on the Microsoft SDK (the default) | Organization on the xrmverse SDK (`--sdk-free`) |
|---|---|---|
| **.NET plug-ins and custom workflow activities** (in process, built on the Microsoft SDK, which you install with `xrmd sdk install`) | Registered and run as they come from Dataverse ([Plug-ins](docs/manuals/developer/plugins.md)) | Refused explicitly |
| **Native plug-ins** (in process, built on `Xrmd.Plugins` (Apache 2.0) with no Microsoft DLL; unit-tested with `Xrmd.Plugins.Testing`) | Yes, beside SDK plug-ins on the same steps ([Native plug-ins](docs/manuals/developer/plugins.md#native-plug-ins)) | Yes |
| **Webhooks** (out of process, any language, the `RemoteExecutionContext` as JSON, no Microsoft SDK) | Yes ([Webhooks](docs/manuals/developer/webhooks.md)) | Yes, with the same requests |

Workflows and custom APIs without a plug-in work in both. A native plug-in runs in xrmverse only; use webhooks when the same code must also serve Dataverse.

Webhooks are the only service endpoint: Azure Service Bus and Event Hub endpoints are refused explicitly. `Xrmd.Plugins` and `Xrmd.Plugins.Testing` 1.0.0 are not yet on nuget.org; until they are, [pack them from the source](docs/manuals/developer/plugins.md#write-one).

---

## Why xrmverse

**Build with any AI.** The platform does not choose your coding agent or model. Open contracts, the CLI, the MCP server and [skills for coding agents](docs/manuals/developer/agent-skills.md) let an agent build standard applications; the agents we name are the ones we test with, and "any AI" is a principle of independence, not a certification.

| Benefit | Why it matters |
|---|---|
| **AI-native tools** | Built-in MCP server: agents work on data and schema with the user's security |
| **Apps as text** | `xrmd solution build app.yaml`: tables, forms, views, roles and the app from one definition an agent or a person writes |
| **Schema and workflows as code** | `xrmd apply schema.yaml` and `xrmd workflow apply`: versioned in Git and applied in CI |
| **Complete, cross-platform CLI** | Manage environments, tables, solutions and plug-ins from Windows, macOS and Linux |

**Run on your own infrastructure.** Your servers, your private data center or the cloud you choose; you decide where the data lives and which services you connect.

| Benefit | Why it matters |
|---|---|
| **One-command install** | `xrmd server init` and `up`, on SQL Server or PostgreSQL, with Entra ID or the local identity provider |
| **No mandatory cloud dependency** | With the local identity provider the Core needs no cloud service; AI services or external connectors you add may transfer data |
| **Direct database access** | Backup, restore, monitoring and analysis handled by your DBA with familiar tools |
| **Local dev environments** | A complete environment on a laptop in minutes |

**Own your applications and your data.** Keep the data, keep the source in your own Git, choose where it runs and change supplier.

| Benefit | Why it matters |
|---|---|
| **Data under your control** | The database is yours, with no API toll to reach your own data |
| **Source in your Git** | Solutions, app definitions, schema and workflows as files you keep |
| **Reuse what you built** | Supported plug-ins and solution components, including model-driven apps, come in from Dataverse; check the compatibility guide and test your application first |
| **A UI without Power Apps' limits** | Themes, white-label, kanban, calendar, mobile layouts and wizards on top of the same customizations |

**Predictable economics.** The open-source Core has no royalty per user, per app or per call. The total cost still includes infrastructure, maintenance, AI inference, any external services and support.

Ownership of generated code also depends on the terms of the AI tools you use and on the licenses of the dependencies.

### When Dataverse is still the better choice

xrmverse does not replace Dataverse in every scenario. If you need Power Automate, canvas apps, Copilot in Power Apps or Power Pages, or if you do not want to run your own infrastructure (updates, high availability, security), Dataverse remains the simpler choice.

For a feature-by-feature view, see [xrmverse compared with Dataverse](docs/dataverse-comparison.md); open issues and current limitations are in [Known issues and limitations](docs/known-issues.md).

---

## Roadmap

![xrmverse roadmap](docs/images/xrmverse-roadmap.png)

*Vector version: [images/xrmverse-roadmap.svg](docs/images/xrmverse-roadmap.svg)*

| Phase | Scope | Status |
|---|---|---|
| **1 — MVP** | Web API, metadata, query, plugin pipeline, security, unmanaged solutions, `xrmd` CLI, Admin API, MCP | ✅ complete |
| **2 — Platform** | Web admin, file and image columns, several organizations on one SQL Server, auditing, field security (2.4), custom API definitions (import + execution; authoring is item 3.1, done in lane C), hierarchy security (2.5), access teams (2.16), change tracking (2.13), duplicate detection (2.15), managed solutions (2.6), currencies (2.10), local IdP (2.8), dev container (2.9), PostgreSQL; then activities and notes, calculated columns (2.12a ✅), rollup columns (2.12b ✅), formula columns (2.12c ✅), classic workflows | ✅ complete (in four lanes: **A** core and solutions, ending with PostgreSQL organizations, core 2.7a and the rest 2.7b; **B** security and behavior; **C** install and identity; **D** quality and backlog) |
| **Legal backlog** (plan 10) | Third-party notices and license check, SBOMs, vulnerability gate, `SECURITY.md`, SQL Server edition (Express by default), trademark notice, warning on Microsoft first-party solutions, About page | ✅ complete |
| **3 — Extensibility and UI** | Custom APIs (3.1 authoring ✅, pulled forward into lane C), webhooks (3.2 ✅, pulled forward into lane C; contract 8 only), TDS endpoint (3.3 ✅, removed in S.2r2), elastic tables (3.4 ✅, pulled forward into lane D), model-driven UI-1 (3.5 ✅ complete, UI-1a to UI-1g: app picker, shell, site map, read-only views, forms and standard commands, web resources and the Client API, field and dataset PCF controls, custom commands, then dashboards and charts and the timeline for activities, notes and posts, pulled forward into lane C), visual workflow editor (3.7 ✅: the [workflow studio](docs/manuals/developer/workflow-studio.md), a separate app with its own access, flow canvas plus a code view on the 2.21 YAML); Model-driven apps last (porting, then custom rendering) | ✅ complete (TDS endpoint, custom API authoring, elastic tables, webhooks, model-driven UI-1 (UI-1a to UI-1g), model-driven UI-2 (UI-2a to UI-2g), workflow studio (3.7)) |
| **4 — Email and queues** | Queues, outgoing and incoming email (4.1) | ✅ complete |
| **5 — SaaS offering** | A hosted, resellable offering on PostgreSQL organizations with native plug-ins only (no Microsoft DLL): tenant isolation, provisioning and quotas, per-organization backup, metering and billing, service terms; after phase 4, S.2 and S.4 | ⏳ |
| **6 — Integrations** (last) | SharePoint document integration (6.1) and analytics export (6.2), formerly items 4.2 and 4.3; after phase 5 | ⏳ |
| **Migration from Dataverse** (cross-cutting) | One-off move of an application and its data with the same GUIDs: `xrmd migrate export`, encrypted package, server-side import with verification, `xrmd migrate run`, `activate` and MCP tools, accepted on a real Dataverse trial (M1–M6); table mapping, dry run and archive tables for tables xrmverse lacks (GAP-27); see [Migrating from Dataverse](docs/manuals/administrator/migration.md) | ✅ M1–M6 (accepted on a Dataverse trial), GAP-27 |
| **SDK independence** (cross-cutting) | S.1 bring your own Microsoft SDK (`xrmd sdk install`, no Microsoft DLL in any artifact, see [Installing the Microsoft SDK](docs/manuals/administrator/microsoft-sdk.md)); S.2 then the SDK only at the edges, so that the Web API, web admin, MCP and CLI run with no Microsoft DLL; S.3 extensions without the SDK through webhooks (service endpoints of contract 8); S.4 a native plug-in SDK of our own (`Xrmd.Plugins`, Apache 2.0, with the test kit `Xrmd.Plugins.Testing`) for in-process plug-ins with no Microsoft DLL | ✅ |
| **Cloud flow connector** (X.12) | xrmverse's own custom connector so cloud flows can read and write organization data: row actions and custom APIs with tables and columns picked from the organization (X.12a), and the trigger *When a row is created, updated or deleted* (X.12b); see [Cloud flow connector](docs/manuals/developer/flow-connector.md) | ✅ |
| **Session cookie on navigations from other sites** (X.14) | The web session cookie is `SameSite=Lax`, so a sign-in redirect or a link from another site to a web resource is signed in, as in Dataverse; cross-site writes, frames and scripts still carry no cookie; see [Security](docs/manuals/administrator/security.md#web-session-cookie) | ✅ |
| **Solution source control** (X.13) | `xrmd solution unpack`, `pack`, `diff` and `sync`: a solution kept in git as unpacked XML files in the layout Dataverse's own tools write, compared with an organization (exit 9 on differences, for pipelines) and pulled back from it; see [Solutions](docs/manuals/developer/solutions.md#keeping-a-solution-in-source-control) | ✅ |
| **App definitions** (X.15) | `xrmd solution build app.yaml`: an agent or a person writes one YAML definition (tables, forms, views, roles, app) and gets a standard solution; it extends existing organizations, takes over apps made elsewhere (`solution describe`) and stays in step with changes made in the web admin (`describe --sync`, `app.lock`); see [Solutions](docs/manuals/developer/solutions.md#build-a-solution-from-an-app-definition) | ✅ |
| **Git-connected solutions** (X.17) | Bind a solution to a Git repository with an encrypted credential (X.17a); edit sessions commit every change to a session branch and finish with one pull request, never merged by xrmverse (X.17b); a lock on the solution, cancel back to the main branch with a confirmed plan, a session bar in the web admin and required checks proposed to the repository (X.17c); see [Solutions](docs/manuals/developer/solutions.md#git-connected-solutions) | ✅ |
| **Secret environment variables** (X.18) | Environment variables of type Secret stored encrypted in xrmverse: write-only through the APIs, read back only by administrators or holders of a dedicated privilege through `RetrieveEnvironmentVariableSecretValue`, never exported in solutions, set from the CLI with a hidden prompt; see [Environment variables](docs/manuals/developer/environment-variables.md#secret-variables) | ✅ |
| **Activity rollup** (X.19) | The activities of a record and of the records reached through relationship paths that a solution configures, with the caller's security on every record: the Web API action `xrmverse_RetrieveActivityRollup` (X.19a), and the timeline with an "Include related activities" switch (X.19b); see [Activities](docs/manuals/developer/activities.md#activity-rollup) | ✅ |

---

## Documentation

The documentation is in English and lives in [`docs/`](docs/). It is organized in [three manuals](docs/manuals/README.md), one for each kind of reader, plus a few pages that everybody can read. Every page is written as a manual: an introduction, a comparison with Dataverse, the tasks, then the known limits.

**Concepts**

| Page | What it covers |
|---|---|
| [Philosophy](docs/philosophy.md) | The promise (build with any AI, run on your own infrastructure, own your applications and your data), Core and App Runtime, Dataverse as a way in, one semantics, failing visibly |
| [Architecture](docs/architecture.md) | Core and App Runtime, modules, the path of a request, plug-ins, data and metadata, environments, identity, the UI |
| [xrmverse compared with Dataverse](docs/dataverse-comparison.md) | What is the same, what works differently, what is not in xrmverse |
| [Known issues and limitations](docs/known-issues.md) | Open issues, current limitations and the differences from Dataverse that stay, each with its outlook |

**Manuals**

| Manual | What it covers |
|---|---|
| [User manual](docs/manuals/user/README.md) | For the people who work in the apps: signing in, the app shell, views and forms, related records in side panes, activities and the timeline, email and queues, dashboards, personal settings |
| [Administrator manual](docs/manuals/administrator/README.md) | For the people who install and run xrmverse Core: installation, organizations, databases, identity, security, auditing, the web admin, the CLI, monitoring, email, migration from Dataverse |
| [Developer manual](docs/manuals/developer/README.md) | For the people and coding agents who build on xrmverse Core: the data model and queries, solutions and app definitions, model-driven apps, plug-ins, workflows, custom APIs, webhooks, MCP and agent skills, the Admin API |
| [Step-by-step guides](docs/manuals/guides/README.md) | One scenario from start to finish, command by command: installing a server, building an app with Claude Code |

**Project**

| Page | What it covers |
|---|---|
| [Community launch drafts](docs/community-launch.md) | Proposed launch copy, demo recording plan and feedback paths |


## License

xrmverse is licensed under the [Apache License, Version 2.0](LICENSE). Copyright 2026 Power Builders Italia S.r.l.; see [NOTICE](NOTICE).
The names "xrmverse" and "xrmd" and the logos are trademarks of Power Builders Italia S.r.l. and are not covered by the license: see [Trademarks](TRADEMARKS.md).
Contributions are welcome under the same license, with a DCO sign-off: see [Contributing](CONTRIBUTING.md).

## Legal

- xrmverse is an independent project; see the trademark notice at the top of this page.
- Microsoft first-party solutions are not supported: they depend on components xrmverse does not have. Importing one is not blocked but logs a warning; see [Solutions](docs/manuals/developer/solutions.md).
- The Microsoft SDK is not shipped with xrmverse: you install it yourself, see [Installing the Microsoft SDK](docs/manuals/administrator/microsoft-sdk.md).
- SQL Server runs as the Express edition by default; the Developer edition is not licensed for production. See [SQL Server editions](docs/manuals/administrator/sql-server-editions.md).
- [License](LICENSE) · [Notice](NOTICE) · [Trademarks](TRADEMARKS.md) · [Third-party notices](THIRD_PARTY_NOTICES.md) · [Security policy](SECURITY.md).

---

## Repository layout

| Folder | Content |
|---|---|
| `src/Xrmd.Host` | The `xrmd` server process (ASP.NET Core) |
| `src/Xrmd.Core`, `Xrmd.Abstractions` | The internal `IOrganizationService` and shared contracts |
| `src/Xrmd.WebApi` | OData v4 Web API and the refusal of the removed SOAP route |
| `src/Xrmd.Metadata` | Metadata model and cache, SQL DDL generation |
| `src/Xrmd.Schema` | Schema as code: YAML export, diff and apply |
| `src/Xrmd.Query` | FetchXML, QueryExpression and OData compiled to T-SQL |
| `src/Xrmd.Pipeline` | Plug-in pipeline and async queue |
| `src/Xrmd.Security` | Roles, privileges, business units, teams, sharing, field security |
| `src/Xrmd.Solution` | Solution import and export |
| `src/Xrmd.Files` | File and image columns, blob stores |
| `src/Xrmd.Audit` | Auditing |
| `src/Xrmd.Admin`, `Xrmd.Mcp` | Admin API and MCP server |
| `src/Xrmd.Cli` | The `xrmd` CLI |
| `ui` | Web admin (React, Fluent UI v9) |
| `tests` | Unit, integration (Testcontainers) and acceptance tests |
| `fixtures` | Seed data and test fixtures, with their origin in [`fixtures/README.md`](fixtures/README.md) |
| `docker` | Dockerfile and the repository compose file |
| `eng`, `tools` | License checks, SBOMs and notices, the check that no Microsoft SDK DLL ships, the scripts that make the manuals' screenshots (`eng/manuals`) |
| `packaging` | Homebrew formula |
| `site` | The public website generator for GitHub Pages |
| `docs` | Concept pages, the three manuals (`docs/manuals/`) and images |

## Keeping the documentation aligned

The documentation is part of the product. Every pull request that changes a behaviour (an endpoint, a message, a command, a configuration key, a limit or a deviation from Dataverse) updates the manual page that describes it in the same pull request (and its screenshots, with `eng/manuals/shots.mjs`, when the user interface changes). A pull request that adds, changes, fixes or removes a known issue, a limitation or a difference from Dataverse also updates [Known issues and limitations](docs/known-issues.md) (the entry, its outlook and the date at the top). When a roadmap item is completed, the pull request also updates the [Roadmap](#roadmap) table and the roadmap image (`docs/images/xrmverse-roadmap.svg`, with the `.png` regenerated from it). The short status summary at the top of this page changes only when a phase or lane changes state; items are never listed there. When a page is added or renamed, update the contents table of its manual's README (or the [Documentation](#documentation) table for a concept page).
