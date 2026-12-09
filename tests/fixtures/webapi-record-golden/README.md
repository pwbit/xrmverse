# Web API record golden dumps (S.2f6b1)

What `tests/Xrmd.Integration.Tests/WebApiRecordProbeTests.cs` saw of the Web API's record routes and of the record JSON:
what a step and a webhook see of each message the routes send, what a step that changes the record on its way in or out
does to the answer, which check answers first, the values the JSON writer and reader meet, the query answers that carry
links, aggregates, secured columns, pages and counts, and the rows the routes make outside the pipeline's public door.
They were captured on the code before the routes go through the organization service's model door (plan S.2f6b1, Task 1;
items 1 to 5 of the plan's Review Focus). Later tasks keep these files byte-identical. The same write-if-missing rule
applies as in the other golden directories: a missing file is written once and the test fails, and an existing file is
never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). The tests use:

- the probe table `new_f6bplain` (user-owned, primary column `new_name`, entity set `new_f6bplains`), made once if missing
  (`WebApiRecordProbeTests.EnsurePlainTableAsync`) and kept: the text column `new_text`, the whole number `new_count`, the
  lookup `new_accountid` to `account` (relationship `new_account_new_f6bplain`), duplicate detection on for the table and
  the duplicate rule `f6b plain name` (id 990) on `new_name` with its condition (id 991). It holds no row but the test's own;
