# Web API audit and access golden dumps (S.2f6c4a)

What `tests/Xrmd.Integration.Tests/WebApiAccessAuditProbeTests.cs` saw of the Web API's audit operations
(`GET audits({id})/Microsoft.Dynamics.CRM.RetrieveAuditDetails`, `GET RetrieveRecordChangeHistory(…)`,
`GET RetrieveAttributeChangeHistory(…)`, `POST DeleteRecordChangeHistory`, `POST DeleteAuditData`), its access operations
(`GET systemusers({id})/` and `teams({id})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(…)`,
`GET RetrieveSharedPrincipalsAndAccess(…)`, `POST GrantAccess`, `POST ModifyAccess`, `POST RevokeAccess`) and the MCP tool
`get_audit_history`: what a step, a webhook and a queued job see of the three share actions, what each route answers, which
outcome each input gets, and what `$metadata` declares for them. They were captured on the code before those routes send
their requests through the organization service's model door (plan S.2f6c4a, Task 1). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once
and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- the probe's own tables, made once if missing and kept (`WebApiAccessAuditProbeTests.EnsureTablesAsync`):
  - `new_f6c4audited`, user-owned, auditing on: `new_name`, `new_text` (text), `new_whole` (whole number), `new_choice`
    (choice: One, Two), `new_choices` (choices: Alpha, Beta, Gamma), `new_money` (Currency, precision 2), the lookup
    `new_sharedid` to `new_f6c4shared` (relationship `new_f6c4shared_new_f6c4audited`) and the N:N
    `new_f6c4audited_shared` with `new_f6c4shared`;
  - `new_f6c4shared`, user-owned: `new_name`;
- in `Answers_are_todays` only: the column `new_dropped` of `new_f6c4audited`, made before the arrangement and deleted
  after its changes, and the table `new_f6c4gone` (user-owned, auditing on), made, written to and deleted after its
  changes;
- the organization's auditing switched on for `Answers_are_todays` and `Faults_are_todays`
  (`AuditReadProbeTests.SetOrganizationAuditAsync`) and set back to what it was in a `finally`;
- users made in SQL with fixed ids and object ids, each with a role of its own, an owner team with a role of its own, and
  roles with no privilege whose privileges change through the organization service (`AddPrivilegesRole`,
  `RemovePrivilegeRole`). `Faults_are_todays` sends each case as four callers: the administrator, a member with Global
  create, read, write, delete, append, append to, share and assign on `new_f6c4audited` and the audit privileges
  (`PrivilegeNames.Audit`, Global), a member with Basic read on `new_f6c4audited` only, and the non-member of
  `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to, and the
  test plug-in `ContextDumpPlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- audit rows: those the arranged writes make, each write's row given a fixed `createdon` one second after the previous
  one (`AuditReadProbeTests.Stamper`, which also checks that each write made at most one row on the watched records); the
  rows of the role privileges of depth 4 and 9 are a Global row whose stored `depth` is then changed in SQL; the
  DeleteAuditData cases use four rows written in SQL with fixed ids, one in each quarter of 2002, on a record id of the
  probe's own, after checking that no other audit row older than 2003 exists;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit;
