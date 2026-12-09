# Web API relation golden dumps (S.2f6b2a)

What `tests/Xrmd.Integration.Tests/WebApiRelationProbeTests.cs` saw of the Web API's `$ref` routes (Associate and
Disassociate) and of its delta queries (RetrieveEntityChanges): what a step and a webhook see of each message the routes
send, what a step that changes the request or the change page does to the answer, which check answers each input, and the
change pages outside the plain cases. They were captured on the code before those routes go through the organization
service's model door (plan S.2f6b2a, Task 1; items 1 to 4 of the plan's Review Focus). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once
and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). The tests use:

- the tracked probe table `new_f6b2track` (user-owned, primary column `new_name`, entity set `new_f6b2tracks`), made once if
  missing (`WebApiRelationProbeTests.EnsureTrackTableAsync`) and kept: the text column `new_text`, the secured text column
  `new_secret` (secured in the database), change tracking on. It holds no row but the test's own;
- `pb_project`, `new_tag` and their N:N relationship `new_project_new_tag`, `pb_pipeparent`, `pb_pipe` and the 1:N
  relationship `pb_pipe_pb_parentid_pb_pipeparent` (`TestEntities.EnsureProjectTagAsync` and `EnsurePipeParentAsync`, as
  `RefTests` uses them);
- the elastic table `new_ed1sensor` and its 1:N relationship `new_account_new_ed1sensor` from `account`
  (`ElasticEdgeProbeTests.EnsureTablesAsync`), a row in the partition `f6b2-p`;
- `systemuserroles_association` and `teammembership_association`, with a user, a role (no privilege) and an owner team made
  by the test in the root business unit;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- `Xrmd.TestPlugins.BridgeProbePlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`): its `changes|…` modes
  as `SdkBridgeProbeTests` registers them (no table filter), and the two modes added for this item, registered at stage 20
  of Associate: `related|add={table}:{guid}` (a new reference appended to the held `RelatedEntities` in place) and
  `relationship|replace={schemaName}` (a new `Relationship` put into `InputParameters["Relationship"]`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- callers made by the test with fixed ids and object ids: a member with the privileges (Global read, write, append and
  append to on `pb_project` and `new_tag`, Global read on `new_f6b2track`), a member without the privileges (one role with
  Basic read on `account`), a member with no role, a reader (Global read on `new_f6b2track`, no field permission); and the
  non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (the lock `MigrationLockTests` loads into a host), so the shared
  organization is never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed
  without a commit.

Fixed ids are `d0d0d0d0-0000-4000-8000-00000f6b2{n:D3}` (the `f6b2` range, used by no earlier probe): contexts 1xx, steps
2xx, faults 3xx, pages 4xx; 5xx is kept for the tests of Tasks 2 to 4.

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its own:
the test's rows by id (`new_f6b2track` and its `meta.deleted_record` entries, `pb_pipe`, `pb_pipeparent`, `pb_project`,
`new_tag`, `new_ed1sensor`, `account`); each `new_project_new_tag` link by its pair; the users, roles and teams by id with
their role assignments, role privileges and team memberships (by the principal's id); the steps the test registered (by the
ids their registration returned) and the plug-in types it registered, then the step registry is invalidated; the webhook
endpoint (id 190), its steps and its secret; the `pb_pipe2log` rows and the `asyncoperation` rows that were not there before
the case (the ids read before the case, deleted one by one). A delta case removes its rows by id before it starts and in a
`finally`; before a first sync, `Contexts_are_todays`, `Faults_are_todays` and `Pages_are_todays` remove the `new_f6b2track`
rows of the whole `f6b2` range (and their deletion log entries) by id, the table being this class's own. The class never
calls `PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync` itself; the shared
kit's start and dispose do what they do for every test that uses it. Running the class twice in a row in one database gives
the same files and leaves none of the class's rows, links, principals, steps, jobs or log rows.