- `new_f6akinds` of [`webapi-meta-golden`](../webapi-meta-golden/README.md#arrangement)
  (`WebApiMetadataProbeTests.EnsureKindsTableAsync`), for `values.txt` and the rows of every column kind of `internal.txt`;
- the elastic table `new_ed2cosmos` and its lookup target `new_ed1sensor` of
  [`elastic-message-golden`](../elastic-message-golden/README.md#arrangement) (`ElasticEdgeProbeTests.EnsureTablesAsync`,
  then `ElasticMessageProbeTests.EnsureCosmosTableAsync`), rows in the partition `f6b-p`;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- `Xrmd.TestPlugins.SetAttributePlugin` and `OutputEditorPlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the flow connector, `FlowSubscriptions.SubscribeAsync` and `EndAsync` as `FlowSubscriptionHookTests` drives them, with
  `ConnectorOptions.CallbackHosts` set to `127.0.0.1` and `AllowPrivateCallbacks` on, both restored in a `finally`;
- callers with chosen privileges made with `kit.UserAsync(…)`, and the non-member of `OrgElasticEdgeProbeTests`: the Entra
  object id 999, which no `systemuser` holds;
- a secured column made in memory for one case (`InMemoryMetadata.ChangeColumn(…, c => c.IsSecured = true)` and
  `kit.Cache.Invalidate()`), turned back in a `finally`: `account.telephone1` in `queries.txt`, `new_f6akinds.new_memo` in
  `internal.txt`. No column is secured in the database.

Fixed ids are `d0d0d0d0-0000-4000-8000-000000f6b{n:D3}` (the `f6b` range, used by no earlier probe): contexts 1xx, steps
2xx, faults 3xx, values 4xx, internal rows 6xx, queries 7xx, the duplicate rule and its condition 990 and 991, the
non-member's object id 999; 5xx is kept for the tests of Tasks 2 to 4.

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its own
and each row by id: the test's `new_f6bplain`, `new_ed2cosmos`, `new_f6akinds` and `account` rows (every row a case can
make has a fixed id of the test, including the bodies a later change could let through: the duplicates, the batch rows, the
service cases' rows); the steps the test registered (by the ids their registration returned) and the plug-in types it
registered, then the step registry is invalidated; the webhook endpoint (id 190), its steps and its secret; the
`pb_pipe2log` rows and the `asyncoperation` rows that were not there before the case (the ids read before the case,
deleted one by one); the users `kit.UserAsync` made, their role assignments, roles and role privileges; the flow
subscriptions the test made (ended through `FlowSubscriptions.EndAsync`); the `solution` (621) and `publisher` (620) rows.
The class never calls `PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync` itself.

What the shared kit does, as for every test that uses it: `CoreScenarioKit`'s start and dispose run
`PluginTestHelper.ClearAsync`, and the `Xrmd.TestPlugins` assembly it ensures is left to the kit. `Faults_are_todays` uses
`kit.DuplicatesAsync()` for the duplicate cases: the kit's `DuplicateDetectionTestKit` turns the organization switch on
and drops the ready jobs when it starts, and its dispose turns both organization switches off (which unpublishes every
rule) and drops the rule publish jobs. The test turns the Create/Update switch on for the duplicate cases, publishes rule
990 when it is not published, and turns the Create/Update switch off again in a `finally`. Running the class twice in a
row in one database gives the same files and leaves none of the class's rows.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{a:posted row}`, `{a:account}`, `{a:subscriber}`… by what they are,
`{user}`, `{businessunit}`, `{organization}`, `{empty}` for the kit's own, every other id numbered `{idN}` in first-seen order
(including the batch response boundary). The base URL is `{base}` (also inside `@odata.context`, `OData-EntityId`,
`Location` and next links); an ISO date of 2024 or later `{date}` (fixed dates of the arrangement, all in 2001, are kept);
an etag `W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump; a row version `{rowversion}` (in a
dump, a webhook body and a queued context); an elastic session token `0:{version}`; the date of a webhook body or a queued
context `{date}`. The identity tokens `ContextDumpPlugin` writes for each object (`@obj…`) are numbered `@1`, `@2`… per
case in first-seen order. A multipart line break is written `\n`.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the `OData-EntityId`, `Location`, `Preference-Applied` and
`x-ms-session-token` headers when set, and the body as received). A stored row read back through the organization service
as the administrator is `CoreDump.ValueText` of the columns the case names, by name (`stored <table>: …`), or the fault
(`XrmdFaultException|0x…|status|message`).

**Where members are sorted, and why.** The members of an all-columns record follow the order of the table's columns in
the metadata cache, which a metadata reload (by an earlier test in the run) changes from definition order to name order.
Every answer that is an all-columns record is therefore written with its members sorted by name, and says so in its label
(`(members by name)`): in `contexts.txt` the all-columns GET and the POST with `Prefer: return=representation` (and in
those two cases the `{"key", "value"}` arrays of the webhook bodies, sorted by key: `(key-value pairs by key)`); in
`steps.txt` every `Prefer: return=representation` answer; in `internal.txt` the record of each notification body
(`data (the row's members by name)`) and each snapshot. Answers with `$select`, FetchXML attributes or `$apply` keep the
order received. `ContextDumpPlugin` writes the attributes of a context in name order itself, and a stored row read back is
written by name. Every other order (dumps by sequence number, webhook bodies in the order received, members as received)
is the product's.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | Review Focus 2. Sections `new_f6bplain`, `new_ed2cosmos`. |
| `steps.txt` | `Steps_are_todays` | Review Focus 1. Sections `pre-operation`, `post-operation`. |
| `faults.txt` | `Faults_are_todays` | Review Focus 3. Sections `http`, `batch`, `organization service`. |
| `values.txt` | `Values_are_todays` | Review Focus 4. Sections `ToJsonValue`, `ToJson`, `ToRecordJson`, `EntityCollectionJson`, `FromJson`. |
| `queries.txt` | `Queries_are_todays` | Review Focus 4. Sections `fetchXml`, `$apply`, `$expand with a secured column`, `paging`, `count`. |
| `internal.txt` | `Internal_rows_are_todays` | Review Focus 5. Sections `subscription`, `notification`, `snapshot`, `end of the subscriptions`, `solution`. |

### What each case reads

`contexts.txt` (Review Focus 2): `ContextDumpPlugin` at stages 10, 20 and 40 (rank 1) and a synchronous webhook step at 40
(rank 2) on Create, Update, Retrieve, RetrieveMultiple and Delete of `new_f6bplain` and of `new_ed2cosmos`, and an
asynchronous `ContextDumpPlugin` step at 40 (rank 3) on Create of `new_f6bplain`. Per case: `dumps: N` and each dump
(`--- dump Message|stage|mode|depth`, the whole context: the input and output parameters, the shared variables, the
images, the ids, `IsInTransaction`, `OwningExtension`), in sequence order; `webhook bodies: N` and each
`RemoteExecutionContext` JSON as received; `queued jobs: N`, each job's message, operation type and state, and its stored
context (`asyncoperation.data`, the XML indented); then the stored row.

- **new_f6bplain**: POST with `MSCRM.SolutionUniqueName` and `MSCRM.SuppressDuplicateDetection: true` (both parameters in
  the context's `InputParameters`); POST with `Prefer: return=representation` (the Create, then the Retrieve the
  representation reads, each with its dumps and webhook body); PATCH as upsert creating, then updating; PATCH with
  `If-Match: *`; PATCH with `If-None-Match: *` (each: which message the steps see, Create or Update, and its Target); GET by
  id with all columns and with `$select` (the `ColumnSet` of the Retrieve and its `BusinessEntity`); GET of the collection
  and with `fetchXml` (the `Query` of the RetrieveMultiple, a `QueryExpression` or a `FetchExpression`, and its
  `BusinessEntityCollection`); DELETE (the Target, then the row absent). It separates the message, parameters, stage,
  transaction flag and Target each route hands the pipeline.
- **new_ed2cosmos**: POST; PATCH, GET and DELETE by `(new_ed2cosmosid=…,partitionid='f6b-p')`. It separates how the key and
  partition reach the context of an elastic write and read (`x-ms-session-token` in the answer).

`steps.txt` (Review Focus 1):

- **pre-operation**: `SetAttributePlugin` at 20 on Create (`new_text=f6b set at 20 on Create`) and on Update (`… on
  Update`); the line `registration at 20 on Upsert of new_f6bplain:` writes the outcome of registering the same step on
  Upsert (refused: no Upsert filter exists for a standard table, see [Plug-ins](../../../docs/manuals/developer/plugins.md)). Then, with
  `Prefer: return=representation`, POST, PATCH as upsert creating and updating, PATCH with `If-Match: *` and with
  `If-None-Match: *`, each followed by the stored row. It separates the Target the core writes (the representation and the
  stored row both hold the value the step set, and which of the Create or Update step ran).
- **post-operation**: `OutputEditorPlugin` at 40 on Retrieve and RetrieveMultiple setting `new_text=f6b set at 40`, a column
  the rows do not hold; then GET by id with `$select`, with `$select` and `$expand=new_accountid($select=name)`, GET of the
  collection with the same two, and a `fetchXml` with an outer `link-entity` to `account`. It separates where a column a step
  adds lands in the JSON (after the selected columns, also after the link column `acc.name`). Last, `replace:marker` on
  Retrieve and a GET by id: the record the step put in place of the answer's is written as it is (`{"marker":"marker"}` with
  the `@odata.context` of the `$select`).

`faults.txt` (Review Focus 3):

- **http**: pairs of cases that differ by one input: a malformed body on an unknown and on a known entity set; an invalid
  and a valid value with `If-Match: *` and `If-None-Match: *` both set; a create-only PATCH (`If-None-Match: *`) on
  `new_ed2cosmos` with a valid and an invalid value; `partitionId` on `new_f6bplain` on a GET of a stored and of a missing
  row and on a DELETE of a missing row; with the Create/Update duplicate check on and rule 990 published, a POST of a
  duplicate `new_name` with `MSCRM.SuppressDuplicateDetection: false`, `true` and no header, and a PATCH as upsert with
  `false`, then the stored rows; a missing row on GET, on PATCH with `If-Match: *` and on DELETE; `UnMaskedData=true` on a GET
  of a stored row, of a missing row, of the collection and of an unknown entity set; a body key that differs from the URL and
  one that is the URL's, then the stored row. Each answer is the one of the check that answers first for that input.
- **batch**: one change set with a valid POST to `new_f6bplain`, then a POST to `new_ed2cosmos`; the batch answer, a GET of
  the first row afterwards (404: nothing of the change set was kept) and the count of stored elastic rows of the batch.
- **organization service**: the same inputs through the organization service's SDK members (`ExecuteAsync` with Create,
  Retrieve, Update and Delete requests, `UpsertAsync`, `RetrieveMultipleAsync` with a query model), first as the
  administrator (`=== member ===`), then as the non-member (`=== non-member ===`), each outcome on one line (`OK` and the
  answer in short, or the fault), then the count of the case rows stored, the row a Delete case targets and the stored row's
  `new_count`. The rows a case can make have the fixed ids 389 to 397, and row 396 is made by the administrator before each
  caller's cases for the Delete case. The cases: Create of an unknown table, with an invalid value, a valid one, one with the
  `SuppressDuplicateDetection` and `SolutionUniqueName` parameters and one with a `partitionId` parameter; Retrieve of a missing row, with `UnMaskedData`, with `partitionId` on a standard table, of
  an unknown table; Update of a missing row, with an invalid value and of the stored row; a create-only Upsert on the elastic table and of a
  stored row, and an Upsert that creates; Delete of a missing row, of row 396, of an unknown table and of a missing elastic row
  by key;
  a query of an unknown table and a query of the stored row.