- for MCP, the client of `McpTests.ConnectAsync` as the administrator.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6c4{n:D4}` (the `f6c4` range, used by no earlier probe): contexts 0000 to
0499, answers 0500 to 1499, faults 1500 to 2999; 3000 to 6999 and 7000 to 7499 are kept for the tests of Tasks 2 and 4
(the unit tests' in-memory ids 9100 to 9299 are outside the database ranges).

**Cleanup.** Before each test, the class removes by id what a stopped run may have left in the test's fixed-id range: the
share rows naming an id of the range, the N:N rows, the rows of `new_f6c4audited` and `new_f6c4shared`, the audit rows
whose record or own id is in the range, the team role assignments, and the users, teams and roles with their role
assignments and role privileges (`WebApiRelationProbeTests.ForgetPrincipalsAsync`); `Contexts_are_todays` also removes its
webhook endpoint. In a `finally`, each step in a `try`/`finally` of its own, by id: the steps the test registered (by the
ids their registration returned) and the plug-in types it registered, then the step registry is invalidated; the webhook
endpoint, its steps and its secret; the same kinds of rows as before the test, for the ids the test took; the column
`new_dropped` and the table `new_f6c4gone` when they exist; the `pb_pipe2log` rows and the `asyncoperation` rows that were
not there before the test (the ids read before, deleted one by one). The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

Ids are written by role (`kit.Name`, `GuardKit.Normalize`): `{a:row}`, `{a:audit of the row, administrator}`,
`{a:update}` (an audit row, by the write that made it), `{a:prvReadnew_f6c4shared}`, `{a:sdkmessagefilter GrantAccess of
new_f6c4audited}`… by what they are; `{user}`, `{businessunit}`, `{organization}`, `{empty}` for the kit's own; every
other id numbered `{idN}` in first-seen order (a correlation id, the boundary of a batch answer). The base URL is
`{base}`; an ISO date of 2024 or later `{date}`; an etag `W/"{etag}"`; `versionnumber` `"{version}"` in JSON and
`{version}` in a dump or a queued context; a custom table's object type code in a fault text `OTC={otc}`; the list of
publisher prefixes in a fault text `{prefixes}`. The items of each `OldRolePrivileges` and `NewRolePrivileges` list are
sorted by their normalised text, as SQL Server and PostgreSQL order ids differently. The queued jobs of a case are sorted
by their normalised text (`WebApiBulkProbeTests.OrderedJobsAsync`); share rows by principal id.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets among `OData-Version`,
`Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). Then what the case reads behind it:
`dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, `queued jobs: N`
with each job's message, operation type, state and stored context, `share rows of …: N` and each row (principal, principal
type, table, `accessrightsmask`, `inheritedaccessrightsmask`), and `audit rows left: N` with the ids of the audit rows of
the named records. In `contexts.txt` the steps of one stage have distinct ranks (dumps 1, table-filtered dump 2, webhook
3, table-filtered webhook 4, asynchronous dump 5), so their order is fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees of the share actions. Sections `registrations`, `GrantAccess`, `ModifyAccess`, `RevokeAccess`. |
| `answers.txt` | `Answers_are_todays` | What each route and `get_audit_history` answer. Sections `audit details`, `histories`, `mcp`, `deletes`, `access`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |
| `metadata.txt` | `Metadata_is_todays` | The `$metadata` elements `AuditEndpoints.AddOperations` and `AccessActions.AddOperations` declare. |

### What each case reads

`contexts.txt`: the test attempts to register `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at
40 and an asynchronous `ContextDumpPlugin` step at 40 on GrantAccess, ModifyAccess and RevokeAccess; then a
`ContextDumpPlugin` step and a webhook step at 40 on each of the three with the table `new_f6c4audited`. The outcome of
each attempt is in section `registrations`; what each case reads behind it is in the case's section.

- **registrations**: one line per attempted registration: its outcome.
- **GrantAccess**, **ModifyAccess**: as the administrator, on one row of `new_f6c4audited`, for a user and for a team: a
  single right, several rights and `None`, with `Target` as `@odata.id`, as `@odata.id` with a full URL and in the entity
  form.
- **RevokeAccess**: a user (`Target` as `@odata.id`), a team (`Target` in the entity form), a user that holds no share
  (`Target` as `@odata.id` with a full URL, `Revokee` as `@odata.id`).

`answers.txt`, as the administrator. The arrangement, each write stamped: a create of a `new_f6c4audited` row with every
column set, an update of every column, an update of every column to null, an associate and a disassociate on the N:N, a
share of `ReadAccess` to a user, then a ModifyAccess to each other single right, a grant of `ReadAccess, WriteAccess`, a
revoke, a share of three rights to a team, four privileges added to a role (Basic, Local, Deep, Global), one removed, two
privileges added to another role (their stored depths then changed to 4 and 9), the column `new_dropped` deleted, then a
create and an update of a `new_f6c4gone` row and the table deleted. The line `arranged:` lists the stamped audit rows.

- **audit details**: RetrieveAuditDetails of every stamped audit row, then of the create, the update, the update to null
  and the create of the `new_f6c4gone` row with `Prefer: odata.include-annotations="*"`.
