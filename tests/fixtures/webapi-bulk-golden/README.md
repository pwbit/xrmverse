# Web API bulk golden dumps (S.2f6b2b)

What `tests/Xrmd.Integration.Tests/WebApiBulkProbeTests.cs` saw of the Web API's bulk actions bound to an entity set
(`CreateMultiple`, `UpdateMultiple`, `UpsertMultiple` and `DeleteMultiple`, on a standard and on an elastic table): what a
step, a webhook and a queued job see of each action, what a step that changes `Targets` or a target does to the stored rows
and the answer, which outcome each input gets, and what each action answers. They were captured on the code before those
actions go through the organization service's model door (plan S.2f6b2b, Task 1; items 1 to 4 of the plan's Review Focus).
Later tasks keep these files byte-identical. The same write-if-missing rule applies as in the other golden directories: a
missing file is written once and the test fails, and an existing file is never rewritten. `.gitattributes` turns off
line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). The tests use:

- the standard probe table `new_f6bplain` (`WebApiRecordProbeTests.EnsurePlainTableAsync`, entity set `new_f6bplains`:
  `new_name` of 100 characters, `new_text`, the whole number `new_count`);
- the elastic table `new_ed1sensor` (`ElasticEdgeProbeTests.EnsureTablesAsync`: `new_name` of 100 characters, the whole
  number `new_value`, `partitionid`), its rows in the partition `f6b2b-p` or without a partition;