`values.txt` (Review Focus 4), no row read or written; each JSON as `ToJsonString()`:

- **ToJsonValue** (internal, by reflection): every arm of the writer's value switch: null, `Money` with trailing zeros,
  `decimal` with trailing zeros and negative zero, `OptionSetValueCollection` with two values and empty, `OptionSetValue`,
  `DateTime` UTC, unspecified and local, `Guid`, `byte[]`, a string with quotes, `bool`, `int`, `long` (beyond 2^53),
  `double`; and the last arm (`value.ToString()`) with values no other arm takes: `float`, `short`, `DateTimeOffset`,
  `EntityReference`, `AliasedValue`, `BooleanManagedProperty`, `EntityCollection`. The last arm's text depends on the
  current culture: the test writes it in the invariant culture. The local `DateTime` cases (here and in `ToJson`) are built
  from a UTC instant, so the file is the same in every time zone; on a host whose zone is UTC (as CI) a local value equals
  its UTC value, so these cases separate a writer that converts a local value from one that only relabels it only on a host
  in another zone. `Values_are_todays` was run once with `TZ=Europe/Paris` and gave the same file.
- **ToJson**: a `new_f6akinds` record with every kind, all columns and with `$select` and formatted values; a local
  `DateTime` with a `RowVersion`; values no other arm takes in `new_f6bplain` columns and in an unknown column; aliased
  values (an id, a lookup, a string, a null value of a secured column, money, a plain aggregate) without and with
  unreadable columns (`account.telephone1` and `new_f6bplain.new_text`); an `EntityCollection` attribute; references with
  key attributes on `new_ed2cosmos` (the elastic lookup by key and partition, a lookup by an alternate key).