- **histories**: RetrieveRecordChangeHistory of the row (with the annotations, page 1 and page 2 of five rows with the
  total, a page past the end); RetrieveAttributeChangeHistory of each column, `new_sharedid` and `new_dropped` included,
  with the annotations and paged by one row; the histories of the two roles; the history of the `new_f6c4gone` row with
  `Target` as `@odata.id` and in the entity form.
- **mcp**: `get_audit_history` of the row (`take` 50 and 2), of `new_text`, of `new_dropped`, of the two roles and of the
  `new_f6c4gone` row: `isError` and the text of the answer.
- **deletes**: DeleteRecordChangeHistory of a row with two audit rows, of the same row again and of a record without audit
  rows; DeleteAuditData with an `EndDate` on the last day of a quarter, the same again, and a date without time; after
  each, the audit rows left.
- **access**: RetrieveSharedPrincipalsAndAccess with no share; for a user and for a team, RetrievePrincipalAccess with no
  share, after a ModifyAccess to each single right and to four rights, then RetrieveSharedPrincipalsAndAccess; with
  `Target` in the entity form; RetrievePrincipalAccess of the user on a row the user owns and of the administrator; then
  ModifyAccess with an `AccessMask` in another casing, with spaces, every shareable name, a name given twice, a number as
  a string, an unknown name, an empty element, an empty string, `CreateAccess`, a JSON number and null, each followed by
  the share rows.

`faults.txt`:

- **http**: for each route the valid request and the inputs that differ by one. RetrieveAuditDetails: an unknown audit id,
  a key that is not a GUID, a key in braces, no key, bound to another set, an unknown set, the name in another casing,
  without the namespace. RetrieveRecordChangeHistory: `Target` inline, as `@odata.id` with a full URL, in the entity form,
  in the entity form with another column, with another property, of an unknown set, with a key that is not a GUID, a
  string, not JSON, null, of a record without audit rows, missing, given twice; an unknown parameter, the parameter in
  another casing, a pair without a value, an alias the query lacks; `PagingInfo` given, first, null, with `@odata.type`,
  with an unknown property, with a string `Count`, not an object, with a cookie xrmverse did not write, given twice (as an
  alias and inline), with `Count` 5001; the name in another casing, with the namespace, no parameter list, POST.
  RetrieveAttributeChangeHistory: `AttributeLogicalName` double-quoted, as an alias, first, unquoted, a number, null,
  empty, missing, given twice, an alias the query lacks; `PagingInfo` given twice (as an alias and inline); `Target` of an
  unknown set, with another property, in the entity form with another column; a column the table does not have; `Target`
  missing, with `AttributeLogicalName` a number; `PagingInfo` not an object with `AttributeLogicalName` missing.
  DeleteRecordChangeHistory: a record without audit rows, `Target` as `@odata.id`, with another column, of an unknown
  table, without its key, a string, null, missing, a body that repeats the key `Target`; an instance annotation, an
  unknown parameter, a body that is not JSON, an empty body. DeleteAuditData: `EndDate` in 2001, with an offset, without
  seconds, with fractions, not a date, a number, without a zone, null, missing, a body that repeats the key `EndDate`; an
  unknown parameter, an empty body, GET. RetrievePrincipalAccess: of a user and of a team; `Target` inline, as `@odata.id`
  with a full URL, in the entity form, in the entity form with another column, with another property, of an unknown set,
  of a row that does not exist, null, missing, given twice; an unknown parameter, an alias the query lacks; a principal
  that does not exist, bound to another set, to an unknown set, a key that is not a GUID, no key, the name in another
  casing, unbound. RetrieveSharedPrincipalsAndAccess: `Target` in the entity form, with another property, in the entity
  form with another column, of an unknown set, of a row that does not exist, of a table without shares, missing, given
  twice; an unknown parameter, an alias the query lacks, the name in another casing. GrantAccess and ModifyAccess: a team,
  `Principal` as `@odata.id`, `Target` in the entity form, with another property, in the entity form with another column,
  of an unknown set, of a row that does not exist, a string, null, missing; `PrincipalAccess` missing (and with `Target`),
  null, not an object, with `@odata.type`, with another property, without `AccessMask`, without `Principal`, with an
  unknown `AccessMask` and no `Principal`; `AccessMask` an unknown name, `None`, `CreateAccess`; `Principal` of another
  table, that does not exist, a string; `Target` of a table without shares; a body that repeats the key `Target` and one
  that repeats `PrincipalAccess` (a second value that differs); an unknown parameter, an instance annotation, `Revokee` in
  place of `PrincipalAccess`, a body that is not JSON, an empty body, the name in another casing, with the namespace, GET.
  RevokeAccess: a user, a team, a principal without a share, `Revokee` as `@odata.id`, of another table, that does not
  exist, null, missing; `Target` missing, of a row that does not exist, of an unknown set, a string, null, in the entity
  form; a body that repeats the key `Target` and one that repeats `Revokee` (a second value that differs);
  `PrincipalAccess` in place of `Revokee`, an unknown parameter, an empty body. Each case as the four callers (`=== as …
  ===`), on a row, an audit row, a team share and the four 2002 audit rows arranged again for each caller; after the
  caller's cases, the share rows and the audit rows left.