**Delta arrangement.** A delta case first takes a token (a tracked read of `$select=new_name` to its `@odata.deltaLink`),
then makes its changes, then reads from that token, so it sees only its own rows. A first sync runs after the cleanup, when
the table holds only the case's rows. The steps of a `steps.txt` delta case are registered after its token is taken.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{a:project}`, `{a:row 112}`… by what they are, `{user}`,
`{businessunit}`, `{organization}`, `{empty}` for the kit's own, every other id numbered `{idN}` in first-seen order
(including the batch response boundary). The base URL is `{base}`; an ISO date of 2024 or later `{date}`; an etag
`W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump; a row version `{rowversion}`; the date of a
webhook body or a queued context `{date}`; the identity tokens `ContextDumpPlugin` writes for each object (`@obj…`) `@1`,
`@2`… per case. A change tracking token (`{version}!{yyyy-MM-dd HH:mm:ss}`, as written or URL-escaped in a link) is
`{start token}` when it is the token of the case's request (its `$deltatoken`) and `{token}` otherwise; the fixed expired
token of `faults.txt` (`1!2026-01-01 00:00:00`) is kept. A paging cookie (`{to}!{phase}!{lastVersion}!{issued}`, as
written or inside a `$skiptoken`) is `{cookie:u}` or `{cookie:d}` by its phase. A multipart line break is written `\n`.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, `OData-Version`, `Preference-Applied` and the content type
when set, and the body as received). A stored link is the count of its rows by the pair; a stored row read back through
the organization service as the administrator is `CoreDump.ValueText` of the columns the case names, by name, or the fault.

**Where members are sorted, and why.** The members of an all-columns record follow the order of the table's columns in the
metadata cache, which a metadata reload changes. A delta read without `$select` in `steps.txt` is therefore written with
each record's members sorted by name and says so in its label (`(members by name)`). Answers with `$select` keep the order
received. `ContextDumpPlugin` writes the parameters and attributes of a context in name order itself; the webhook bodies and
queued contexts keep the order received, so they show the order of the request's parameters.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | Review Focus 2. Sections `$ref`, `delta`. |
| `steps.txt` | `Steps_are_todays` | Review Focus 1. Sections `pre-operation on Associate`, `post-operation on RetrieveEntityChanges`. |
| `faults.txt` | `Faults_are_todays` | Review Focus 3. Sections `http` (per caller), `batch`, `organization service`. |
| `pages.txt` | `Pages_are_todays` | Review Focus 4. Sections `a secured column`, `$select naming a hidden column`, `a row created and deleted between two tokens`, `rows whose new_name is null`, `formatted values`, `$count=true`. |

### What each case reads

`contexts.txt` (Review Focus 2): `ContextDumpPlugin` at stages 10, 20 and 40 (rank 1), a synchronous webhook step at 40
(rank 2) and an asynchronous `ContextDumpPlugin` step at 40 (rank 3) on Associate, Disassociate and RetrieveEntityChanges
(no table filter), and `ContextDumpPlugin` at 10, 20 and 40 on Update of `pb_pipe`. Per case: `dumps: N` and each dump (the
whole context: the input and output parameters, the shared variables, the images, the ids, `IsInTransaction`,
`OwningExtension`), in sequence order; `webhook bodies: N` and each `RemoteExecutionContext` JSON as received; `queued jobs:
N`, each job's message, operation type and state, and its stored context (`asyncoperation.data`, the XML indented); then the
stored link or lookup.

- **$ref**: on `new_project_new_tag`, `pb_pipe_pb_parentid_pb_pipeparent`, `systemuserroles_association` and
  `teammembership_association`: POST with an absolute `@odata.id`, DELETE by key (`{navigation}({id})/$ref`), POST again,
  DELETE with `$id=`. It separates the message, the parameters (`Target`, `Relationship`, `RelatedEntities`, in the order the
  webhook body and the queued context show), the stage, the transaction flag and the primary entity each form hands the
  pipeline, and the messages registered steps see on the 1:N.
- **delta**: a first sync (`Prefer: odata.track-changes`, a null `DataVersion`), a delta with an update and a deletion, both
  pages of a `Prefer: odata.maxpagesize=1` delta (the first page holds the update, the next link reads past the
  update/deletion boundary: its `PageInfo` carries the page number and the cookie), and `/$count?$deltatoken=` (its
  `Columns` the primary id). It separates the `InputParameters` of RetrieveEntityChanges (`EntityName`, `DataVersion`,
  `PageInfo`, `Columns`) and its `EntityChanges` at stage 40.

`steps.txt` (Review Focus 1):

- **pre-operation on Associate**: `BridgeProbePlugin` at 20 and `ContextDumpPlugin` at 40 (rank 2) on Associate; per case the
  step's configuration, the `$ref` POST, the dump at 40 and the stored links or lookups. `related|add` on the N:N (a second
  tag appended) and on the 1:N (a second pipe appended): both links or both lookups are stored. `relationship|replace` with
  the same schema name: the link is stored; with a schema name no relationship has: 400 (`Relationship 'new_f6b2nosuch' is
  not supported`), no dump at 40, no link. It separates whether the core runs on the step's objects.
- **post-operation on RetrieveEntityChanges**: `BridgeProbePlugin` at 40 with `changes|set=new_name=f6b2 set at 40`,
  `changes|dropfirst`, `changes|token=f6b2-token`, `changes|replace` and `changes|nullitem`, each through a delta GET with
  `$select`, a delta GET without `$select` and `/$count`; the delta has an update, a deletion and a creation. It separates
  where the step's page reaches the JSON (the rows, the deletions, the delta link's token, the count).

`faults.txt` (Review Focus 3):

- **http**: pairs of inputs that differ by one: a malformed body on an unknown and on a known entity set; an unknown
  navigation with a reference of the wrong and of the right table, and a known navigation with a reference of the wrong
  table; a related record missing and stored; associating a pair already linked; disassociating a pair not linked and a
  linked pair; an untracked and a tracked table with `$filter`; a first sync; an empty and a doubled `$deltatoken`; a page
  size out of range and in range with an invalid skip token; an expired token and one that does not parse, on a delta and
  on `/$count`. The same cases as the administrator, a member with the privileges, a member without the privileges, a member
  with no role and the non-member (`=== as … ===`), with the stored links where a case can write one.
- **batch**: a change set with a `$ref` POST, then a POST of `pb_project` with an invalid value: the batch answer and the
  stored link afterwards; a change set with a `$ref` POST on `new_account_new_ed1sensor`, followed by the stored lookup of
  the sensor; the lookup cleared (in SQL) and read back; then the same POST alone and the stored lookup.
- **organization service**: Associate, Disassociate and RetrieveEntityChanges through the organization service's SDK member
  under the migration lock (`=== under the migration lock ===`) and in a change set (`=== in a change set ===`, with an
  Associate on `new_account_new_ed1sensor`), each outcome on one line, then the stored link and lookup.

`pages.txt` (Review Focus 4), each a delta from a token taken before the case's changes:

- **a secured column**: a row with `new_secret` set, read with `$select=new_name,new_secret` as the administrator and as the
  reader, also with `Prefer: odata.include-annotations="*"`.
- **$select naming a hidden column**: see Step 1's findings; the party list column `to` of `email`, and a column
  `new_f6b2track` does not have, each with `Prefer: odata.track-changes`.
- **a row created and deleted between two tokens**: the delta holds the deletion only.
- **rows whose new_name is null**: two rows without `new_name` (one with `new_secret`), as both callers.
- **formatted values**: `Prefer: odata.include-annotations="*"` with `statecode` and `createdon`, on a delta and on a first
  sync.
- **$count=true**: on a delta, on a delta with `Prefer: odata.maxpagesize=1` and its next link, and on a first sync.

## Step 1's findings

- **The SDK edge's branch.** A scratch run (not committed) evaluated, for `Associate`, `Disassociate` and
  `RetrieveEntityChanges`, every name and predicate of the cases of `OrganizationService.ExecuteAsync(OrganizationRequest)`
  before its `default:` (the named messages, the bulk, time zone, access, audit, autonumber and metadata predicates): none
  takes them, so all three run the default branch (`RunAsync` of the caller's request after the lock and change-set lines).
- **The parameters a step sees.** On Associate: `Target`, `Relationship`, `RelatedEntities`, in that order in the webhook
  body and the queued context (`contexts.txt`). On RetrieveEntityChanges: `EntityName`, `DataVersion`, `PageInfo`,
  `Columns`, in that order; `DataVersion` is present with a null value on a first sync; `PageInfo` is a `PagingInfo` with
  `Count`, `PageNumber`, `PagingCookie`, `ReturnRecordCountLessThanMarv` and `ReturnTotalRecordCount`.
- **A page with no model twin.** `changes|nullitem` (an item with a null entity) is the one such page a step of
  `Xrmd.TestPlugins` can make: no other plug-in of the assembly writes `EntityChanges`. `changes|replace` puts a page whose
  `Changes` is null. Both are in `steps.txt` with the answer of each form.
- **A `$ref` on a relationship of an elastic table.** It can be built: `new_account_new_ed1sensor` (from `account` to the
  elastic `new_ed1sensor`) is a collection-valued navigation of `account`. `faults.txt` pins it in a change set and alone.
- **A `$select` naming a hidden column.** Not built on a tracked table: the hidden columns are `audit.changedata` and the
  party list columns of the activities, and on the test organization change tracking is on for none of those tables (it is
  on only for the tables the tests turn it on for); turning it on for a shared system table would change a shared row.
  `pages.txt` pins the nearest outcomes: `$select` with the party list column `to` on `email` with
  `Prefer: odata.track-changes`, and a `$select` of a column the tracked table does not have (a hidden column is refused as
  any unknown property).
- **The migration lock** is set on a `MigrationLock` instance held by the test's own organization service rather than on a
  database of its own: the same `IMigrationLock.Demand` runs, and the class needs no own-database organization.
- **Time of the class**: about 10.5 s of test time on SQL Server on a fresh database (`Pages_are_todays` 5.2 s, most of it
  making `new_f6b2track`; `Contexts_are_todays` 2.6 s; `Steps_are_todays` 1.8 s; `Faults_are_todays` 0.9 s) and about 3.2 s
  when the table exists; about 8 s on PostgreSQL (`Pages_are_todays` 4.8 s). No case uses an own database.

## Divergences

Per caller, the outcome on today's code:

- **Disassociating a pair not linked** (`$ref` DELETE): 204, nothing changes (the administrator and the member with the
  privileges).
- **Associating a pair already linked** (`$ref` POST): 412 `0x80040237` ("Cannot insert duplicate key.").
- **`$ref` on a 1:N**: the messages registered steps see are pinned in `contexts.txt`.
- **`$ref` on the relationship of an elastic table in a change set**: the change set answers 200 and the lookup of the
  elastic row is kept (`faults.txt`, section `batch`); see the row "Elastic table writes in a change set" of
  [Known issues](../../../docs/known-issues.md) for the entity-set writes.
- **A change page a step replaced or extended**: with `changes|replace` (a page whose `Changes` is null) a delta GET and
  `/$count` answer 500 `0x80040216` ("An unexpected error occurred."); with `changes|nullitem` (an item with a null entity) a
  delta GET answers the same 500 and `/$count` answers 200 counting the item (`steps.txt`).
- **A secured column the caller cannot read** in a delta answer is left out of the record, also with
  `Prefer: odata.include-annotations="*"` (`pages.txt`); see [Field security](../../../docs/manuals/administrator/field-security.md).