- **ToRecordJson** (internal, by reflection): the record of every kind with formatted values; the aliased values with
  unreadable columns.
- **EntityCollectionJson**: two records with a count, the count annotations and a next link; one record without a count and
  with unreadable columns; an empty collection.
- **FromJson**: a body of each kind of `new_f6akinds` (decimal and money with trailing zeros, a date-only value, a
  user-local value with an offset, a multi-select with a space, binds by `/set(id)`, `set(id)` and a full URL, `@odata.type`,
  an annotation); nulls; dates without a zone and with fractions; a `new_f6bplain` body and the same as a PATCH; the elastic
  bind of `new_sensorid` by key and partition, by key alone and by id; a wrong type on `new_count` and on `new_money`. The
  returned `Entity` by `CoreDump.ValueText`, or the fault.

`queries.txt` (Review Focus 4), four `new_f6bplain` rows (`f6b q1` to `f6b q4`, `new_count` 10 to 40, `new_text` `even` or
`odd`), three on account 1 and one on account 2:

- **fetchXml**: a `link-entity` to `account` with `name` and `telephone1`, and an aggregate grouped by `new_accountid` with
  `sum`, `avg`, `count` and `max`, both with `Prefer: odata.include-annotations="*"` (the formatted values of the link
  columns and of each aggregate, the lookup annotations, the count annotations).