- **batch**: each of the ten routes alone in a change set and as a batch request outside a change set, then each POST
  route in a change set followed by a POST with an invalid value: the batch answer, then the share rows of the batch row
  and the audit rows left.
- **organization service**: through the organization service's SDK member, the ten messages under the migration lock
  (`=== under the migration lock ===`) and in an open change set (`=== in a change set ===`, not committed); each outcome
  on one line followed by the share rows and the audit rows left, then the state after the change set and the queued jobs.

`metadata.txt`: the `ComplexType`, `EnumType`, `Function`, `Action`, `FunctionImport` and `ActionImport` elements whose
name `AuditEndpoints.AddOperations` or `AccessActions.AddOperations` declares, as written, in document order.

## Findings

- **The requests as the routes build them.** RetrieveAuditDetails is a `RetrieveAuditDetailsRequest` with `AuditId`
  (`Guid`). RetrieveRecordChangeHistory and RetrieveAttributeChangeHistory are plain `OrganizationRequest`s filled in the
  order of the URL's parameter list, a parameter given as `null` left out: `Target` (`EntityReference`, from `@odata.id`
  or the entity form), `AttributeLogicalName` (`String`), `PagingInfo` (`PagingInfo`). DeleteRecordChangeHistory holds
  `Target` (`EntityReference`, the entity form only; instance annotations skipped) and DeleteAuditData `EndDate`
  (`DateTime`, UTC, an offset applied). RetrievePrincipalAccess is a `RetrievePrincipalAccessRequest` holding `Target`
  then `Principal` (the bound user or team) whatever the URL; RetrieveSharedPrincipalsAndAccess a
  `RetrieveSharedPrincipalsAndAccessRequest` with `Target`; GrantAccess and ModifyAccess their typed requests holding
  `Target` then `PrincipalAccess` (`PrincipalAccess`), and RevokeAccess `Target` then `Revokee`, whatever the order of the
  body. Read into the model, each holds the same names in the same order: `RecordReference`, `QueryPaging`,
  `PrincipalAccessValue`, the `String`, `Guid` and `DateTime` values unchanged.
- **The model request and the SDK request.** GrantAccess, ModifyAccess and RevokeAccess sent as a model request and as
  the SDK request gave the same outcomes of the kinds `contexts.txt` records.
- **The model answers.** RetrieveAuditDetails `AuditDetail` (`AttributeAuditEntry`, `RelationshipAuditEntry`,
  `ShareAuditEntry`, `RolePrivilegeAuditEntry`); the two histories `AuditDetailCollection` (`AuditEntryCollection`);
  DeleteRecordChangeHistory `DeletedEntriesCount` and DeleteAuditData `PartitionsDeleted` (`Int32`);
  RetrievePrincipalAccess `AccessRights` (`AccessMask`); RetrieveSharedPrincipalsAndAccess `PrincipalAccesses`
  (`PrincipalAccessValue[]`).
