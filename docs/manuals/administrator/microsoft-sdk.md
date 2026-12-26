# Installing the Microsoft SDK

[← Administrator manual](README.md)

## Introduction

The Microsoft SDK is the set of assemblies that plug-ins and custom workflow activities are built on. It is not open source,
so **xrmverse does not ship it**: no image, release archive or package contains it. You download it yourself, once, after
accepting Microsoft's license terms ("bring your own SDK"). The `xrmd sdk` commands do the download, check it and record
your acceptance.

| Package | Assemblies taken | Needed for |
|---|---|---|
| `Microsoft.PowerPlatform.Dataverse.Client` **1.2.27** (the only version supported) | `Microsoft.Xrm.Sdk`, `Microsoft.Crm.Sdk.Proxy`, `Microsoft.PowerPlatform.Dataverse.Client`, from `lib/net10.0/` | The server of an organization on the Microsoft SDK: **required**; the CLI: not needed |
| `Microsoft.CrmSdk.Workflow` **9.0.2.60** | `lib/net462/Microsoft.Xrm.Sdk.Workflow.dll` | Only [custom workflow activities](../developer/workflows.md#custom-workflow-activities): optional |

The .NET runtime and the MIT/Apache-licensed packages that xrmverse does ship are not affected.

### Compared with Dataverse

In Dataverse the SDK is part of the service. In xrmverse the server refuses to start without it, and you choose when to
accept its license terms.

## Installing it

```bash
xrmd sdk install --dir ./xrmd-server     # prompts (default: no) with the license URL, then downloads from nuget.org
xrmd sdk status --dir ./xrmd-server      # version, path and acceptance record (-o json)
```

`xrmd server init` offers the same installation ("Install the Microsoft SDK now? [y/N]", default no; without a terminal it
only prints the command to run).

### Options

| Option | Effect |
|---|---|
| `--accept-microsoft-license` | Your explicit acceptance without the prompt; required when stdin is not a terminal (otherwise exit `2`). On `server init` it installs the SDK into `<dir>/sdk` as part of init |
| `--dir <installation>` | Installs into `<installation>/sdk`, which is mounted read-only into every organization's container at `/var/lib/xrmd/sdk` (`XRMD_SDK_DIR` in the image) |
| `--user` | Also (or, without `--dir`, only) installs into the user folder: `~/.xrmd/sdk`, or `XRMD_SDK_DIR` |
| `--from <file.nupkg>` | Offline: the package comes from a file; same hash check, same acceptance. Without `--from-workflow` the workflow SDK is not installed (a note on stderr says so, or says that it was removed from the folder) |
| `--from-workflow <file.nupkg>` | Offline: the workflow package `Microsoft.CrmSdk.Workflow` comes from a file, with its own hash check |

### What the installation does

1. Without a file option, `install` (and `server init`) asks for **one** acceptance, which names both packages.
2. Nothing is downloaded or extracted before the acceptance.
3. Both packages are downloaded and checked against their pinned SHA-512 before anything is written.
4. Only the assemblies in the table above are taken. The install fails, naming the path, if the main package has no
   `lib/net10.0/` folder.
5. A failure leaves the previous folder as it was.
6. `sdk.json` in the folder records the version, the hash, and when and how (`flag` or `prompt`) the terms were accepted.
   When the workflow SDK is installed it also records `workflowPackage`, `workflowVersion` and `workflowSha512` (records
   written without them stay valid).

SDK folders installed earlier from `lib/net8.0/` keep working on the .NET 10 host and CLI: they hold the same assembly names
and versions, so no reinstall is required.

## Where it is looked for

| Component | Search order |
|---|---|
| The server (host) | `Sdk:Path`, else `XRMD_SDK_DIR`, else `~/.xrmd/sdk` |
| The CLI | `XRMD_SDK_DIR`, else `~/.xrmd/sdk` |

The default `~/.xrmd/sdk` (`%USERPROFILE%\.xrmd\sdk` on Windows) is the same for both and does not move with
`XRMD_CONFIG_DIR`.

## What needs it

### The `server` commands

- `server up`, `server upgrade` and `server org add` refuse to start containers (exit 1, with the
  `xrmd sdk install --dir <dir>` command) while `<dir>/sdk/sdk.json` is missing.
- An old single-service directory is refused too, because its compose file does not mount the SDK folder: migrate it with
  `xrmd server init --force --dir <dir>`, then `xrmd sdk install --dir <dir>`.

### The server

- The host loads `Microsoft.Xrm.Sdk` and `Microsoft.Crm.Sdk.Proxy` from the folder at startup, before anything uses them,
  and hands that one copy to every plug-in.
- Without the SDK it exits with code 3 and the message `The Microsoft SDK is not installed (looked in <folder>)…`.
- With an SDK folder of another version (`sdk.json` or the `Microsoft.Xrm.Sdk` file version) it exits with code 3 naming
  both versions.
- In a container of an installation the message says `xrmd sdk install`: for an installation the command is
  `xrmd sdk install --dir <installation>`, run on the Docker host (it fills `<installation>/sdk`, the folder mounted at
  `/var/lib/xrmd/sdk`).

The host's own Microsoft SDK adapters ship with it as `Xrmd.Sdk.Adapters.dll`, beside `Xrmd.Host.dll` (in the image, in
`/app`). They are xrmverse code, Apache-2.0, built against the SDK but holding no Microsoft assembly, and the host of an
organization on the Microsoft SDK loads them from its own folder at startup; the host of an organization on the xrmverse SDK
never loads them. A host on the Microsoft SDK whose adapters are missing or cannot be loaded writes
`This host cannot start: its SDK adapters (<path>) are missing or cannot be loaded. Reinstall xrmverse: the server image ships them next to Xrmd.Host.dll.`
and exits with code 3, before any start-up database work: no database is created or written.