- **$apply**: `groupby((new_text),aggregate(new_count with sum as total))` with `$orderby=new_text` (without an order the
  groups come in the order the engine's plan gives).
- **$expand with a secured column**: `$expand=new_accountid($select=name,telephone1)` of the collection and by id, as the
  administrator and as a caller with global read on `new_f6bplain` and `account` and no field permission on `telephone1`.
- **paging**: `Prefer: odata.maxpagesize=1` and the next link it gives (the paging cookie in the `$skiptoken`).
- **count**: `$count=true` with the two count annotations requested, without annotations, and the annotations
  (`Microsoft.Dynamics.CRM.*`) without `$count`.

`internal.txt` (Review Focus 5):

- **subscription**: `ContextDumpPlugin` at 10, 20 and 40 on Create of `xrmverse_flowsubscription`; a subscription on
  `new_f6akinds` (`create,update`) by a user with global read on it (`subscriber`) and one by a user with user-level read
  (`user-level reader`), each with its dumps and its stored row (name, table, changes, filtering columns, callback host,
  owner, creator, state).
- **notification**: the queued notification jobs (operation type 99014) of each subscription after a create of a
  `new_f6akinds` row with every kind, an update of that row, and a create of a row whose `new_memo` is secured for the case;
  per job its owner, name, regarding, table and state, and its data (subscription id, attempt, change, table, id, and the
  row snapshot). The rows are made by the administrator, so the user-level reader's subscription queues none.
- **snapshot**: `EntitySetController.SnapshotAsync` (internal, by reflection) called directly: the subscriber and a stored
  row, the subscriber and a missing row, the user-level reader and a row of another owner, the administrator and the stored
  row.
- **end of the subscriptions**: `ContextDumpPlugin` at 10, 20 and 40 on Delete of `xrmverse_flowsubscription`; each
  subscription ended through `FlowSubscriptions.EndAsync`, with its dumps and the row afterwards.
- **solution**: a `publisher` and an unmanaged `solution` made through the organization service, then
  `DELETE solutions(id)` through the Web API, and the count of stored `solution` rows.

## Step 1's findings

- **Each case reaches its route and member.** A scratch run (not committed) checked that each case of Review Focus 1 to 5
  reaches the route and the organization service member it is meant for: the dumps of `contexts.txt` name the message and
  the stage of every route; the steps of `steps.txt` fire on the messages they are registered on; each pair of
  `faults.txt` answers with two different checks or the same one as written.
- **Values of the writer's `_` arm through a product caller.** None found. The audit routes (the change data of string,
  bool, int, long, reference, choice, multi-select, money, decimal, double, date and id columns), the custom API output
  `Entity` (through `Xrmd.TestPlugins.CustomApiEchoPlugin`), FetchXML aggregates and the X.12b snapshot were read on
  SQL Server and PostgreSQL. FetchXML aggregates answer the same CLR types on both engines: `count` and `countcolumn` int;
  `sum` of a whole number int, of a big int long, of a decimal decimal, of a float double, of money `Money`; `avg` decimal
  (of a whole number too); `max` and `min` of a date `DateTime`; `dategrouping` year, quarter, month and week int, day
  `DateTime`; `groupby` of a two-option bool, of a choice `OptionSetValue`, of a multi-select `OptionSetValueCollection`, of a
  lookup `EntityReference`. Each is written by an arm of its own, or (a lookup and an aliased lookup) by the record writer
  before the value switch, as the aggregate case of `queries.txt` shows. `values.txt` therefore pins the `_` arm with direct values
  (`float`, `short`, `DateTimeOffset`, `EntityReference`, `AliasedValue`, `BooleanManagedProperty`, `EntityCollection`) and
  records no product caller.
- **Managed solution delete through the Web API.** Not built. A managed solution exists on the shared organization only
  after a managed import, and the only cleanup of an import is `SolutionImportTests.ClearImportAsync`, which this class must
  not call on the shared organization; an own-database case would add an organization to the perf budget for a branch
  another test already proves. `SolutionDeleteTests` stays the proof of the uninstall branch; `internal.txt` pins the
  DELETE of an unmanaged `solution` row.
- **Notification delivery.** The notification job is read where it is queued (`asyncoperation.data`) and the snapshot is
  called directly: delivering it to the `Receiver` would run the asynchronous worker, which takes every ready job of the
  shared organization, not only the test's.
- **Upsert step.** The pre-operation step on Upsert of `new_f6bplain` cannot be registered (no Upsert filter on a standard
  table); `steps.txt` pins the refusal, and the upsert cases show the Create and Update steps instead.
- **Time of the class**: about 9 s of test time on SQL Server (`Faults_are_todays` 5.5 s, most of it the publish of rule
  990; `Contexts_are_todays` 1.6 s; `Internal_rows_are_todays` 1.1 s; the others under 0.5 s each) and about 7.5 s on
  PostgreSQL (`Faults_are_todays` 4.6 s). No case uses an own database.

## Divergences

Per caller, the outcome on today's code:

- **Upsert steps on a standard table**: a step registration on `Upsert` that names a standard table is refused (404 on the
  message filter); see [Plug-ins](../../../docs/manuals/developer/plugins.md).
- **`UnMaskedData`**: `UnMaskedData=true` answers 400 on the Web API (a stored, a missing row and the collection) and on the
  organization service's Retrieve; see [Field security](../../../docs/manuals/administrator/field-security.md).
- **Create-only PATCH on an elastic table**: `If-None-Match: *` answers 400 when the body's values are valid; see
  [Elastic tables](../../../docs/manuals/developer/elastic-tables.md).
- **An elastic write in a change set**: the change set answers 400 and none of its writes is kept.
- **`If-Match` with `If-None-Match`**: the two headers on one PATCH answer 400.
- **FetchXML records** carry no `@odata.etag`; records of `$select` queries do.
- **`partitionId` on a standard table**: the Web API answers 400 (`The partitionId parameter applies to elastic tables
  only; …`) for a GET or DELETE of a stored or missing row; the organization service's Retrieve and Create with a
  `partitionId` parameter on a standard table succeed and the parameter has no effect (`faults.txt`).
- **PATCH as upsert that creates**: the answer (204, or 201 with `Prefer: return=representation`) carries no
  `OData-EntityId` and no `Location` header, while a POST that creates carries both (`contexts.txt`, `steps.txt`).