- **What the model entries do not carry.** The writer writes `InvalidNewValueAttributes` `[]` and `LocLabelLanguageCode`
  `0` for every attribute detail, and `InvalidNewPrivileges` `[]` for every role privilege detail, on every route and in
  `get_audit_history` (`answers.txt`).
- **The texts of the enumerations.** `AccessMask` and the SDK's `AccessRights` give the same `ToString()` for every named
  bit, every pair, all of them, none, an unnamed bit (`8`) and an unnamed bit with a named one (`9`), and the same
  `Enum.GetNames` and `Enum.GetValues` in the same order. `PrivilegeScope` and `PrivilegeDepth` give the same text for 0 to
  4 (`Basic`, `Local`, `Deep`, `Global`, `RecordFilter`) and for a value neither names (`9`): the depth 4 is written
  `"RecordFilter"` and the depth 9 `"9"` (`answers.txt`, the role with the depths 4 and 9).
- **`get_audit_history` through the model.** Every detail the probe's histories hold (attribute, relationship, share and
  role privilege details, the depths 4 and 9 included) crossed into the model and back out gives the same writer JSON,
  with and without the formatted values.
- **The routes in a `$batch`.** In a change set, each GET route is refused with 400 ("A GET request is not allowed in a
  change set.") and DeleteRecordChangeHistory and DeleteAuditData with 400 ("… cannot run in a change set: only record
  writes, $ref and actions can."); GrantAccess, ModifyAccess and RevokeAccess run in it and are rolled back with it when a
  later request fails. Outside a change set each route runs.
- **The organization service.** Under the migration lock, the three audit reads and the two access reads run, and
  DeleteRecordChangeHistory, DeleteAuditData and the three share actions are refused with 503. In an open change set, the
  five audit messages are refused with 400 ("… cannot run in a change set: it commits in a transaction of its own."), and
  the access reads and the share actions run.
- **Class time**: about 13 s of test time on SQL Server when the class runs alone (`Metadata_is_todays` 4.2 s,
  `Faults_are_todays` 4 s, `Answers_are_todays` 2.4 s, `Contexts_are_todays` 2.3 s); about 9 s on PostgreSQL. No case uses
  an own database.

## Divergences

The outcome on today's code:

- **The order of role privileges.** The items of `OldRolePrivileges` and `NewRolePrivileges` are listed by privilege id,
  in the order the database sorts ids, which differs between SQL Server and PostgreSQL (the golden files sort them).
- **Operation names in another casing.** RetrieveAuditDetails, RetrieveRecordChangeHistory,
  RetrieveSharedPrincipalsAndAccess, GrantAccess and ModifyAccess in lower case run as the canonical name, while
  RetrievePrincipalAccess in lower case answers 404 (`faults.txt`, section `http`).
- **`Target=null` and an empty parameter list.** `Target=null` answers 400 "Required parameter 'Target' … is missing." for
  RetrieveRecordChangeHistory and "The value of parameter 'Target' … is not valid JSON." for RetrievePrincipalAccess;
  RetrieveRecordChangeHistory and RetrieveSharedPrincipalsAndAccess with an empty parameter list answer 404, while
  RetrieveAttributeChangeHistory and RetrievePrincipalAccess without `Target` answer 400 (`faults.txt`, section `http`).
- **`AttributeLogicalName` empty.** The answer is the organization service's text ("Required parameter
  'AttributeLogicalName' of request … is missing or of the wrong type."), not the route's (`faults.txt`, section `http`).
- **DeleteRecordChangeHistory's `Target`.** Only the entity form is read; `@odata.id` answers 400 ("… must carry
  '@odata.type' naming its entity type.") (`faults.txt`, section `http`).
- **DeleteAuditData's `EndDate` without a zone.** A date and time without an offset is accepted and read as UTC
  (`faults.txt`, section `http`).
- **A column the table does not have.** RetrieveAttributeChangeHistory of such a column answers 200 with an empty
  collection (`faults.txt`, section `http`).
- **A body that repeats a key.** DeleteRecordChangeHistory, DeleteAuditData, GrantAccess, ModifyAccess and RevokeAccess
  answer 400 with the .NET text "Invalid request body: An item with the same key has already been added. Key: … (Parameter
  'key')" (`faults.txt`, section `http`).
