# Plug-ins

[← Developer manual](README.md)

## Introduction

A plug-in is .NET code that runs inside the server when a message (Create, Update, a custom API, …) is processed. xrmverse runs
existing Dataverse plug-ins (signed .NET Framework assemblies implementing `IPlugin`) unchanged: they get the same execution
context, the same stages and the same services.

Plug-ins built on the Microsoft SDK run in organizations that use the Microsoft SDK. An organization on the xrmverse SDK refuses
them; use [native plug-ins](#native-plug-ins), [webhooks](webhooks.md) and workflows there.

### Compared with Dataverse

| Area | xrmverse | Compared with Dataverse |
|---|---|---|
| Registration | Rows of `pluginassembly`, `plugintype`, `sdkmessageprocessingstep`, `sdkmessageprocessingstepimage` through the Web API, the CLI or MCP | Same rows; steps take effect at once, without a restart. The Plugin Registration Tool does not connect |
| Stages and transaction | 10, 20, 40 (sync and async); 20, 30 and 40 in one transaction | Same |
| Context and services | `InputParameters`, images, `Depth`, `SharedVariables`, `IOrganizationServiceFactory`, `ITracingService` | Same |
| Isolation | A collectible `AssemblyLoadContext` in the `xrmd` process | **Differs**: no security sandbox; plug-in code runs in the server process |
| Microsoft SDK | Installed by you (`xrmd sdk install`) | **Differs**: bring your own SDK |
| Instances | A new instance per execution | **Differs**: no instance cache |
| Doomed transactions | A few read-only calls do not doom it; calls after it is doomed still run, then roll back | **Differs** in detail (see [Sandbox and limits](#sandbox-and-limits)) |
| Custom actions over the Web API | Not served (SDK only: a plug-in's organization service) | **Narrower** (custom APIs are served) |
| Steps on elastic `*Multiple` messages | Refused | **Narrower** |
| Incoming email deliveries | Run as the delivery user at depth 1, with the reserved shared variable `xrmverse_MailboxDeliveryId`; stage 10 inside the import's transaction | **Extra** variable; **Differs** for stage 10 (see [Incoming email deliveries](#incoming-email-deliveries)) |
| Native plug-ins | In process, built on `Xrmd.Plugins` with no Microsoft SDK, in both kinds of organization | **Extra**: no Dataverse counterpart; they do not run on Dataverse |

### Tasks at a glance

| Task | How | Chapter |
|---|---|---|
| Register an assembly and its steps | `xrmd plugin register`, `xrmd plugin step add`, Web API, MCP | [Registration](#registration) |
| Know which messages accept steps | Message list | [Messages](#messages) |
| Read traces | `plugintracelog`, MCP `get_plugin_traces` | [Trace](#trace) |
| Follow asynchronous steps | `asyncoperation` | [Async queue](#async-queue) |
| Write steps for bulk messages | `CreateMultiple`, `UpdateMultiple` | [Steps on `CreateMultiple` and `UpdateMultiple`](#steps-on-createmultiple-and-updatemultiple) |
| Write a plug-in without the Microsoft SDK | `Xrmd.Plugins`, `xrmd plugin register` | [Native plug-ins](#native-plug-ins) |
| Unit-test a native plug-in without a server | `Xrmd.Plugins.Testing` | [Test one](#test-one) |

## Registration

Plug-ins are registered as in Dataverse, by creating the rows of `pluginassembly` (`content` = base64 of the DLL),
`plugintype`, `sdkmessageprocessingstep` and `sdkmessageprocessingstepimage` through the Web API or MCP. Registered steps
take effect immediately, without a restart; a new `content` replaces the loaded assembly. The CLI does the same with
`xrmd plugin` (see [CLI xrmd](../administrator/cli.md)). The Plugin Registration Tool and `ServiceClient` do not connect: xrmverse does not
serve the SOAP organization service (see [SOAP organization service](../administrator/microsoft-sdk.md#soap-organization-service)).

## Stages

| Stage | Name | Mode | Notes |
|---|---|---|---|
| 10 | PreValidation | synchronous | outside the transaction (at the first level) |
| 20 | PreOperation | synchronous | inside the transaction; changes to `Target` reach the core |
| 30 | Core / main operation | synchronous | the SQL operation (no plugin); for a [custom API](custom-apis.md), its plug-in type, and for a XAML action, its XAML, inside the transaction (not registrable) |
| 40 | PostOperation | synchronous or asynchronous | synchronous inside the transaction; asynchronous queued in `asyncoperation` |

Pre/post images (Create: post only; Delete: pre only) and filtering attributes (on `Update` only) are supported.

## Messages

| Message | Notes |
|---|---|
| `Create`, `Update`, `Delete`, `Retrieve`, `RetrieveMultiple`, `Assign` | For `Retrieve` and `RetrieveMultiple` the result is in `OutputParameters["BusinessEntity"]` / `["BusinessEntityCollection"]`, as in Dataverse |
| `SetState` | Executed as an `Update` of `statecode`/`statuscode`: `Update` steps fire, not those registered on `SetState` |
| `Associate`, `Disassociate` | 1:N, N:N and security relationships (see [Security](../administrator/security.md)) |
| Custom actions | A custom `sdkmessage` row, through the SDK only (see [Custom actions and custom APIs](#custom-actions-and-custom-apis)) |
| Custom APIs | See [Custom APIs](custom-apis.md) |
| `AddUserToRecordTeam`, `RemoveUserFromRecordTeam` | Steps without a table filter at stages 10, 20 and 40; `AccessTeamId` is in the stage 40 output. The team, the membership and the share are written by the core, so the `Create`, `GrantAccess` and `Associate` steps do not fire for them; a pre-operation plug-in that changes `Record`, `SystemUserId` or `TeamTemplateId` gets 400 (see [Security](../administrator/security.md#access-teams)) |
| `RetrieveEntityChanges` | A step without a table filter fires for every table and sees it as `PrimaryEntityName`; the read is at stage 30 like `RetrieveMultiple`, the result is in `OutputParameters["EntityChanges"]`, and the Web API delta queries run through the same message (see [Change tracking](change-tracking.md)) |
| `RetrieveExchangeRate` | A step without a table filter, `PrimaryEntityName` `transactioncurrency`; the read is at stage 30 like `RetrieveMultiple`, the value is in `OutputParameters["ExchangeRate"]` (see [Currencies](../administrator/currencies.md#retrieveexchangerate)) |
| `PublishDuplicateRule`, `UnpublishDuplicateRule`, `RetrieveDuplicates`, `BulkDetectDuplicates` | Core messages with **no** `sdkmessage` rows: a step cannot be registered on them (the usual unknown-message 400); a plug-in can call them through its service |

### Values the server sets

- **Duplicate detection.** The duplicate check of a Create or Update, when the request asks for it, runs after the stage 20
  steps on the final values, and a `CreateRequest` a plug-in executes with `SuppressDuplicateDetection` = `false` gets it
  too (see [Duplicate detection](../administrator/duplicate-detection.md)).
- **Money.** On `Create` and `Update` of a table with money, the server sets `exchangerate` and the `_base` values at stage
  30: pre-operation plug-ins do not see them in `Target`, post-operation images do, and a `_base` a plug-in sets is
  overwritten.

### Activities and notes

See [Activities and notes](activities.md).
- `SendEmail` is a message with a filter on `email` (stages 10, 20 and 40). `PrimaryEntityName` is `email` and the
  primary id is `EmailId`; pre and post images hold the email (the post image shows the state, status and the sender the
  send filled in); `Subject` is in the output parameters. The send writes the email through the core's Update path, but
  the `Update` and `SetState` steps of `email` do not fire for it. The message name is `SendEmail`; a step registered on a
  message named `Send` follows the rules for an unknown message.
- Party lists are in `Target` as the client sent them (an `EntityCollection` of `activityparty` entities per column), and
  in pre and post images, where each party list of the table is present (empty when it has no rows). Changing a party
  list in `Target` at stage 20 changes what is written.
- `activitypointer` and the party rows are written by the core in the activity's transaction, after the activity row and
  before stage 40: no step fires for these writes, and their message filters (Retrieve, RetrieveMultiple, Associate,
  Disassociate) allow no write step on them.
- `annotation.documentbody` is in `Target`, and in images taken with all columns or naming it (read from the file store
  each time). The body is written at stage 30, so a body set by a pre-operation plug-in is the one stored.
- The refused activity messages (`Book`, `Rollup`, `InitializeAnnotationBlocksUpload`, …, see
  [What is refused](activities.md#what-is-refused)) are refused before any step runs, also when the organization has an
  `sdkmessage` row with that name, and no custom API can take their names.

### Incoming email deliveries

Each message a mailbox receives is imported through the pipeline (see [Incoming email](../administrator/email-and-queues.md#incoming-email)):
the `email` Create, one `activitymimeattachment` Create per attachment, a note `annotation` Create when attachments were
left out, and, for a queue's mailbox, `AddToQueue`, whose nested `queueitem` Create (depth 2, `ParentContext` the
`AddToQueue`) fires the `queueitem` Create steps. The steps see:

- **`Depth` 1, no `ParentContext`**, and `UserId` = `InitiatingUserId` = the delivery user (the mailbox's owning user, or the
  administrator of the team that owns it); never SYSTEM.
- **`SharedVariables["xrmverse_MailboxDeliveryId"]`**: the mailbox id as a string (`D` format), an **xrmverse extension**. Every
  context of the delivery has it in its own `SharedVariables`, the nested `queueitem` Create included, so a guard reads its
  own context, not `ParentContext`. An asynchronous step of a delivery sees it in its context too.
- **Reserved.** The variable is the server's. No SDK or Web API parameter maps to it (a `tag` does not reach it), and a
  synchronous plug-in or workflow step that adds, changes or removes it fails the message with 400 `InvalidArgument`. The
  requests a plug-in makes, synchronous or asynchronous, do not carry it.
- **Server values.** `senton`, `correlationmethod` and `emailsender` are written by the core at stage 30: they are not in the
  `Target` of the email Create, and the post-image has them.
- **One message, one transaction.** Every step of the delivery, stage 10 (PreValidation) included, runs inside the import's
  transaction: a step that fails rolls back the whole message (its email, attachments and queue item), and the
  synchronization tries the message again (see [Synchronization](../administrator/email-and-queues.md#synchronization)). At the first level
  of an ordinary request, stage 10 runs outside the transaction.

How a contact center guard uses the variable is in
[Building a delivery guard](../administrator/email-and-queues.md#building-a-delivery-guard).

### Registration validation

A registration that breaks these rules is a 400 `InvalidArgument`: `content` must be a .NET assembly (if missing, `name`,
`version`, `culture` and `publickeytoken` are taken from its metadata); `typename` must exist and implement `IPlugin` or
derive from `System.Activities.CodeActivity` (a custom workflow activity: `isworkflowactivity` is then set to true, and a
type sent with `isworkflowactivity` true that is not one is a 400; see [Classic workflows](workflows.md#custom-workflow-activities));
stage only 10/20/40, asynchronous only on 40; the filter must belong to the message; the filtered attributes must exist.
On a custom API's message, the API's `allowedcustomprocessingsteptype` also applies: 0 refuses every step, 1 accepts only
asynchronous stage 40 steps, 2 accepts any.

### One assembly per name

A `pluginassembly` `name` is unique in the organization, ignoring case, as in Dataverse. A
Create (SDK or Web API) with the name of an existing assembly, given or taken from the metadata, and an Update that
renames an assembly to the name of another, fail with 412 `0x80040237` (DuplicateRecord): update the existing assembly
instead (`xrmd plugin register` does). A solution import that carries an assembly under another id than
the organization's assembly of the same name fails with the same error before anything is written, naming the assembly
and both ids (the two are not merged); with the same id it updates the assembly as usual. A database written before
this rule may still hold assemblies sharing a name; when they are the same assembly identity, their builds replace each
other's loaded copy on every execution. The `pluginAssemblies` check of `/admin/doctor` (`xrmd server doctor`) warns
about them, listing their ids; keep one.

### Classic workflows

See [Classic workflows](workflows.md).
- Real-time workflows and Entity-scope business rules run at stages 20 and 40 in the same list as the synchronous plug-in steps,
  ordered by `rank`, then plug-in steps before workflows at equal rank, then id. Their steps are requests at depth + 1, so plug-in
  steps fire on them (the reads of a workflow are `Retrieve` requests); a workflow that updates the primary record at stage 20
  writes into `Target` instead, as a pre-operation plug-in does.
- A background workflow is a system job of `operationtype` 10, queued at post-operation in the triggering transaction and run by
  the same worker as asynchronous plug-in steps; it is not retried.
- A XAML action (category 3) is a message: steps can be registered on it at stages 20 and 40, and its XAML runs at stage 30.
- `ExecuteWorkflow` (run a workflow on demand) is a core message; it needs Read on the process and `prvWorkflowExecution`.

### Webhooks

A step can also send the execution context to an HTTP receiver instead of calling a plug-in type: its `eventhandler` is a
`serviceendpoint` of contract 8 (see [Webhooks](webhooks.md)). Stage, mode, filter, images, rank and `asyncautodelete` follow the rules above;
a webhook step has no plug-in type and no configuration, and writes no trace rows. As in Dataverse, the Web API navigation property of
`sdkmessageprocessingstep.eventhandler` is `eventhandler_plugintype` for a plug-in type (in `@odata.bind` and `$expand`) and
`eventhandler_serviceendpoint` for a webhook. `asyncautodelete` deletes the succeeded system job of
plug-in and webhook steps alike.

### Custom actions and custom APIs

Both are messages that a solution adds, and both are called with an
`OrganizationRequest` by name.
- A *custom action* is only an `sdkmessage` row (category `CustomAction`): stage 30 does nothing, the request is not
  checked against any declared parameter, there is no privilege check, the outputs are whatever the steps set, and it is
  reachable through the SDK only (a plug-in's organization service).
- A *custom API* is created over the SDK or the Web API, or imported from the `customapis/` folder of a solution: its parameters are validated before stage 10,
  its `executeprivilegename` is demanded, its plug-in type runs at stage 30 as the main operation, its response is
  completed to the declared properties, and it is also a Web API action or function declared in `$metadata`. See
  [Custom APIs](custom-apis.md).

## Sandbox and limits
- Each assembly is loaded in a collectible `AssemblyLoadContext`; `Microsoft.Xrm.Sdk` and `Microsoft.Crm.Sdk.Proxy` are
  always the host's. No security isolation: plugin code runs in the `xrmd` process.
- .NET plug-ins need the Microsoft SDK: the host's `Microsoft.Xrm.Sdk` and `Microsoft.Crm.Sdk.Proxy` are those of the SDK
  folder that you fill with `xrmd sdk install` (not shipped with xrmverse), whatever SDK version the plug-in was built
  against. See [Installing the Microsoft SDK](../administrator/microsoft-sdk.md) for the lookup, the version check and the
  commands that need it.
- Timeout per execution: 2 minutes (`Pipeline:PluginTimeoutSeconds`, default 120).
- Maximum depth 8: beyond that, error `0x80044182` (infinite loop, HTTP 400).
- `InvalidPluginExecutionException` → rollback and HTTP 400 with the plugin's message; any other exception → rollback and
  HTTP 500 (`0x80040224`). Via SDK the caller receives `FaultException<OrganizationServiceFault>`.
- Custom workflow activities (`CodeActivity`, `isworkflowactivity = true`) are registered like plug-in types and run as steps of
  classic workflows, through CoreWF and the workflow SDK that `xrmd sdk install` adds; they follow the same timeout, error
  mapping, trace and service rules, except that `CreateOrganizationService(null)` acts as the workflow's run user. See
  [Classic workflows](workflows.md#custom-workflow-activities).
- A plugin that cannot be loaded or instantiated (invalid assembly, missing type or dependency, no supported
  constructor) → HTTP 500 (`0x80040224`) with the message `The plug-in type '…' could not be loaded: …` and a row
  in `plugintracelog`.
- Nested calls and transaction (as in Dataverse): if a plugin's service call fails inside the
  transaction, the transaction is doomed even if the plugin catches the `FaultException` and continues; at commit everything is
  rolled back and the request fails with HTTP 500 `0x80040224` "There is no active transaction. This error is usually
  caused by custom plug-ins that ignore errors from service calls and continue processing.". Outside the transaction
  (PreValidation at the first level, asynchronous jobs) a caught error has no consequences.
  Differences from Dataverse: an error from `WhoAmI`, `RetrieveEntity`, `RetrieveAttribute` or from
  `CreateOrganizationService` with an unknown user does not doom the transaction (they write no data); calls
  made after the transaction is doomed are still executed and rolled back at commit, instead of failing immediately.
- `CreateOrganizationService(userId)` returns a service that acts as that user, with that user's security: `Guid.Empty` (or the
  execution's own user id) acts as the user of the execution (`context.UserId`), and `null` acts as the built-in SYSTEM
  user, as in Dataverse. When the message runs internally (the context reports `UserId` = `Guid.Empty`), "the user of the execution" is SYSTEM. A plug-in never acts as the server's internal
  caller, so the rules that only internal code may pass (such as writing system-managed teams) refuse a plug-in's service.
- On startup xrmd enables `READ_COMMITTED_SNAPSHOT` on the organization database if it is off
  (`ALTER DATABASE … WITH ROLLBACK IMMEDIATE`): on an existing database the first start interrupts open sessions
  and requires the ALTER DATABASE permission for the xrmd login.
- `WhoAmI`, `RetrieveEntity` and `RetrieveAttribute` from a plugin's service do not go through the pipeline (no steps,
  as for the frontends); `WhoAmI` returns the user the service acts as, its business unit and the organization.
- A plugin instance is created on every execution (no instance cache, unlike Dataverse):
  state in fields does not survive between executions.
- Each nesting level occupies a pool thread (the calling plugin stays blocked waiting for the nested call):
  a deep chain (up to 8) with many concurrent requests consumes many threads.
- A new `pluginassembly` `content` does not recheck the `plugintype` rows already registered: if a type no longer exists, the steps
  that use it fail at execution (500, see above).
- `RetrieveMultiple` via Web API: plugins see `Query` as a placeholder `QueryExpression` that contains only
  the entity (not the OData filters); modifying it in place has no effect, only replacing `Query` with another query does.
- One copy of each assembly per process for the executions, and a write that changes only the version or other columns
  (same `content`) keeps it. When an execution first needs a new `content` of an assembly that is already loaded, xrmd
  releases the old copy. For an ordinary (not early-bound) assembly it then waits a short time for .NET to reclaim the
  memory of the copy it has just released (not of older copies still in use, which are reclaimed once nothing runs
  them), and loads the new one. It never waits for an early-bound copy: those stay loaded until restart (two bullets
  down), so two copies of one early-bound assembly can be in memory side by side, after an update or after the
  registration check of a new build (next bullet). That matters only to a component that scans the loaded assemblies
  for proxy types: the SDK keeps a process-wide registry of them and fails with "A proxy type with the name … has been
  defined by another assembly".
- The `typename` check of a `plugintype` registration runs inside the registration's transaction, which may still roll
  back, so it never releases the copy that the executions run. With the same `content` it uses that copy. With another
  one, it loads an ordinary assembly into a copy of its own, unloaded as soon as the check is done; an early-bound one
  is loaded beside the copy in use, and the first execution of that `content`, once the registration has committed,
  runs it instead of loading another. If the registration rolls back, that early-bound copy stays in memory until restart.
- Early-bound assemblies (`[assembly: ProxyTypesAssembly]`, generated early-bound classes): they work,
  but the SDK keeps every assembly of this kind alive for the whole life of the process, so its old copy is never
  released. After an update, both copies stay in memory until xrmd restarts (memory grows with every update). The new
  `content` runs at once, in synchronous and asynchronous steps alike.

## Trace

`ITracingService` writes to `plugintracelog` according to `organization.plugintracelogsetting` (`0` Off,
`1` Exception — default, `2` All); `messageblock` is truncated to 10,240 characters and rows survive rollback.

## Async queue

An asynchronous step creates an `asyncoperation` row (operationtype 1) executed by a background
worker, in creation order. States (`statecode`/`statuscode`):

| State | Meaning |
|---|---|
| `0/0` | ready (waiting) |
| `2/20` | running |
| `1/10` | suspended, waiting for the next attempt (`postponeuntil`) |
| `3/30` | completed |
| `3/31` | failed (`InvalidPluginExecutionException` immediately; other errors after `Pipeline:AsyncMaxRetries` attempts, default 3) |
| `3/32` | canceled (step deleted or disabled; for a workflow job, see [Classic workflows](workflows.md#background-jobs-and-waits)) |

A job runs as the owner of its `asyncoperation` row (with their current business unit), never as the users named
in the payload; a nonexistent or disabled owner makes the job fail (`3/31`). The payload accepts only the types allowed
by the allowlist (see [Security](../administrator/security.md)).
On startup the jobs left in `2/20` return to `0/0`: one `xrmd` process per database is assumed.
`Pipeline:AsyncWorkerEnabled=false` disables the worker (jobs are still queued).

## Not available yet

- Custom actions via Web API (`POST /{action}`); custom APIs are on the Web API (see [Custom APIs](custom-apis.md)).
- Dependency report (`xrmd doctor`).
- Service Bus endpoints as `eventhandler`.

## Elastic tables

On an [elastic table](elastic-tables.md) the stages of a first-level write commit one after the other and a write nested in another message's transaction joins it. Steps cannot be registered on `CreateMultiple`, `UpdateMultiple`, `UpsertMultiple` or `DeleteMultiple` of an elastic table: register on the single-record message, which fires once per record.

## Steps on `CreateMultiple` and `UpdateMultiple`

On a standard table you can register steps on `CreateMultiple` and `UpdateMultiple` (with a table filter), and they merge
with the `Create` / `Update` steps in both directions: a bulk runs the single-record steps once per target, and a plain
`Create` or `Update` (also one reached through `Upsert`, `UpsertMultiple` or a Web API `PATCH`) runs the `*Multiple` steps
with a one-item `Targets`. A bulk is all-or-nothing in one transaction. `Upsert` and `UpsertMultiple` are not events on
standard tables. A step on either that names a standard table is refused, so register on `Create` or `Update`. A step on
`Upsert` with no table filter is still accepted, but it never fires for standard tables.

- `Targets` replaces `Target`; images come only from `PreEntityImagesCollection` / `PostEntityImagesCollection`, one per
  target, and an image on an asynchronous or webhook `*Multiple` step is refused.
- An `UpdateMultiple` step with filtering attributes fires when any target carries one of them.
- Only changes to the shared `Entity` persist from a `*Multiple` step in a single write; changes to the parameter
  collections are not carried over.
- Asynchronous steps queued inside a bulk carry the bulk context as `ParentContext`, so their payloads grow with the bulk.
- A bulk message called from plug-in code is refused.

The rules, rulings and unverified points are in [Bulk operations](bulk-operations.md).

## Native plug-ins

A native plug-in is .NET code built on `Xrmd.Plugins`, xrmverse's own plug-in API (Apache 2.0), with no Microsoft SDK. It is
registered with the same rows, CLI, Web API and MCP as a plug-in built on the Microsoft SDK, and it runs the same way: on
stages 10, 20 and 40 (synchronous and asynchronous) and as the main operation of a [custom API](custom-apis.md), with the same
images, trace, depth limit, timeout, transaction and error mapping. It runs in both kinds of organization (see
[Where they run](#where-they-run)).

### Write one

A class library for `net10.0` that references the `Xrmd.Plugins` package; a plug-in is a public class with a public parameterless
constructor that implements `IXrmPlugin`. This one, on a pre-operation step of `Create` of `account`, fills the account number
from the step's configuration:

```csharp
using Xrmd.Plugins;

namespace Acme.Plugins;

public sealed class SetAccountNumber : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        if (context.Target is { } account && account.Get<string>("accountnumber") is null)
        {
            account["accountnumber"] = context.Configuration ?? "unassigned";
            context.Log.Write($"Account number set to {account["accountnumber"]}.");
        }
        return Task.CompletedTask;
    }
}
```

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Xrmd.Plugins" Version="1.0.0" />
  </ItemGroup>
</Project>
```

Until `Xrmd.Plugins` and `Xrmd.Plugins.Testing` are on nuget.org, pack them from the source (`dotnet pack
src/Xrmd.Plugins -o packages` and `dotnet pack src/Xrmd.Plugins.Testing -o packages`) and add the folder as a package
source (`dotnet nuget add source ./packages --name xrmverse-local`).

A native plug-in is one assembly. The assemblies it references are resolved from the server: `Xrmd.Plugins` and the .NET
libraries are the supported surface. An assembly the server does not have makes the plug-in fail to load (the doctor's
plug-in assembly check names it); do not reference other assemblies of the server, which can change in any release.

### Register it

```bash
xrmd plugin register bin/Release/net10.0/Acme.Plugins.dll
xrmd plugin step add --type Acme.Plugins.SetAccountNumber --message Create --entity account --stage 20 --config AC-0001
```

Through the Web API or MCP the rows are those of [Registration](#registration): a `pluginassembly` with the DLL's `content`, a
`plugintype` with the class's full name as `typename`, and a `sdkmessageprocessingstep` whose `configuration` the plug-in reads
as `PluginContext.Configuration`. `xrmd plugin register` lists the plug-in types of the assembly from its metadata, without
loading it. A solution that carries a native plug-in assembly, its types and its steps imports and exports like any other, in
both kinds of organization (see [Solutions](solutions.md)).

An assembly that references `Xrmd.Plugins` is native; it cannot also reference the Microsoft SDK. It must be built against the
same major version of `Xrmd.Plugins` as the server's (1.x today). Each rule is checked at registration, with HTTP 400
`0x80040203`:

| Registration | Answer |
|---|---|
| A native assembly that references the Microsoft SDK | `The assembly '<name>' references Xrmd.Plugins and the Microsoft SDK (<names>): a plug-in assembly is built on one of them only.` |
| A native assembly built against another major version | `The assembly '<name>' is built against Xrmd.Plugins <version>; this server accepts plug-ins built against Xrmd.Plugins 1.x.` |
| A `plugintype` whose class has no public parameterless constructor | `Plug-in type '<type>' in assembly '<name>' has no public parameterless constructor: a native plug-in reads its configuration from PluginContext.Configuration.` |
| A `plugintype` that is not a plug-in class of the assembly | `Plug-in type '<type>' was not found in assembly '<name>' or does not implement Xrmd.Plugins.IXrmPlugin.` |
| A `plugintype` with `isworkflowactivity` true | `A native plug-in assembly has no custom workflow activities.` |

The web admin's Plug-ins page shows each assembly's kind; a client reads it with `GET
pluginassemblies(<id>)/Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKind()`, which answers `Kind` `Native`,
`MicrosoftSdk` or `Unknown` (content that is not a .NET assembly). The function is xrmverse's own; Dataverse has none.

```http
GET /api/data/v9.2/pluginassemblies(<id>)/Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKind()
```

```json
{
  "@odata.context": "https://org.example.com/api/data/v9.2/$metadata#Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKindResponse",
  "Kind": "Native"
}
```

The assembly's row is read as the caller, so a missing row answers as a Retrieve does (404 `0x80040217`), and a path whose
segment is not `pluginassemblies(<id>)` answers 400 `0x80040203`. The kind is read from the assembly's metadata: nothing is
loaded to answer it.

### Test one

`Xrmd.Plugins.Testing` runs a native plug-in in a unit test, with no server: it builds the `PluginContext`, keeps records in
memory, collects the log and runs the plug-in as the server does (a new instance, the step timeout, the values the server
accepts). This xUnit test runs the plug-in of [Write one](#write-one):

```csharp
using Acme.Plugins;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;
using Xunit;
using Record = Xrmd.Plugins.Record; // Xunit has a Record type too

namespace Acme.Plugins.Tests;

public sealed class SetAccountNumberTests
{
    [Fact]
    public async Task Fills_the_account_number_from_the_configuration()
    {
        var builder = new PluginContextBuilder("Create", PipelineStage.PreOperation)
            .Target(new Record("account") { ["name"] = "Alder Works" })
            .Configuration("AC-0001");
        var context = builder.Build();

        await PluginRunner.RunAsync<SetAccountNumber>(context);

        Assert.Equal("AC-0001", context.Target!["accountnumber"]);
        Assert.Equal("Account number set to AC-0001.", Assert.Single(builder.Log.Lines));
    }
}
```

The test project references the plug-in project, `Xrmd.Plugins.Testing` (which brings `Xrmd.Plugins`) and xUnit:

```xml
<ItemGroup>
  <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.11.0" />
  <PackageReference Include="xunit" Version="2.9.3" />
  <PackageReference Include="xunit.runner.visualstudio" Version="4.0.1" />
  <PackageReference Include="Xrmd.Plugins.Testing" Version="1.0.0" />
  <ProjectReference Include="../Acme.Plugins/Acme.Plugins.csproj" />
</ItemGroup>
```

What the kit gives, in the namespace `Xrmd.Plugins.Testing`:

| Type | What it does |
|---|---|
| `PluginContextBuilder` | Builds a `PluginContext` for a message and a stage: `Target` or `TargetRef`, `Table`, images (`PreImage`, `PostImage`), the `Input`, `Output` and `Shared` bags, `Asynchronous`, `Caller` (`DefaultCaller` otherwise), `Depth` (1), `Configuration`, and the record services (`Records` for both unless `RecordsAsCaller` or `RecordsAsSystem` sets another). `SecureConfiguration` is always null, as on the server. `Build()` may be called again. |
| `InMemoryRecordService` | An `IRecordService` over rows in memory: `Seed`, `Get` and `Rows` (copies), `Calls` (every call, a refused one too), `Associations`, `Refusal` (answers a call with a `RecordServiceException`), `QueryHandler`, `FetchXmlHandler` and `Handle(message, …)` for what it does not run itself. It answers with the server's codes and texts (a duplicate, a missing record, a refused value, a malformed query) and runs typed queries (filters, the fifteen comparisons, sorts, `Distinct`, `Top`, pages). |
| `TestPluginLog` | The `IPluginLog` of the context; `Lines` holds what the plug-in wrote. |
| `PluginRunner` | `RunAsync(plugin, context)` and `RunAsync<TPlugin>(context)` (a new instance) with the server's default timeout (`DefaultTimeout`, 120 seconds) and failure texts; after a run that succeeded it checks the values the plug-in left in the context. After a timeout the plug-in may keep running and changing the context. |
| `PluginValues` | `Check(context)` and `Check(key, value)`: the values the server accepts, refused with the server's texts. |

What it does not run:

- Joins, FetchXML and messages without a handler: each throws `NotSupportedException`; answer them with `QueryHandler`,
  `FetchXmlHandler` or `Handle`.
- No pipeline steps (a call of `Records` runs no other plug-in), no security, no transaction (nothing is rolled back when a call
  or the plug-in fails) and no system columns: a Retrieve or a query returns the primary key (a distinct query only when it
  names it) and the columns that hold a value.
- No schema: the kit does not know the tables and columns, so the server's refusals that need them (an unknown table or column,
  a value that does not fit its column) do not happen in it. It names the primary key `<table>id`, the key
  of a table of your own; the server names a table's own key (an activity's is `activityid`).
- Text compares ignoring case.
- Sorts and range comparisons on `Guid` values, the primary key included, use the .NET `Guid` order, which differs from
  SQL Server's.

### The context

`ExecuteAsync` gets a `PluginContext` for one execution. Changes to `Target`, `Input`, `Output` and `Shared` are read back when
it returns (and before each call of `Records`); the images are copies.

| Member | Content |
|---|---|
| `Message` | The message being run: `Create`, `Update`, a custom API's name… |
| `Stage` | `PreValidation` (10), `PreOperation` (20), `MainOperation` (30, a custom API's plug-in) or `PostOperation` (40) |
| `IsAsynchronous` | True on an asynchronous step, which runs after the operation has committed |
| `TableName`, `RecordId` | The table and the record the message runs on, or null |
| `Target`, `TargetRef` | `Input["Target"]` when it is a `Record` (the same object) or a `RecordRef` (on a delete, for example) |
| `PreImages`, `PostImages` | The registered images by alias |
| `Input`, `Output` | The message's input and output parameters |
| `Shared` | Values shared with the other steps of the same operation |
| `Caller` | `UserId`, `InitiatingUserId`, `BusinessUnitId`, `OrganizationId`, `OrganizationName` |
| `Depth` | 1 for a client's request, one more for each call made from a step |
| `CorrelationId` | The id shared by a request and every operation it causes |
| `Configuration` | The step's `configuration` |
| `SecureConfiguration` | Always null (see [Known issues](../../known-issues.md#pipeline-workflows-and-integrations)) |
| `Records` | An `IRecordService` that runs messages as the calling user, in the operation's transaction |
| `RecordsAsSystem` | The same, as SYSTEM |
| `Log` | The step's trace: each `Write` is a line of `plugintracelog.messageblock` (see [Trace](#trace)) |

`IRecordService` has `CreateAsync`, `RetrieveAsync` (null columns: all), `UpdateAsync`, `DeleteAsync`, `AssociateAsync`,
`DisassociateAsync`, `QueryAsync` (FetchXML, or a typed [query](#queries)) and `ExecuteAsync` (any message by name, with a
`ParameterBag`). Each call runs
the steps of its message one level deeper, as a call from an SDK plug-in's organization service does.

### Values

A native plug-in reads and writes these values:

| `Xrmd.Plugins` value | Column type or Web API value |
|---|---|
| `string` | Text, multiline text |
| `bool` | Yes/no |
| `int`, `long` | Whole number, big integer |
| `double`, `decimal` | Floating point number, decimal number |
| `Guid` | Unique identifier |
| `DateTime` | Date and time |
| `byte[]` | Binary values |
| `Money` | Currency |
| `Choice`, `ChoiceList` | Choice, choices (multi-select) |
| `RecordRef`, `RecordRefList` | Lookup (`_<column>_value`, `@odata.bind`), a list of references (the related records of an associate) |
| `Record`, `RecordList` | A record (an entity in the Web API), a collection of records (`value` of a query) |
| `AliasedValue` | A value of a linked table in a FetchXML result |

Other values are not visible to a native plug-in and are kept as they are. `Record.Get<T>(column)` returns the default of `T`
for an absent or null column and the value when it is a `T`; between `int`, `long`, `double` and `decimal` it converts the
number; any other type throws `InvalidCastException`. A value of another type that the plug-in puts in `Target`, `Input`,
`Output` or `Shared` fails the step with HTTP 400 `0x80040265`
`The value of '<key>' has type <type>, which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.`, and a
record or list that holds itself with `The value of '<key>' contains itself, which a native plug-in cannot pass.`

### Shared variables

In an organization that uses the Microsoft SDK, every value `Xrmd.Plugins` has a type for crosses between native plug-ins and
plug-ins built on the Microsoft SDK of one chain, both ways, at every stage, synchronous and asynchronous; the last writer of a key
wins, with the type its kind gives the value. A value an SDK plug-in sets that has no such type (an array, a class of its own) is
visible to SDK plug-ins only and is kept unchanged across native steps; a native plug-in cannot set one (see [Values](#values)).

| Set by | Seen by the other kind |
|---|---|
| `string`, `int`, `long`, `bool`, `double`, `decimal`, `Guid`, `DateTime` | The same type and value |
| `Money` (native) or `Money` (SDK) | `Money` (SDK) or `Money` (native) |
| `Choice` (native) or `OptionSetValue` (SDK) | `OptionSetValue` (SDK) or `Choice` (native) |
| `RecordRef` (native) or `EntityReference` (SDK), with its name | `EntityReference` (SDK) or `RecordRef` (native), with its name |
| `Record` (native) or `Entity` (SDK) | `Entity` (SDK) or `Record` (native) |
| `ChoiceList` (native) or `OptionSetValueCollection` (SDK) | `OptionSetValueCollection` (SDK) or `ChoiceList` (native) |
| `RecordRefList` (native) or `EntityReferenceCollection` (SDK) | `EntityReferenceCollection` (SDK) or `RecordRefList` (native) |
| An SDK value with no `Xrmd.Plugins` type, such as an `int[]` | Not seen; kept unchanged for the SDK plug-ins that follow |

A native plug-in sees the shared variables of its own execution; it has no parent context.

### Queries

`Records.QueryAsync` takes a FetchXML string or a typed `Query`: a table, its columns (null: every column), a filter, sorts,
joins, `Distinct`, `Top` and paging (`PageSize`, `Page`, `PagingCookie`, the cookie of the previous `RecordList`).

```csharp
var query = new Query("contact") { Columns = ["fullname"], Top = 10 }
    .Where("lastname", Comparison.BeginsWith, "Ad")
    .Where("statecode", Comparison.Equal, 0)
    .OrderBy("lastname");
var account = new Join("account", "parentcustomerid", "accountid") { Alias = "a" };
account.Columns.Add("name");
account.Filter.Where("address1_city", Comparison.Equal, "Lyon");
query.Joins.Add(account);
foreach (var contact in await context.Records.QueryAsync(query, cancellationToken))
    context.Log.Write($"{contact["fullname"]}: {((AliasedValue)contact["a.name"]!).Value}");
```

- `Comparison`: `Equal`, `NotEqual`, `GreaterThan`, `GreaterOrEqual`, `LessThan`, `LessOrEqual`, `Like`, `NotLike`, `BeginsWith`,
  `EndsWith`, `In`, `NotIn`, `Between`, `Null`, `NotNull`.
- A `Filter` matches all its conditions and nested filters (`FilterMode.All`, the default) or any of them (`FilterMode.Any`).
- A `Join` goes from a column of the table it joins from (`FromColumn`) to a column of its table (`ToColumn`), inner or outer
  (`JoinMode.Outer`), with its own columns (none by default), filter and joins. A joined column comes back as an `AliasedValue`
  under `<alias>.<column>`; the alias defaults to the joined table's name.
- Condition values: text, numbers, yes/no, `Guid`, `DateTime`, `Choice`, `Money`, `RecordRef`.

A query that cannot run is refused before it runs, with `RecordServiceException` `0x80040203`:

| Query | Message |
|---|---|
| A condition value of another type | `The condition on '<column>' has a value of type <type>, which a query cannot compare.` |
| One `Filter` or `Join` object in more than one place | `A filter appears more than once in the query.` (or `A join …`): build a new object for each place |
| A `Filter` or `Join` that holds itself | `A filter of the query contains itself.` (or `A join …`) |
| Filters nested more than 32 levels, joins more than 10 | `Filters are nested more than 32 levels deep.`, `Link-entities are nested more than 10 levels deep.` |
| A null condition, filter, sort, join, column or list of values | A message that names the part, for example `A filter of the query holds a null condition.` |
| A `Comparison` outside the list | `The comparison <number> is not a comparison of a query.` |

These refusals come before the call reaches the server: caught, they leave the transaction usable.

The server answers the rest as it answers the same query in FetchXML, with the same codes and messages: for example
`Between` with one value is `0x80040203` `Operator Between on attribute '<column>' requires exactly two values, got 1.`, and an
unknown column is refused. Such a refused query is a failed call of `Records` and dooms the transaction, as
[Errors and limits](#errors-and-limits) says.

### Errors and limits

- `PluginException` → rollback and HTTP 400 with its message and its error code, by default `0x80040265`.
- A value a native plug-in cannot pass fails a call of `Records` with `RecordServiceException` `0x80040216` (the plug-in can
  catch it), and fails the step with HTTP 400 `0x80040265` when the plug-in leaves it in `Target`, `Input`, `Output` or `Shared`.
- A refused call of `Records` or `RecordsAsSystem` throws `RecordServiceException` with the code and the message of the
  refusal; not caught, it fails the step with HTTP 400 and that code. Caught inside the transaction, the transaction is still
  doomed, as for an SDK plug-in: the request fails with HTTP 500 `0x80040224` "There is no active transaction. …" (see
  [Sandbox and limits](#sandbox-and-limits)). Outside the transaction (stage 10 of a first-level request, an asynchronous
  step) a caught refusal has no consequence.
- Any other exception → rollback and HTTP 500 `0x80040224`
  `Unexpected exception from plug-in (ExecuteAsync): <type>: <exception type>: <message>`.
- A plug-in that cannot be loaded or created (its constructor throws, the class is no longer in a new `content`) → HTTP 500 `0x80040224` `The plug-in type '<type>' could not be loaded: …`, for example
  `Plug-in type '<type>' was not found in assembly '<name>' or does not implement Xrmd.Plugins.IXrmPlugin.` or
  `The assembly content is not a native plug-in assembly.`
- The timeout (`Pipeline:PluginTimeoutSeconds`, default 120) cancels the `CancellationToken`; when it passes, the step fails
  with HTTP 500 `0x80040224` "The plug-in execution failed because the operation has timed-out at the Sandbox Host." and the
  transaction rolls back, also if the plug-in ignores the token. A call of `Records` after the execution has ended fails with
  `RecordServiceException` `0x80040224`. The constructor runs before the timeout starts: keep it short and do the work in
  `ExecuteAsync`.
- `IRecordService` runs one call at a time: calls started together (`Task.WhenAll`) wait for each other, because they share
  the operation's connection and transaction.
- The `cancellationToken` of an `IRecordService` call cancels that call alone and throws `OperationCanceledException`. Cancelled
  before it runs, or while it waits for its turn, the call has no consequence. Cancelled while it runs, it counts as a failed
  call: inside the transaction the request fails with HTTP 500 `0x80040224` "There is no active transaction. …", as for a
  caught refusal.
- A plug-in whose `ExecuteAsync` returns `null` instead of a task fails the step with HTTP 500 `0x80040224`
  `Unexpected exception from plug-in (ExecuteAsync): <type>: System.InvalidOperationException: ExecuteAsync returned null instead of a task; …`.
- `Records` runs as the calling user (as SYSTEM when the message runs internally), `RecordsAsSystem` as SYSTEM.
- Depth 8 at most (`0x80044182`), a new instance per execution, one collectible load context per assembly (replaced when its
  version changes) and no security sandbox, as for SDK plug-ins.

### Where they run

| Organization | Native plug-ins |
|---|---|
| On the Microsoft SDK | Beside SDK plug-ins, on the same steps, in rank order; a change, a shared variable, a nested write or a failure of one kind is seen by the other |
| On the xrmverse SDK | The in-process path; no Microsoft assembly is loaded |

In a chain that mixes the kinds, a native step's change to `Target` reaches the caller's record in place, as an SDK step's does
(an SDK plug-in that creates a record reads the change in its own entity afterwards), and a native custom API main operation's
change to its input is seen at stage 40, also after a nested call. Shared variables cross as [Shared variables](#shared-variables)
says.

### On Dataverse

A native plug-in does not run on Dataverse. Use webhooks when the same code must also serve Dataverse.

## See also

- [Webhooks](webhooks.md)
- [Custom APIs](custom-apis.md)
- [Classic workflows](workflows.md)
- [Bulk operations](bulk-operations.md)
- [Installing the Microsoft SDK](../administrator/microsoft-sdk.md)