### The workflow SDK

- The host does **not** require it. When `Microsoft.Xrm.Sdk.Workflow.dll` is in the folder it loads it after
  `Microsoft.Xrm.Sdk`; a version or hash that differs from the pinned one is a warning, not a refusal.
- Without it, the host starts and every custom workflow activity step is an unsupported step naming `xrmd sdk install`
  (see [Classic workflows](../developer/workflows.md#custom-workflow-activities)).

### The CLI

| Commands | Need the SDK |
|---|---|
| `server`, `auth`, `sdk`, `plugin`, `solution`, `publisher`, `user`/`role`, `logs`, `mcp`, `table`, `apply`, `data`, `dev` | No |

`xrmd` itself references no SDK assembly, so it runs with no SDK on the operator's machine; the `server` commands still check
the SDK folder for organizations on the Microsoft SDK. `xrmd sdk install`
installs the SDK for the organizations on the Microsoft SDK, and `xrmd sdk status` reports it, or reports it missing.

`plugin register` reads the plug-in's `IPlugin` types and custom workflow activities with the SDK folder's `Microsoft.Xrm.Sdk`,
or from metadata alone when an assembly it needs is not found (no SDK installed, or the `System.Activities` of a custom workflow
activity).

## Checking it

| Check | Reports |
|---|---|
| `xrmd sdk status` | Version, path, acceptance record; `workflowSdk` (the package and version, or `missing (run 'xrmd sdk install')`), `workflowVersion`, `workflowSha512` |
| `GET /admin/health` | `sdkMode`, `sdkVersion` (null in mode `none`), and `workflowSdkVersion` (null without the workflow SDK) |
| `xrmd server doctor` (`GET /admin/doctor`) | `sdk` check: an error, naming `xrmd sdk install`, when the loaded SDK is not the pinned one. `sdk-workflow` check: a warning, naming the file, the folder and `xrmd sdk install`, when the workflow SDK is missing or is not the pinned one |

## SOAP organization service

The SOAP organization service is **removed in every organization** (from the release that removed the SOAP endpoint), in
organizations that use the Microsoft SDK and in organizations that use the xrmverse SDK alike. Its route,
`/XRMServices/2011/Organization.svc/web`, stays only to give SOAP clients an explicit answer instead of a silent failure:

- HTTP **501**, `text/xml; charset=utf-8`, with a SOAP 1.1 fault (`s:Client`);
- its `OrganizationServiceFault` detail has the error code `0x80090900` (FeatureNotAvailable), the `HelpLink` of this section
  and the text `The SOAP organization service is not available; use the Web API instead. See
  https://xrmverse.com/docs/microsoft-sdk#soap-organization-service`;
- the request body is not read, so every SOAP message gets the same answer. A Dataverse SDK client raises it as its usual
  `FaultException<OrganizationServiceFault>` with this text.

`RetrieveCurrentOrganization` still lists the `OrganizationService` endpoint, because its answer has Dataverse's shape and
Web API clients read it; that URL leads to the answer above.

### Compared with Dataverse

Dataverse serves the organization service over SOAP to the .NET SDK clients. xrmverse serves the Web API only.

### What no longer connects

`ServiceClient` (`Microsoft.PowerPlatform.Dataverse.Client`), `CrmServiceClient`, the Plugin Registration Tool, the Power
Platform CLI (`pac`) and the tools built on them (XrmToolBox tools among them) use the SOAP organization service, so they do
not connect to any xrmverse organization.

### What connects

- Clients of the Web API (OData v4), with a token from MSAL or any OAuth 2.0 library: from Microsoft Entra ID, or from the
  [local identity provider](local-idp.md), whose `/adfs` sign-in and Dataverse-shaped `WWW-Authenticate` challenge stay for
  them.
- The CLI (`xrmd`), the web admin, the Admin API and [MCP](../developer/mcp.md).

### How to move

| You used | Use instead |
|---|---|
| `ServiceClient` or `CrmServiceClient` code | The Web API: `https://<host>/api/data/v9.2/`, with the same tables and messages, except the operations listed in [Known issues](../../known-issues.md#pipeline-workflows-and-integrations) (custom actions, assigning a process definition, the history of a deleted table) |
| The Plugin Registration Tool | `xrmd plugin register` and `xrmd plugin step add`, the Web API (rows of `pluginassembly`, `plugintype`, `sdkmessageprocessingstep`) or MCP; see [Plug-ins](../developer/plugins.md#registration) |
| `pac solution import` and `export` | `xrmd solution import` and `xrmd solution export`, or the Web API actions `ImportSolution` and `ExportSolution`; see [Solutions](../developer/solutions.md) |
| A script or tool built on the SDK client | The Web API, the CLI or MCP |

### Plug-ins and custom workflow activities

In an organization that uses the Microsoft SDK, SDK plug-ins and custom workflow activities still run: they get their
organization service in process, from `IOrganizationServiceFactory`, not over SOAP. An organization that uses the xrmverse SDK refuses
them, as before (see [Organizations on the xrmverse SDK](#organizations-on-the-xrmverse-sdk)).

### Upgrading

After an upgrade to the release that removed the SOAP endpoint, SOAP clients no longer connect to any organization of the installation. Move them
to the Web API, the CLI or MCP as above before you upgrade. Nothing in the database changes.

## Organizations on the xrmverse SDK

Each organization of an installation uses one of two SDKs, chosen when it is created and fixed:

- an organization that uses the **Microsoft SDK** (the default) loads the Microsoft SDK that you install with
  `xrmd sdk install`, as the sections above describe;
- an organization that uses the **xrmverse SDK** (created with `--sdk-free`) never loads the Microsoft SDK, so it needs
  none installed.

One installation can mix the two kinds: each organization runs in its own `xrmd-<org>` process (see
[Multiple organizations](multiple-organizations.md)), so an organization on the xrmverse SDK loads no Microsoft SDK
assembly even when its neighbours do. An organization on the xrmverse SDK starts and serves the Web API, webhooks, workflows
and the other features listed in [Known limits](#known-limits); no feature of the server needs the Microsoft SDK in it; what
it refuses is listed in [What is refused](#what-is-refused). Native plug-ins (`Xrmd.Plugins`) run in it; see
[Native plug-ins](../developer/plugins.md#native-plug-ins). Organizations on the Microsoft SDK are not affected.

### Introduction

An organization on the xrmverse SDK is meant for apps that are born on xrmverse: they use the Web API, native plug-ins, webhooks
and workflows, and they do not bring Microsoft SDK plug-ins or custom workflow activities.

| | Organization on the Microsoft SDK | Organization on the xrmverse SDK |
|---|---|---|
| Microsoft SDK assemblies | Loaded from the SDK folder | Never loaded |
| Microsoft SDK plug-ins | Registered and run | Refused; use native plug-ins, webhooks (service endpoints of contract 8) and workflows |
| Native plug-ins (`Xrmd.Plugins`) | Registered and run, beside Microsoft SDK plug-ins | Registered and run in process |
| Custom workflow activities | Registered and run | Refused |
| Migration from Dataverse | Available, see [Migrating from Dataverse](migration.md) | Available for packages of format 3 (every export of this xrmd); packages of format 1 and 2 are refused, see [Migrating from Dataverse](migration.md#organizations-on-the-xrmverse-sdk) |
| The `./sdk` mount of its compose service | Yes: `server up`, `server upgrade` and `server org add` require the SDK folder | No: nothing looks for the SDK folder |
| `Sdk:Mode` of its process | `standard` | `none` |

The process reads the setting `Sdk:Mode` (environment variable `Sdk__Mode`, which the generated compose file sets for each
organization's service): `standard` (the default) or `none`. Any other value is refused at startup with exit code 3 and the
message `Sdk:Mode '<value>' is not valid: use 'standard' or 'none'.`

### Compared with Dataverse

Dataverse always has the SDK. An organization on the xrmverse SDK is a smaller organization, not a Dataverse replacement: from
Dataverse it takes solutions and format 3 migration packages without SDK plug-ins or custom activities, and serves clients written
for Dataverse through the Web API; it refuses the rest explicitly (see the table below). An organization on the Microsoft SDK keeps
the Dataverse client and plug-in shapes that the SDK brings.

### Tasks

Create an installation whose organizations use the xrmverse SDK:

```bash
xrmd server init --dir ./xrmd --org acme --sdk-free
```

Add an organization on the xrmverse SDK to an installation, next to organizations on the Microsoft SDK or not:

```bash
xrmd server org add nova --dir ./xrmd --sdk-free
```

- `server init --sdk-free` applies to every organization that `init` creates (one, or one per `--org`); it excludes
  `--accept-microsoft-license` (exit 2), and `init` does not offer `xrmd sdk install` when no organization uses the
  Microsoft SDK. Without the flag, the organizations use the Microsoft SDK. There is no installation-wide default: a later
  `server org add` uses the Microsoft SDK unless it is given `--sdk-free`.
- In `.env`, an organization on the xrmverse SDK has the key `ORG_<ORG>_SDK_MODE=none`; an organization on the Microsoft
  SDK has no such key (an empty value or `standard` means the same; any case is accepted). Any other value makes every
  `server` command that reads the installation exit 5 naming the key. The compose service of an organization on the
  xrmverse SDK gets `Sdk__Mode` resolving to `none` and no `./sdk` mount.
- `server status` shows an `sdk` column (`Microsoft` or `xrmverse`) when some organization uses the xrmverse SDK; its JSON
  rows have `sdkMode` (`standard` or `none`) for each organization. An installation whose organizations all use the
  Microsoft SDK shows the same table as before.
- `server up`, `server upgrade` and `server org add` require the SDK folder only for the organizations they start that use
  the Microsoft SDK, and the error names them.

See [CLI](cli.md#set-up-a-server).

#### Fixed at creation

No command changes the SDK of an organization. `server init --force` keeps the SDK of each existing organization and gives
the flag's choice only to the organizations it adds. `--sdk-free` when an existing organization uses the Microsoft SDK is
exit 2 before anything is written:
``The SDK of an existing organization cannot be changed: '<org>' uses the Microsoft SDK. Leave out --sdk-free, or add a new organization with `xrmd server org add <name> --sdk-free`.``
`--accept-microsoft-license` when every organization of the result uses the xrmverse SDK is exit 2 too.

The SDK of an organization is also recorded in its database, in the table `meta.organization_setting` (row `sdk-mode`, value
`standard` or `none`, and the time it was recorded). The organization's own process writes the record at its first start,
right after it migrates the database, with the SDK it is started with; nothing changes the record afterwards (no command,
Admin API route or migration writes it). A database created with `xrmd org create` (`POST /admin/orgs`) has no record until
a process serves it (`xrmd server org add`).

Every start checks the record. A process whose `Sdk:Mode` differs from it stops with exit code 3 before it loads the
Microsoft SDK, writes nothing, and prints one line without a stack trace:

- `The organization '<org>' uses the Microsoft SDK, as recorded in its database, but this process is configured with Sdk:Mode 'none' (the xrmverse SDK). The SDK of an organization is fixed when it is created: start it with Sdk:Mode 'standard'. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk`
  (and the same with the two SDKs swapped);
- `The organization '<org>' records an SDK this build does not know: '<value>'. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk`
  for any other stored value.

`<org>` is the database name of the process's connection string, which is the organization's name in an installation. The
check runs once before the SDK is loaded and again when the startup migrates the database; both give the same text. When
the database server is not reachable yet, the first check waits with the startup's retries (`Startup:SqlRetries`,
`Startup:SqlRetryDelaySeconds`); a database that does not exist yet has nothing to check.

Once the organization is recorded (at its first start), this covers every way of starting it with the other SDK: a hand edit
of `ORG_<ORG>_SDK_MODE` in `.env`, `xrmd server org remove` followed by `xrmd server org add` with the other choice over the
kept database, and a backup of an organization of the other kind restored over the database (the record travels with the
backup). An organization that has never started has no record yet, so nothing is refused before its first start: a hand
edit of its key before then makes its first start record the SDK of the edit. A database cannot change its SDK: to use the other SDK,
create a new organization; the old database can be deleted with `xrmd org delete <name>`.

The CLI reports the same case before it writes, pulls or starts anything, when it can read the record: it asks
`GET /admin/orgs` (which returns `sdkMode`, see [Admin API](../developer/admin-api.md#organizations-and-backups)) through the profile of
another organization of the installation that is running. When none answers, or the server is of an earlier release, the
commands behave as before and the host's check above is the answer.

| Command | When the record differs | Answer |
|---|---|---|
| `server org add <name>` | The kept database `<name>` records the SDK other than the one chosen (`--sdk-free` or not) | Exit 2: ``The database '<name>' is kept from an organization that used the Microsoft SDK, as recorded in it, and the SDK of an organization is fixed at creation. Run `xrmd server org add <name>` to serve it, or delete the database first with `xrmd org delete <name>`. Nothing was written.`` (with `--sdk-free` in the command when the record is the xrmverse SDK) |
| `server up`, `server upgrade` | An organization's record differs from its `.env` | Exit 5, one line per organization: `<dir>/.env: the organization '<org>' uses the Microsoft SDK, as recorded in its database, but .env gives it the xrmverse SDK. The SDK of an organization is fixed at creation: remove ORG_<ORG>_SDK_MODE from .env. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk Nothing was written or started.` (`up`) or `… Nothing was pulled or restarted.` (`upgrade`); when the record is the xrmverse SDK the fix is `set ORG_<ORG>_SDK_MODE=none in .env` |
| `server status` | Same | The same lines on stderr after the table, and exit 1; the table and the JSON rows are unchanged. A process that still runs with the old SDK reports Healthy until it restarts: this is the case the line catches early |
| `server doctor` | Same | A check `sdk-record` in the organization's row: `ok` with `Recorded in the database: the Microsoft SDK, as in .env.` (or the xrmverse SDK), or `error` with the line above. It is shown only for organizations whose record is known |

`server status` and `server doctor` ask only the organizations whose own probe answered. The single-service layout of
earlier releases (no `XRMD_ORGS`) is not checked by the CLI.

An organization that existed before this release has no record. It is recorded with the SDK it is started with at its first
start after the upgrade, which is the SDK it ran with until then (`.env` gives each organization the same `Sdk:Mode` as
before). One case is refused instead: a first record of the xrmverse SDK over a database that has plug-in assemblies
registered (rows in `pluginassembly`), because those plug-ins need the Microsoft SDK. The process exits 3 with
`The organization '<org>' has plug-in assemblies registered, which need the Microsoft SDK, so it cannot be recorded as using the xrmverse SDK: start it with Sdk:Mode 'standard'. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk`
and nothing is recorded.

#### Installations created before the SDK was chosen per organization

Earlier releases wrote one installation-wide line, `XRMD_SDK_MODE=standard` or `XRMD_SDK_MODE=none`, to `.env`. It still
applies to every organization that has no `ORG_<ORG>_SDK_MODE` of its own (an organization key wins over it). The first
command that saves `.env` (`server init --force`, `server org add`, `server org remove`, `server up`, `server upgrade`) drops
the line, writes `ORG_<ORG>_SDK_MODE=none` for each organization on the xrmverse SDK, and says so once on stderr:

- `<dir>/.env: the SDK is now chosen per organization. XRMD_SDK_MODE=none was replaced by ORG_ACME_SDK_MODE=none, ORG_ZENITH_SDK_MODE=none: these organizations use the xrmverse SDK. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk`
- `<dir>/.env: the SDK is now chosen per organization. XRMD_SDK_MODE=standard was removed: every organization keeps the Microsoft SDK, the default. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk`

Each organization's service resolves the same `Sdk:Mode` before and after, so Docker Compose recreates no container for it.
`server init --force` over an old single-service directory with `XRMD_SDK_MODE=none` keeps the xrmverse SDK for the
organizations it writes. `server status` and `server doctor` never write `.env`; they report the resolved SDK of each
organization. A process started by hand, not from the generated compose file, still reads `XRMD_SDK_MODE` when `Sdk:Mode`
is not set.

#### What is refused

What an organization on the xrmverse SDK refuses, always with the error code `0x80090900` (FeatureNotAvailable):

| Feature | Answer |
|---|---|
| SOAP organization service (`/XRMServices/2011/Organization.svc/web`) | HTTP 501 with a SOAP fault, as in every organization: see [SOAP organization service](#soap-organization-service) |
| Creating a `pluginassembly` that is not a native plug-in assembly, or updating one with such `content`; creating a `plugintype` of such an assembly (Web API, CLI), which covers custom workflow activities | HTTP 400: `Plug-in assemblies built on the Microsoft SDK cannot be registered in an organization that uses the xrmverse SDK; use native plug-ins (Xrmd.Plugins), webhooks or service endpoints instead. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk` |
| Starting a migration run (`POST /admin/migrate/runs`, `xrmd migrate import` and `xrmd migrate run`, the MCP tool that starts a migration), real or dry run, on a package of format 1 or 2 | HTTP 400: `A migration package of format <version> cannot be imported into an organization that uses the xrmverse SDK: export the environment again with this xrmd, which writes format 3. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk` (the MCP tool answers with a tool error carrying the same message, not an HTTP status). Nothing is queued and no run is recorded |
| A migration run, or a diff solution (`POST /admin/migrate/packages/{id}/diff-solution`, `xrmd migrate diff-solution`), that would bring Microsoft SDK plug-in assemblies or custom workflow activities | HTTP 400: `The migration would bring Microsoft SDK plug-in assemblies or custom workflow activities, which an organization that uses the xrmverse SDK does not run: <names>. See https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk` (the MCP tool answers with a tool error carrying the same message, not an HTTP status). `<names>` lists each one as `plug-in assembly '<name>'`, `plug-in package '<name>'`, `plug-in type '<type name>'` or `custom workflow activity '<type name>'`, at most 20, then `and <n> more` |
| Importing a solution that carries plug-in assemblies built on the Microsoft SDK | `ImportSolution` and `StageAndUpgrade`: HTTP 400 with the plug-in assembly text above. The queued forms `ImportSolutionAsync` and `StageAndUpgradeAsync` answer 200 with their `AsyncOperationId` and `ImportJobKey`, and the refusal is reported on the job: the system job (`asyncoperation`) ends failed with the same code and text, and no plug-in assembly is registered |

The check on solutions is on content, not origin: a solution exported by an organization on the Microsoft SDK can be
imported into an organization on the xrmverse SDK, as long as it has no plug-in assemblies built on the Microsoft SDK. "Only
apps born on xrmverse" is the support statement; it is not enforced. Exporting a solution works as in any organization. A
solution that carries native plug-in assemblies (`Xrmd.Plugins`) imports and exports in both kinds of organization.

Reporting, for each organization: in an organization on the xrmverse SDK, `GET /admin/health` has `sdkMode` `none` and a
null `sdkVersion`, `xrmd server doctor` shows the `sdk` and `sdk-workflow` checks as ok with
`Not used (this organization uses the xrmverse SDK).` (a `pluginassembly` row, which such an organization cannot register,
is reported as the check `pluginAssembly:<name>` with status error and the plug-in assembly refusal above, and the other
checks are still reported), and the About page of the web admin says
`SDK: xrmverse SDK (the Microsoft SDK is not used)`. An organization on the Microsoft SDK reports `standard`, its SDK
version and its usual checks.

### Known limits

- An organization on the xrmverse SDK starts without loading any Microsoft SDK assembly or the SDK adapters
  (`Xrmd.Sdk.Adapters.dll`), so the missing-adapters refusal (exit code 3) applies to organizations on the Microsoft SDK
  only. In it, the health checks, the Web API (`WhoAmI`, records, metadata, OData and FetchXML queries), security,
  webhooks, workflows, custom APIs, solution export and import, audit, files, MCP, the web admin, apps, the workflow studio
  and the CLI work. Every feature listed above runs without the Microsoft SDK, as the probe below checks. Should a
  component still request a Microsoft SDK assembly, the process refuses the load, logs
  `sdk-free: refused <assembly> requested by <component>` and, at start, exits with code 3; report it as a bug.
  Organizations on the Microsoft SDK, in the same installation or not, are not affected.
- The probe, the integration test `SdkFreeProbeTests`, runs a fixed tour in the process of an organization on the xrmverse
  SDK, where every step must pass, and checks that `Xrmd.Sdk.Adapters` is the only published assembly that references the
  Microsoft SDK: see [Development](../developer/development.md#sdk-free-probe).
- Microsoft SDK plug-ins and custom workflow activities are not available in an organization on the xrmverse SDK; use
  webhooks (service endpoints of contract 8) and workflows. Migration from Dataverse into it takes packages of format 3
  only, whose structure comes from the diff solution.

### See also

- [Known issues](../../known-issues.md), [CLI](cli.md), [Multiple organizations](multiple-organizations.md),
  [Admin API](../developer/admin-api.md#health-and-logs)

## See also

- [Getting started (Docker)](getting-started.md), [Installing xrmverse](install.md)
- [Plug-ins](../developer/plugins.md), [Classic workflows](../developer/workflows.md), [SOAP organization service](#soap-organization-service),
  [Organizations on the xrmverse SDK](#organizations-on-the-xrmverse-sdk)
