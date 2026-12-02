# Elastic table golden dumps (S.2e4d1)

What `tests/Xrmd.Integration.Tests/ElasticEdgeProbeTests.cs` saw of the elastic tables: the keys, the write rules, the
partitions, the lookups to an elastic row, the queries, the time to live sweep, the per-stage commit, and what steps and
webhooks see. They were captured on the code before `ElasticRecordKey`, `ElasticWriteRules`, `ElasticRecords`,
`ElasticQueryRules`, `ElasticStages` and `ElasticTtl` move from the Dataverse SDK types onto the server's model (plan
S.2e4d1, Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and
an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory. The files
hold on both engines (SQL Server and PostgreSQL, checked on both).

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with three tables made
once if missing:

- `new_ed1sensor`: elastic and user-owned, with audit and change tracking on. Its columns are `new_value` (Integer),
  `new_payload` (String, JSON format, 4000), `new_notes` (Memo, 4000) and the lookup `new_accountid` to `account`
  (relationship `new_account_new_ed1sensor`).
- `new_ed1log`: elastic and organization-owned, with audit and change tracking on. Its column is `new_value`.
- `new_ed1reading`: standard. It has the lookup `new_sensorid` to `new_ed1sensor` (relationship
  `new_ed1sensor_new_ed1reading`), with its partition column `new_sensoridpid`.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000000d1{n:D3}`, one hundred per test: keys 1xx, writes 2xx, rows 3xx,
lookups 4xx, queries 5xx, ttl 6xx and steps 7xx.

Partitions are named `ed1-{test}-{n}`. Each test removes the rows of its hundred at its start and in a `finally`:

- readings, sensors and logs are removed in SQL. A log row the sweep probe named `poison` is renamed first, so the
  probe's trigger lets it go.
- accounts and contacts are removed through the service.
- users are removed in SQL, with their shares and the sensors they own.

**Every case starts from the same state.** The rows of its ids are removed, then the row it reads or writes is created in
its partition (or without one). No case sees what an earlier case left.

The host's own time to live sweep (`ElasticTtlService`, every 60 s in tests) is paused while the writes and the sweep run
(`StopAsync` on the hosted service), and is started again in the `finally`.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `keys.txt` | `Keys_are_todays` | Review Focus 1 and 2: Create, Update, Retrieve, Delete and Assign of `new_ed1sensor` by key, in three forms: `{pk}` and `partitionid`, `{pk}` alone, and `{pk}` as a Guid string. Two controls are an Assign by id, without and with the `partitionId` parameter. Then every refusal: a key on a standard table (record and lookup value), an unknown key attribute, two attributes differing only in case, the key id an `int` or an `EntityReference`, the three "ids differ" pairs, a partition that is an `int`, empty, whitespace, 101 characters, `a/b` or has a trailing space, `partitionId` given twice, null, not a string or on a standard table, and a Create whose key partition and `partitionid` value differ. Per path and case it holds the outcome line, what the `CoreOperations.MessageRequest` seam saw at the core (`seam: Name(key: Type …)` or `not reached`), the response's `Results`, the caller's `Target` after the call (id, `partitionid`, `KeyAttributes`) and the stored rows of the case's ids. |
| `writes.txt` | `Write_rules_are_todays` | The write rules (no Review Focus of their own). `ttlinseconds` set to 0, -1, 1 and `int.MaxValue`. `new_payload` (JSON) set to `{"a":1}`, `{"a":`, `[]` and the JSON string `"x"`. `new_notes` (a Memo) holding `{"a":`. `partitionid` as an `int` on Create. A deep insert. The time to live and JSON rules on Update. `partitionid` changed on Update. GrantAccess on a row. The controls on `account` (a name `{"a":`, a deep insert, GrantAccess) are not elastic and pass. Per case: the outcome, the stored row and, for GrantAccess, the share (`principalobjectaccess`). |
| `rows.txt` | `Rows_are_todays` | Review Focus 2 (partitions and the precedence key, parameter, value). Create with and without a partition. Retrieve, Update and Delete by key, by the `partitionId` parameter, in the wrong partition, with a trailing space, and by id. Update by the `partitionid` value. The three precedence cases (key, parameter, value). The same id created in another partition. Per case: the outcome, the session token (`0:{version}`) and the stored rows. |
| `lookups.txt` | `Lookups_are_todays` | Review Focus 1 and 3. Create and Update of `new_ed1reading` with `new_sensorid` set by id (a row with and without a partition), by key with `partitionid`, by key without `partitionid` (a row without and with a partition), by a key naming a missing row, and cleared. Then the sensor's own `new_accountid` set and cleared. Per case: the outcome, the lookup's `EntityReference` after the call, and the stored `new_sensorid` and `new_sensoridpid`. |
| `queries.txt` | `Queries_are_todays` | Review Focus 4. `partitionId` as a string, as an `int`, and on a standard root. An or filter inside the partition, and the same filter over the test's rows. A link from and to an elastic table. A sort on `ownerid`, on a lookup, and on a Customer lookup (a standard root). `distinct` on a user-owned table, with two sorts, sorted by an unselected column, and sorted by its selected column (both on the organization-owned `new_ed1log`). An aggregate with and without sort and group by. A `top`. Per case: the outcome and the rows (masked, in order). |
| `ttl.txt` | `Sweep_is_todays` | Review Focus 5. A control Delete through the service. `ElasticTtl.PurgeAsync` over expired rows of both elastic tables, beside rows with a time to live of 3600 and with none. A row renewed between the sweep's read and its delete. Rows whose delete fails (a trigger refuses rows named `poison`), with the warnings logged. The sweep inside a caller's transaction: rolled back, committed, and with a failing row. Per case: the count, each row present or gone, its `deleted_record` entries, its audit rows (action, operation, user) and the step dumps. |
| `steps.txt` | `Steps_are_todays` | Review Focus 1 and 3 (the Target and its lookup key order the steps see), then Review Focus 5 (the per-stage commit). The catalog rows and `IsEventOn` of six (message, table) pairs. Synchronous context dump steps at 20 and 40 on Create, Update, Delete and Retrieve of the sensor and on Create of the reading. A step at 20 (rank 2) that adds `new_value` 7 to the sensor's Create. A column order step at 40 (rank 2) on both Creates. A synchronous pre-operation webhook on the sensor's Create and Update. The calls run through the service and the pipeline. Per call: the dumps (`PrimaryEntityName`, `InputParameters` by name with CLR types and object tokens), the Target's column order, the deliveries (`MessageName`, `PrimaryEntityName`, `InputParameters` names) and the stored row. Then a step at 40 that throws on both Creates, and whether the row is there after: a first-level elastic Create (service and pipeline), the same Create at depth 2 in a caller's transaction that rolls back, and a standard table's Create. |

## Paths (Step 1 checked)

- **service**: `kit.Admin.ExecuteAsync` as the administrator.
- **pipeline**: `CoreScenarios.ViaPipelineAsync`, which calls `PipelineExecutor.ExecuteAsync` at depth 1 with no
  session.
- **boundary** (the plug-in path): `IPipelineCore.ExecuteCoreAsync` as the administrator, in a transaction of its own.
  The transaction is committed when the call succeeds and rolled back when it fails.
- **webapi**: `/api/data/v9.2/` on the shared host (`kit.CreateClient()` with a token of the administrator). Bodies are
  written with their properties in name order. Each line also gives the `x-ms-session-token` header (or `none`) and,
  on a successful POST, the `OData-EntityId` header. A Create through the Web API answers 204 with that header, so it
  appears on every successful Create and on no other request.

Some cases have no `webapi` line because the Web API cannot say them:

- a key value that is an `EntityReference`;
- the "ids differ: the id and the key" pair, since a URL has a key or an id, not both;
- `partitionId` null or not a string, since a query string carries text only;
- the Create with the pk as a Guid string, since a POST body carries the id as text either way;
- the Create whose key partition and `partitionid` value differ, since a POST body carries one `partitionid`;
- Assign, which the Web API writes as a PATCH of `ownerid`;
- `distinct`, which has no Web API form.

The `MessageRequest` seam's `AsyncLocal` does not flow through the test server (as found in S.2e4c1), so `keys.txt`
writes no seam line for the Web API.

**Step 1.**

- **What reaches the core** (`keys.txt`, `seam:` lines): `Xrmd.Model.Records.Record`, `RecordReference` and
  `ColumnSelection`. `KeyAttributes` values arrive as the caller gave them: `System.Guid`, `System.String`,
  `System.Int32`, or a model `RecordReference` for an `EntityReference`. The `partitionId` parameter arrives as
  `System.String` or `System.Int32`. **No SDK type reaches the core.**
- **Catalog** (`steps.txt`): every (message, table) pair probed has its `sdkmessage` and `sdkmessagefilter` rows, and
  `IsEventOn` is true.
- **Each case makes a real change**: each case starts from its own arranged row. The controls show a change: the Assign
  by id moves the owner to the assignee, the account's GrantAccess writes a share, the sweep's control Delete removes its
  row, and the set-value step's `new_value` 7 is stored.

## Normalisation

`CoreScenarioKit.Normalize` runs over the whole file:

- ids the test names are written by role (`{a:row service}`, `{a:assignee}`, `{a:expired sensor}`, …);
- the kit's known ids are written `{user}`, `{a:SYSTEM}` and so on;
- every other id is written `{id1}`, `{id2}`, … in first-seen order, and the empty Guid `{empty}`.

Session tokens are checked against `^0:[0-9]+$` and written `0:{version}`. Web API ETags are written `W/"{version}"` and
ISO dates `{date}`. No run id, timestamp or `versionnumber` reaches a file.

Stored rows are written `column=value`, without the engine's CLR type, in the order of their masked text. Web API
`value` arrays are sorted the same way, so the files read the same on both engines. The sweep's backdated rows
(`modifiedon` 2001-01-01) are swept at a fixed time (61 seconds after that date), so only the probe's rows are expired.
The `count:` lines of `ttl.txt` are the number `PurgeAsync` returns, which counts every elastic row in the organization
dated at or before 2001 with a time to live that has run out, not only the probe's. No other test backdates rows that
far, so today the count is the probe's own rows. In `steps.txt` the plug-in's
object tokens are numbered `@1`, `@2`, … in first-seen order.

## What today's code shows (recorded as it is)

The per-path differences below are pinned as they are and tracked in issue #406; the SDK deep insert on a standard table
in issue #404. Fixing either changes these files in that issue's own
pull request, never in S.2e4d1.

- **Assign by key fails on every path.** On the service and the pipeline it is a 404 `0x80040217` "new_ed1sensor With
  Id = {empty} Does Not Exist", and the seam is not reached. At the boundary it is a 400 `0x80040203` "Update of
  'new_ed1sensor' requires the record id". Assign by id works, with or without the `partitionId` parameter. This is the
  only path difference in `keys.txt` apart from the next point.
- **A key on a standard table as a lookup value** is a 400 ("Key attributes (accountnumber) are not supported … only for
  elastic tables") on the service and the boundary, and a 404 "account With Id = {empty}" on the pipeline. As a record, it
  is the same 400 on all three paths.
- **Where a refusal is made:** the three "ids differ" cases and the lookup key on a standard table are refused before
  the core on the service and the pipeline (`seam: not reached`), and at the core on the boundary. The Create whose key
  partition and `partitionid` value differ is refused before the core on the service only. Assign by key reaches the
  core only at the boundary. The service also drops the `partitionId` parameter from a standard table's Retrieve (the call succeeds),
  while the pipeline and the boundary pass it on.
- **The caller's objects:** an Update by key fills the caller's `Entity.Id`. A Retrieve or Delete by key leaves the
  `EntityReference.Id` empty. A lookup given by key has its `Id` filled in place on the service and the boundary; on the
  pipeline a key that names a missing row leaves it empty.
- **Partition rules:** an empty partition, whitespace or a trailing space is a 404, not a 400. `a/b` is a 400 naming
  `/` on the SDK; on the Web API the segment arrives as `a%2Fb` and the refusal names `%`. The SDK's `partitionId`
  given twice in different cases looks in the second value's partition (404); the Web API refuses the query string.
  A `partitionId` on a standard table's Retrieve is accepted on the SDK and is a 400 on the Web API; on a query it is a
  400 everywhere.
- **Web API:** a quoted pk in a key, a key on a standard table and a bind by alternate key are each a 400. `?partitionId`
  is ignored on a PATCH (an Update by the parameter is a 404; "the parameter wins over the value" updates the row the
  body's value names), and is honoured on GET and DELETE. `partitionId=5` is the string `"5"` and finds no rows.
- **Write rules:** `ttlinseconds` must be from 1 to `int.MaxValue`. On Create, and on Update through the service and the
  Web API, the message is "value 0 is out of range [1, 2147483647]". On Update through the pipeline and the boundary it
  is "must be from 1 to 2147483647 seconds, got 0". JSON columns refuse text that is not well-formed JSON (with the
  parser's message) and accept arrays and JSON strings; a Memo is not checked. Changing `partitionid` on Update, a
  deep insert and GrantAccess on a sensor are 400s.
- **SDK deep insert on `account`** (the control) succeeds and **creates no contact**: the organization service ignores
  `RelatedEntities` on a standard table's Create. The Web API refuses the same deep insert with a 400.
- **Sweep:** expired rows of both tables are deleted as `SYSTEM`, with a `deleted_record` entry and an audit Delete. A
  row renewed between the read and the delete stays. A row whose delete fails stays, is logged as a warning ("tried
  again at the next sweep"), and does not stop the others. Inside a caller's transaction the sweep follows that
  transaction (rolled back: nothing goes; committed: the rows go), and a failing row makes it throw. The sweep runs no
  step.
- **Steps:** the post-operation step sees the same Target instance as the pre-operation step (same tokens), with the
  set-value step's `new_value` 7 added. The column order at 40 is `new_name,partitionid,new_value`. A Delete or
  Retrieve by key keeps `Id` empty in the dumps on both paths. Through the service, an Update by key and a lookup given
  by key already have their `Id` filled at 20. Through the pipeline, both have it empty at 20 and filled at 40. The webhook gets `InputParameters` `[Target]`, or
  `[Target, partitionId]` for an Update by the parameter.
- **Per-stage commit:** a first-level elastic Create whose post-operation step throws keeps its row (service and
  pipeline). The same Create at depth 2 in a caller's transaction is rolled back with it. A standard table's Create
  keeps nothing.