- the elastic table `new_ed2cosmos` (`ElasticMessageProbeTests.EnsureCosmosTableAsync`: `pb_name`, `new_text`, the choice
  `new_choice` with Alpha `100000000` and Beta `100000001`, the lookup `new_accountid` to `account`), and an `account` row
  made by the test;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- the test plug-ins `ContextDumpPlugin`, `TargetsEditPlugin`, `InPlaceOptionPlugin` and `SetAttributePlugin`
  (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`, each step filtered on its table); no plug-in was added or
  changed for this item;
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- callers made by the test with fixed ids and object ids: a member with the privileges (Global create, read, write,
  delete, append and append to on `new_f6bplain` and `new_ed1sensor`), a member without the privileges (one role with
  Basic read on `account`); and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (the lock `MigrationLockTests` loads into a host), so the shared
  organization is never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed
  without a commit.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6b2b{n:D3}` (the `f6b2b` range, used by no earlier probe): contexts 1xx,
steps 2xx, faults 3xx, answers 4xx; 5xx is kept for the tests of Tasks 3 and 4. A CreateMultiple target carries its fixed
id in its primary key; a target without its key, or one a step adds, gets an id from the server, read from the answer's
`Ids`.

**Cleanup.** What the class removes itself, before each case or test and in a `finally`, each step in a `try`/`finally` of
its own: the test's rows by id (`new_f6bplain`, `new_ed1sensor` and `new_ed2cosmos` in every partition, `account`),
including the ids read from an answer's `Ids`; the users and roles by id with their role assignments and role privileges
(by the principal's id); the steps the test registered (by the ids their registration returned) and the plug-in types it
registered, then the step registry is invalidated; the webhook endpoint (id 190), its steps and its secret; the
`pb_pipe2log` rows and the `asyncoperation` rows that were not there before the case (the ids read before the case,
deleted one by one). The class never calls `PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync`
itself; the shared kit's start and dispose do what they do for every test that uses it. Running the class twice in a row
in one database gives the same files and leaves none of the class's rows, principals, steps, types, endpoints, jobs or
log rows.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{a:row 110}`, `{a:member}`… by what they are, `{user}`,
`{businessunit}`, `{organization}`, `{empty}` for the kit's own, every other id numbered `{idN}` in first-seen order
(including an id the server made and a batch response boundary). The base URL is `{base}`; an ISO date of 2024 or later
`{date}`; an etag `W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context; a row
version `{rowversion}`; the date of a webhook body or a queued context `{date}`; the identity tokens `ContextDumpPlugin`
writes for each object (`@obj…`) `@1`, `@2`… per case; a custom table's object type code in a fault text `OTC={otc}`
(it depends on the order the shared organization's tables were created in). An elastic session token is written by the
row whose version it is: `x-ms-session-token: 0:{version} = version of row {a:row 404}` in an answer (also inside a
`$batch` answer) and in an outcome line, `0:{version of row {a:row 110}}` as a value in a dump, a webhook body or a queued
context (`0:{version}` when no row of the case holds that version). A multipart line break is written `\n`.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, `OData-Version`, `Preference-Applied`,
`x-ms-session-token` and the content type when set, and the body as received). The stored rows are read back in SQL by
id after the case (`stored {table} rows: N`, each row's id and the columns named above, by name then partition). The
queued jobs of a case are written by message name, then by the primary entity id of their stored context; the dumps by
their sequence; the webhook bodies in the order received. In `contexts.txt` the steps of one stage have distinct ranks (a
bulk message's step rank 1, 3 or 5, a single-record message's one more), so their order is fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | Review Focus 2. Sections `registrations`, `standard`, `elastic`. |
| `steps.txt` | `Steps_are_todays` | Review Focus 1. Sections `TargetsEditPlugin at 20`, `new_ed2cosmos`, `organization service`. |
| `faults.txt` | `Faults_are_todays` | Review Focus 3. Sections `http` (per caller), `batch`, `organization service`. |
| `answers.txt` | `Answers_are_todays` | Review Focus 4. Sections `CreateMultiple`, `UpdateMultiple`, `UpsertMultiple`, `DeleteMultiple`. |

### What each case reads

`contexts.txt` (Review Focus 2): `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at 40 and an
asynchronous `ContextDumpPlugin` step at 40 on CreateMultiple, UpdateMultiple, Create and Update of `new_f6bplain`, and on
Create, Update, Upsert and Delete of `new_ed1sensor`. Per case: `dumps: N` and each dump (the whole context: the input and
output parameters, `Targets` with its `EntityName`, `Entities`, `MoreRecords`, `PagingCookie`, `TotalRecordCount` and
`TotalRecordCountLimitExceeded`, the parent context, the shared variables, the images, the ids, `IsInTransaction`,
`OwningExtension`), in sequence order; `webhook bodies: N` and each `RemoteExecutionContext` JSON as received; `queued
jobs: N`, each job's message, operation type and state, and its stored context (`asyncoperation.data`, the XML indented);
then the stored rows. The messages the registered steps see for each action are the dumps' `MessageName` and `Stage` in
`contexts.txt`; this README does not restate them.

- **registrations**: a `ContextDumpPlugin` step at 20 (rank 7) registered on UpsertMultiple and Upsert of `new_f6bplain`
  and on CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple of `new_ed1sensor`, one line each: `registered`
  or the registration's fault. A step that registered stays for the cases below, and each case's `dumps: N` counts its
  dumps too, whatever the number.
- **standard**: CreateMultiple of two rows, UpdateMultiple of two stored rows, UpsertMultiple of a new row then a stored
  one: every dump the case wrote, with its parameters and in sequence order.
- **elastic**: CreateMultiple with a target with `partitionid` and one without; UpdateMultiple with a target by key (with
  `partitionid`) and one without; UpsertMultiple of a new row then a stored one, with `partitionid` and without;
  DeleteMultiple of a row by key and one without `partitionid`: every dump the case wrote (its `Target`, `KeyAttributes`
  and output parameters with the session token), in sequence order.

`steps.txt` (Review Focus 1):

- **TargetsEditPlugin at 20**: `TargetsEditPlugin` at stage 20 of CreateMultiple and of UpdateMultiple on `new_f6bplain`
  with each edit (`empty`, `add:new_f6bplain:new_name=…`, `repeat:new_name=…`, `removesecond`, `setid:1:{id}`), and
  `ContextDumpPlugin` at 40 on Create and Update of the table; per case the step's configuration, the request and answer,
  the dumps at 40 and the stored rows (the case's ids, the id a `setid` names and the ids the answer returned). Each case
  first removes the rows it names, by id.
- **new_ed2cosmos**: `InPlaceOptionPlugin` at 40 on Create of `new_ed2cosmos` (configured to set the choice of the target
  named `f6b2b step row1` to Beta in place) and `SetAttributePlugin` at 20 on Create of `new_ed2cosmos`, each with a
  CreateMultiple of two targets; the answer and the stored rows.
- **organization service**: through the organization service's SDK member as the administrator, each with the outcome on
  one line, the caller's `Targets` after the call (per target its `Id`, `KeyAttributes` and attributes in their own order;
  a value that is the instance target 0 holds is marked `(the instance of target 0)`) and the stored rows: a CreateMultiple
  of `new_ed2cosmos` whose two targets share one `OptionSetValue` and one `EntityReference`, with the `InPlaceOptionPlugin`
  step above; a CreateMultiple of `new_ed2cosmos` with the `SetAttributePlugin` step above; a CreateMultiple of
  `new_f6bplain` with `SetAttributePlugin` at 20 on CreateMultiple; an UpdateMultiple of `new_ed2cosmos` whose three targets
  share one `OptionSetValue` and whose second target has a `pb_name` too long. It records what each target and the caller
  hold after the call.

`faults.txt` (Review Focus 3):

- **http**: pairs of inputs that differ by one: a key on the bound route with a malformed and with a valid body, and no key
  with a malformed body; an unknown parameter with `Targets` missing, `Targets` missing alone, and an unknown parameter with
  `Targets`; `Targets` not an array; a target not an object, without `@odata.type`, of another table, with an unknown
  column; on the elastic table a target with an unknown property holding an object and holding a value, and on the
  standard table the property holding an object; a DeleteMultiple target with an extra property and without its key, with
  each one alone; an empty `Targets` for CreateMultiple on each table and for DeleteMultiple; on each table an
  UpsertMultiple repeating an id with a value too long, repeating an id alone, and the value too long alone; on each table
  an UpdateMultiple repeating an id; on each table a CreateMultiple whose second target has a value too long, the elastic one
  also with `Prefer: odata.include-annotations="*"`; DeleteMultiple on the standard table. The same cases as the
  administrator, a member with the privileges, a member without the privileges and the non-member (`=== as … ===`), with
  the stored rows where a case can write one; the arranged rows are made again before each caller.
- **batch**: each of the four actions on each table in a change set, followed by a POST of `new_f6bplain` with an invalid
  value, then the same action alone in a change set: the batch answer and the stored rows afterwards (the arranged rows
  are made again before each); then CreateMultiple on each table as a batch request outside a change set.
- **organization service**: through the organization service's SDK member, on each table, the four actions with two
  targets each, then three inputs the bulk preparation refuses: a CreateMultiple with an empty `Targets`, an UpsertMultiple
  naming one id twice, and a CreateMultiple whose second target is a record of the other table. The three refused inputs
  alone on an ordinary service (`=== neither locked nor in a change set, the refused inputs only ===`), then all seven
  under the migration lock (`=== under the migration lock ===`) and in a change set (`=== in a change set ===`); each
  outcome on one line with the error details of a fault, then the stored rows (the change set is not committed). Reading
  a refused input's line in each block against the same input's line in the others shows which answer it gets in each.

`answers.txt` (Review Focus 4), the stored rows after each case; each case first removes the rows it names, by id, and
makes its own arranged rows:

- **CreateMultiple**: `Ids` in target order on each table (targets given out of id order); a target without its key on
  each table (its id made by the server); with `TargetsEditPlugin` at 20 on CreateMultiple adding a target and removing the
  second target (standard). The session token of the elastic answers.
- **UpdateMultiple**: on each table; on the elastic table one whose last target repeats the first target's id (its two
  rows made again first).
- **UpsertMultiple**: creating then updating on each table; updating then creating on the elastic table.
- **DeleteMultiple**: on the elastic table, a row by key and one without `partitionid`.

## Findings

- **The SDK edge's branch.** A scratch run (not committed) confirmed which of the two paths of
  `OrganizationService.ExecuteAsync(OrganizationRequest)` each action takes on each table. The messages registered steps see are in `contexts.txt`.
- **The prepared request and its `Targets`.** `BulkTargets.Prepare` answers a plain `OrganizationRequest` named after the
  message (not the typed `CreateMultipleRequest` the caller sent; DeleteMultiple answers the caller's request itself), and
  the pipeline's model entry pairs a model request of a bulk name with the same type (`CoreResponses.TypedRequest` of
  `CreateMultiple` is a plain `OrganizationRequest`). The dump at 20 of CreateMultiple on `new_f6bplain` (`contexts.txt`,
  section `standard`) shows `MessageName` `CreateMultiple` and `Targets` an `EntityCollection` with `EntityName`
  `new_f6bplain`, the targets in order, `MoreRecords` False, `PagingCookie` null, `TotalRecordCount` 0 and
  `TotalRecordCountLimitExceeded` False. The scratch run read the members the dump does not write: `MinActiveRowVersion`
  null and `RecordCountLessThanMarv` 0. A new SDK `EntityCollection` and a new model `RecordCollection` hold the same
  values (`TotalRecordCount` 0 in both), and `SdkRecords.ToModel` of the prepared collection reads exactly those values.
- **The model entry's answer.** A model request named `CreateMultiple` on `new_f6bplain` with a `RecordCollection` of two
  records, run through the pipeline's model entry with no mirror registered, is answered with a model response named
  `CreateMultiple` whose only result is `Ids`, a `Guid[]` in target order; `ReadAnswer` returns that response as it is.
- **A bulk action in a `$batch` change set.** The batch refuses the request before it runs, on both tables and for the four
  actions: 400 `0x80040203` ("The request 'POST …/Microsoft.Dynamics.CRM.CreateMultiple' cannot run in a change set: only
  record writes, $ref and actions can."), no error details, nothing stored. Outside a change set a batch request runs the
  action (200, the session token of the elastic one inside the batch answer). Through the organization service's SDK member
  in an open change set, the four actions on `new_ed1sensor` answer 400 ("The elastic table 'new_ed1sensor' does not
  support transactions: it cannot be written in a change set.") with error details naming every target; the outcomes of
  the other inputs are in `faults.txt`, section `organization service`.
- **The in-process cases.** On today's code the organization service's model door takes no bulk name, so the cases the plan
  runs through the door directly (two targets sharing one value; the migration lock; an open change set) are pinned through
  the SDK member here, for Task 3 to compare. The migration lock is set on a `MigrationLock` instance held by the test's own
  organization service rather than on a database of its own: the same `IMigrationLock.Demand` runs, and the class needs no
  own-database organization.
- **Every case of the plan's list was built.**
- **Time of the class**: about 11 s of test time on SQL Server when it creates the probe tables (`Contexts_are_todays`
  8.1 s, `Steps_are_todays` 1.3 s, `Faults_are_todays` 1.4 s, `Answers_are_todays` 0.6 s) and about 4.7 s when they exist;
  about 10 s on PostgreSQL (`Contexts_are_todays` 7.5 s). No case uses an own database.

## Divergences

The outcome on today's code as the administrator (each other caller's outcome is in `faults.txt`):

- **A bulk action in a `$batch` change set** is refused with 400 by the batch on a standard and on an elastic table, and
  nothing of the change set is stored (`faults.txt`, section `batch`).
- **UpdateMultiple repeating an id**: 204, the first target of that id is written and a later one is not; on the elastic
  table the session token is that of the last row written (`faults.txt`, `answers.txt`).
- **UpsertMultiple repeating an id**: 400 ("UpsertMultiple names the '…' record … more than once"), nothing written, on
  both tables.
- **A target the validation refuses**: on the standard table 400 and no row stored; on the elastic table 400 with the
  failed target's error, the other targets stored, and the failed targets in
  `@Microsoft.PowerApps.CDS.ErrorDetails.Plugin.BulkApiErrorDetails` only with `Prefer: odata.include-annotations`.
- **A step at 20 that changes `Targets` of a standard CreateMultiple or UpdateMultiple** (`steps.txt`): `empty` answers
  400 ("needs at least one target"); `add` on CreateMultiple stores the added row and answers its id last, and on
  UpdateMultiple answers 400; `repeat` on CreateMultiple answers 412 with nothing stored, and on UpdateMultiple 204;
  `removesecond` stores and answers the other targets; `setid` on CreateMultiple stores the row under the new id, and on
  UpdateMultiple to an id no row has answers 404 with nothing changed.
- **Two targets sharing one value through the SDK member** (`steps.txt`, section `organization service`): with the
  `InPlaceOptionPlugin` registration above, the two rows are stored with different values of the shared `OptionSetValue`,
  and the caller's shared instance afterwards holds a value other than the one given; the values are in `steps.txt`.
