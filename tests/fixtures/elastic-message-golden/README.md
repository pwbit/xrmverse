# Elastic message golden dumps (S.2e4d2)

What `tests/Xrmd.Integration.Tests/ElasticMessageProbeTests.cs` saw of the three elastic messages the core still answers
on the Dataverse SDK types: the elastic `Upsert`, `ExecuteCosmosSqlQuery`, and the fan-out of `CreateMultiple`,
`UpdateMultiple`, `UpsertMultiple` and `DeleteMultiple` on an elastic table. They were captured on the code before
`ElasticUpsert`, `ElasticCosmosQuery` and `ElasticBulkMessages` move onto the server's model (plan S.2e4d2, Task 1; items
1 to 5 of the plan's Review Focus). Later tasks keep these files byte-identical. The same write-if-missing rule applies as
in the other golden directories: a missing file is written once and the test fails, and an existing file is never
rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with the S.2e4d1 tables
(`ElasticEdgeProbeTests.EnsureTablesAsync`: `new_ed1sensor`, `new_ed1log`, `new_ed1reading`, see
[`elastic-edge-golden`](../elastic-edge-golden/README.md#arrangement)) and one more table, made once if missing and never
deleted:

- `new_ed2cosmos`: elastic and user-owned, primary name `pb_name`. One column per type an elastic table takes:
  `new_text` (String), `new_memo` (Memo), `new_whole` (Integer), `new_big` (BigInt), `new_decimal` (Decimal),
  `new_float` (Double), `new_flag` (Boolean), `new_local` (DateTime, user local), `new_dateonly` (DateTime, date only),
  `new_tzi` (DateTime, time zone independent), `new_choice` (Choice), `new_payload` (String, JSON format), `new_secret`
  (String, JSON format, secured: no field security profile grants it), the file column `new_doc`, the lookup
  `new_accountid` to `account` (relationship `new_account_new_ed2cosmos`) and the lookup `new_sensorid` to the elastic
  `new_ed1sensor` (relationship `new_ed1sensor_new_ed2cosmos`), so a lookup value given by key resolves. Elastic tables
  refuse Currency, Choices, Customer, Image and duration columns, and calculated, rollup and formula columns, so the
  table has none.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000000d2{n:D3}`, one hundred per test: upsert 1xx, cosmos 2xx, bulk 3xx,
parameters 4xx and steps 5xx. Partitions are named `ed2-{test}-{n}`. Each test removes the rows of its hundred at its
start and in a `finally` (`ElasticEdgeProbeTests.ForgetRowsAsync`, plus the `new_ed2cosmos` rows by id), and the rows a
case created without a fixed id by their name prefix (`ed2-u-`, `ed2-b-`, `ed2-p`, `ed2-s`). The users a test makes are
removed in SQL with the rows they own. The steps and the webhook endpoint of `steps.txt` are removed in SQL.

**Every case starts from the same state.** The rows of its ids are removed, then the row it replaces, updates or deletes
is created in its partition (or without one). No case sees what an earlier case left. The `new_ed2cosmos` rows of
`cosmos.txt` are only read, so they are arranged once per path.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `upsert.txt` | `Upserts_are_todays` | Review Focus 1 and 4. The elastic Upsert of `new_ed1sensor` through the four paths. Per case: the outcome line, `Results` (`RecordCreated`, `Target` by role, the session token), the caller's `Entity` after the call (`Id` by role, `partitionid`, `KeyAttributes` by name, the attribute keys in order, a lookup value's `Id`), and the stored rows (or "no row"). Then `UpsertAsync` with and without create-only, with and without a row, and server values through the pipeline and the boundary. |
| `cosmos.txt` | `Cosmos_queries_are_todays` | Review Focus 2. First the CLR type of each `new_ed2cosmos` column in a model row (`CoreOperations.RetrieveRecordsAsync`) against the SDK row (`RetrieveMultipleAsync`). Then `ExecuteCosmosSqlQuery` on six fixed rows through the four paths: `HasMore`, the `Result` JSON as it is, and whether `PagingCookie` is present. Then three pages through the cookie, and server values at the boundary and in the pipeline. |
| `bulk.txt` | `Bulk_fan_out_is_todays` | Review Focus 1 and 3. The four bulk messages on `new_ed1sensor` (and `new_ed2cosmos` for a choice) through the four paths, plus an elastic CreateMultiple in a Web API change set. Per case: the response (type, `ResponseName`, `Ids` by role; for UpsertMultiple each `Results` entry's type, `RecordCreated`, `Target`, token and keys, and whether the entries are distinct instances), the fault with its `Plugin.BulkApiErrorDetails`, the caller's `Targets` after the call (each `Id`, `partitionid`, keys; whether a shared lookup or choice is still one instance), and the stored rows. |
| `parameters.txt` | `Elastic_message_parameters_reach_the_core_as_today` | Review Focus 2 and 5. Through the service, the pipeline and the boundary: what the `CoreOperations.MessageRequest` seam saw at the core (`seam:` then each parameter with its CLR type, a record's values with theirs; `not reached` when the core never saw the request), the outcome line, and `CoreDump.RequestText` of the caller's request after the call. The cases are an Upsert of `new_ed2cosmos` with a value of every column type (by id and by key), the key forms of the sensor's Upsert, the lookup by key, a lower-case `upsert`, UpsertMultiple and CreateMultiple with optional parameters, and every `ExecuteCosmosSqlQuery` parameter case of `cosmos.txt`. |
| `steps.txt` | `Elastic_message_steps_are_todays` | Review Focus 1 and 5. The catalog rows (`sdkmessage`, `sdkmessagefilter`, `IsEventOn`) of six (message, table) pairs; the step registrations and the ones refused. Then, through the service and the pipeline: the context dump step at 20 and 40 on Upsert (create by id, replace by key, create by key) and on ExecuteCosmosSqlQuery, an Upsert issued by a step through its own service (depth 2), and an elastic CreateMultiple and UpsertMultiple whose two rows share one choice value that a step at 20 changes in place on the first row. Per call: the dumps (`PrimaryEntityName`, `InputParameters` and `OutputParameters` by name with CLR types and object tokens), the Target's column order at 40, the webhook deliveries (`MessageName`, `PrimaryEntityName`, `InputParameters` names), the caller's objects and the stored rows. |

The tests wrote the names of the SDK handler requests each case reached (`CoreHandOff.HandlerRequest`) to
`elastic-message-handlers/{test}.txt` in the test's output directory, never in these files; that seam was removed in S.2f5a.

### What each case changes

`upsert.txt`, per path:

- create by key (pk and `partitionid`, pk alone, pk as a Guid string), by id with the `partitionId` parameter, with the
  `partitionid` value, without a partition, without an id: a new row, its partition, `RecordCreated` true;
- replace by the same five forms and by id of a row without a partition: the arranged row (time to live, payload,
  notes, lookup, another owner) replaced, `RecordCreated` false, the cleared columns;
- a lookup value by id (stored) and by key (refused);
- validation after the id was filled (`ttlinseconds` 0, malformed JSON): the refusal, and the caller's `Entity` changed
  anyway;
- the id stored in another partition (412), a `partitionid` value differing from the key or the parameter (400);
- a lower-case `upsert` (the default route), a standard table (no session token), a missing Target and an
  `EntityReference` Target (400);
- `UpsertAsync` create-only refused on an elastic table, with and without a row; server values refused;
- on `new_ed2cosmos` (service, pipeline, boundary): a replace by key of a row that has a file and a text, with a lookup
  to the sensor given by key (the file kept, the text cleared, the lookup resolved and its id written into the caller's
  `EntityReference`), and the same Upsert creating the row (no file).

Each Upsert line also says whether the caller's Target and each of its reference, choice and money values are still the
instances the caller sent (`same instance=`).

`cosmos.txt`, per path: each projection, path and filter its rows; each accepted `QueryParameters` type the row it
selects; each refused type, kind and parameter its text; the 32,768-character `QueryText` accepted and the 32,769 one
refused; each `EntityLogicalName`, `PageSize`, `PagingCookie` and `PartitionId` case its result or refusal; the probe
user (read on the table, no field security on `new_secret`) the secured column left out of a projection and a filter on it
refused; `UnMaskedData` true refused and false accepted; the lower-case message name accepted; the three pages each their
own rows.

The refused `QueryParameters` values `EntityReference[]`, `Entity[]`, `OptionSetValue[]`, `Money[]`, `ColumnSet`,
`QueryExpression`, `Relationship` and `EntityFilters` (only in `cosmos.txt`, not in `parameters.txt`) were added in Task 2's
fix round 1, captured on the code before Task 2 like every other line. Since Task 2 an early-bound `Entity` subclass in
`QueryParameters` is refused with the type `Microsoft.Xrm.Sdk.Entity` instead of its own class name (code, status and wording
unchanged; pinned by `An_early_bound_entity_is_refused_as_an_entity`, not by a golden).

`bulk.txt`, per path: each message its stored rows and `Ids`; each failure (first, middle, last, two with different
statuses, a long name, JSON) the rows of the other targets stored and the error details; the repeated UpdateMultiple id
its second target skipped; the UpsertMultiple id twice refused before any row; by key and with the `partitionId`
parameter the rows found; cancelled, missing, empty, mixed and unknown targets their refusals; on `account` the standard
outcomes; the shared lookup and choice one instance after the call.

`parameters.txt`: each case the CLR types the core saw, or `not reached`. `steps.txt`: each call its dumps, deliveries
and stored rows; the Create of `pb_pipe` also runs a step at 10 that issues an elastic CreateMultiple through its own
service, and the row's `pb_data` holds the refusal it caught.

One `parameters.txt` change was made by hand in Task 3 (the elastic Upsert on the model), not captured. It is in the case
`boundary Upsert of new_ed1sensor with a lookup value by key`, in the `seam:` block only: its `Target` now shows the id
`{a:row 1 boundary}` and the line `partitionid: System.String="ed2-parameters-1"`. The `seam:` block prints the boundary's
internal model request after the call. Before Task 3, the bridge did not read that request back after a fault. Since Task 3,
the core validates the model Target in place (Decision 3), so when the lookup by key fails afterwards, the request already
carries the id and `partitionid` from the key. Nothing a caller, a step or a webhook sees changes: the caller's own
`Entity` is the same as before (the `Request:` block of this case and `upsert.txt` are unchanged).

Not pinned, with the reason:

- **Calculated values removed from the Target** (the handler's validation): an elastic table cannot have a calculated,
  rollup or formula column, so no Target can carry one.
- **Cancellation between targets:** the call is cancelled before it starts (service only; the pipeline and the boundary
  refuse every elastic bulk request before any target). Cancelling after the first target needs a hook between two
  singles that the caller controls: a step runs in the plug-in sandbox and cannot reach the caller's token, and the core
  seam runs inside the first single, whose own work would then see the cancellation. So the golden does not tell a
  check between targets from one before the loop.
- **The column order of a Cosmos `Result` on the Web API:** the Web API lines re-serialise JSON held in a string with its
  properties in name order (so the lines read the same on both engines). The SDK lines of `cosmos.txt` keep the `Result`
  JSON as it is, and pin the order there.

## Paths (Step 1 checked)

- **service**: `OrganizationService.ExecuteAsync` (and `UpsertAsync`) through `TestServices.NewOrganizationService`, as
  the administrator or the probe user.
- **pipeline**: `PipelineExecutor.ExecuteAsync` at depth 1, with `InvocationContext.ServerSetValues` for the server
  values cases.
- **boundary** (the plug-in path): `IPipelineCore.ExecuteCoreAsync` in a transaction of its own, committed when the call
  succeeds and rolled back when it fails.
- **webapi**: `/api/data/v9.2/` on the shared host as the administrator. Bodies are written with their properties in
  name order, with any JSON held in a string re-serialised the same way, and each line gives the `x-ms-session-token`
  header (or `none`). An Upsert is a `PATCH {set}({key})`, the query is
  `GET ExecuteCosmosSqlQuery(QueryText=@p1,…)` with aliases, and a bulk message is
  `POST {set}/Microsoft.Dynamics.CRM.{message}`.

The bulk messages reach the core only through the service and the Web API. The pipeline and the boundary lines record
today's answer to a bulk request at those entries (see below).

Some cases have no `webapi` line because the Web API cannot say them:

- an Upsert without an id, a lower-case message name, a missing Target or an `EntityReference` Target: a PATCH URL names
  one row of one entity set;
- a `QueryParameters` value that is not a string, a number or a Boolean, `QueryParameters` as a string or a dictionary,
  `QueryText`, `PageSize`, `PagingCookie` or `PartitionId` of another type: the function's parameters are typed in
  `$metadata`, and `QueryParameters` is a JSON key/value list;
- the 32,768 and 32,769 character `QueryText`: the alias does not fit a request line;
- the probe user and `UnMaskedData`: the Web API lines run as the administrator, and the parameter is not in the
  function's signature;
- a DeleteMultiple by id with the `partitionId` parameter, an UpdateMultiple, UpsertMultiple or DeleteMultiple by key
  or with the parameter, and the optional parameters of the bulk messages: a bulk body carries entities, each with its
  own `partitionid`;
- a cancelled call, an unknown table (the URL names the entity set), the `new_ed2cosmos` choice rows (a JSON body never
  shares an instance) and the lower-case message.

The `MessageRequest` seam's `AsyncLocal` does not flow through the test server, so `parameters.txt` has no Web API part.

**Step 1.**

The Step 1 bullets below describe the code before Tasks 2 and 3 of S.2e4d2, as captured: since then `QueryParameters`
reaches the core as a `ParameterBag` (a `ParameterCollection` subclass included) and the elastic Upsert is answered on the
model, with no held window and no bridge (see `docs/development.md`).

- **What reaches the core** (`parameters.txt`, `seam:` lines):
  - The Upsert Target is a `Xrmd.Model.Records.Record`. Its values are `System.String`, `Int32`, `Int64`, `Decimal`,
    `Double`, `Boolean`, `DateTime`, a `ChoiceValue` and a `RecordReference`. Its `KeyAttributes` values are
    `System.Guid` or `System.String`, as the caller gave them. A lookup given by key is a `RecordReference` with
    `KeyAttributes`. The `partitionId` parameter is a `System.String`.
  - Through the service, an Upsert by key reaches the core with its `Id` already filled and `partitionid` already
    appended.
  - Of `ExecuteCosmosSqlQuery`, `QueryText`, `EntityLogicalName`, `PagingCookie` and `PartitionId` arrive as the
    caller gave them (`System.String`, or `System.Int32` for the refused cases), and `PageSize` as `System.Int32` or
    `System.Int64`.
  - **`QueryParameters` arrives as an SDK `Microsoft.Xrm.Sdk.ParameterCollection`, with its values untouched.** These
    include SDK `EntityReference`, `OptionSetValue`, `Money`, `Entity`, `EntityCollection`, `EntityReferenceCollection`,
    `OptionSetValueCollection`, `AliasedValue` and a nested `ParameterCollection`. The mirror converts a top-level
    `ParameterCollection` and the known value types, not a `ParameterCollection` held as a parameter's value.
  - A `Dictionary<string, object>` arrives as itself. A string arrives as a string.
  - The bulk singles reach the core as `Create`, `Update`, `Upsert` or `Delete` model requests with a `Record` Target.
    Only the `partitionId` parameter is carried onto each single. At the boundary, the bulk request reaches the core as
    a model request with a `RecordCollection`.
- **The row types** (`cosmos.txt`, `row types`): a model row holds `RecordReference` for the lookup and the owner,
  `ChoiceValue` for the choice, and the primitive type of the SDK row for every other column (`String`, `Int32`,
  `Int64`, `Decimal`, `Double`, `Boolean`, `DateTime`, `Guid`). No `MoneyValue` or `ChoiceValues` can come from an
  elastic column (those column types are refused on an elastic table), so the money and multi-choice arms of the query's
  value writer are reached by no column today.
- **The caller's Target.** The elastic Upsert handler changes the SDK `Entity` it holds in place: the id from the key,
  `partitionid` appended, also when validation then throws. `upsert.txt` shows the change on all three SDK paths.
  - In the pipeline, Upsert is not answered on the model (`Run.CoreOnModel` is false). It takes the held window:
    `HoldAtCoreAsync` writes the model request out and holds the SDK request (`CoreHandOff.Hold`). The bridge runs the
    handler on that held request. `ReleaseCore` reads it back (`mirror.In(run.Sdk)`).
  - At the boundary, Upsert is not answered on the model either. `CoreSdkBoundary.CoreAsync` passes it to the bridge,
    which writes the model request out onto its twin and reads it back after the handler.
  - The elastic Create's in-place change is carried by `CoreSdkBoundary.KeepCallerTarget` instead. It covers Create and
    Update only: an elastic Target, a Target by key, or a lookup by key is written out (`mirror.Out(record)`). The
    pipeline reaches it through `CoreOperationAsync` → `CoreSdkBoundary.CoreAsync`.
- **Catalog** (`steps.txt`): Upsert has its `sdkmessagefilter` row on both elastic tables, and `IsEventOn` is true.
  `ExecuteCosmosSqlQuery` has its `sdkmessage` row but no filter row (`IsEventOn` false). A step on it registers with no
  table and fires with `PrimaryEntityName` `new_ed2cosmos`. A step naming the table is refused (404 on the filter). Steps
  on CreateMultiple and UpsertMultiple of an elastic table are refused at registration.
- **Each case makes a real change** (see [What each case changes](#what-each-case-changes)). A replace starts from a row
  with values in every column the replace clears, owned by another user.
- **Not observable through public members:** whether an UpsertMultiple `Results` entry is the single's own response
  instance (the service copies each single's results into a new `UpsertResponse`). `bulk.txt` records each entry's
  values and keys, and that the entries are distinct instances.

## Normalisation

`CoreScenarioKit.Normalize` runs over the whole file:

- ids the test names are written by role (`{a:row service}`, `{a:new pipeline}`, `{a:shared account}`, …);
- the kit's known ids are written `{user}` and so on;
- every other id is written `{id1}`, `{id2}`, … in first-seen order, and the empty Guid `{empty}`.

Session tokens are checked against `^0:[0-9]+$` and written `0:{version}`, also inside a step's `OutputParameters`.
In `upsert.txt` and `bulk.txt` a response token, each UpsertMultiple entry's token and the Web API header are also
written by role, never by number: `0:{version} = version of row {a:…}` names the stored row whose `versionnumber` the
token is (or `= no stored row's version`). A bulk response carrying the last single's token names the last written
target's row.
Paging cookies of the three pages are written `{cookie-1}`, `{cookie-2}` after the next page has been read with them. A
cookie in another answer is written `{cookie}`. Error details are written with their JSON re-serialised. Dates in the
stored rows are written `{date}`; the values the probes write are fixed (2001-02-03). No run id, timestamp or
`versionnumber` reaches a file.

Stored rows are written `column=value`, without the engine's CLR type, in the order of their masked text. CLR types are
written by full name, with generic arguments by name and no assembly version. In `parameters.txt` (the `seam:` lines) a
model value is written by the SDK type it stands for (`Record` as `Microsoft.Xrm.Sdk.Entity`, `RecordReference` as
`EntityReference`, `RecordCollection` as `EntityCollection`, `ParameterBag` as `ParameterCollection`, `ChoiceValue` as
`OptionSetValue`, and so on), a record or reference is spelled out the same way in either form, and a value held in a
parameter bag (`QueryParameters`) is written by its type name only. So the file reads the same whether the core gets
the SDK or the model form. In `steps.txt` the plug-in's object tokens
are numbered `@1`, `@2`, … in first-seen order.

## What today's code shows (recorded as it is)

- **Upsert, the four paths.** The service, the pipeline and the boundary agree except in two cases:
  - A lookup given by key on a standard table is a 400 ("Key attributes (accountnumber) are not supported …") on the
    service and the boundary. On the pipeline it is a 404 "account With Id = {empty}", and the caller's `Entity` is left
    as it was. This is the difference `elastic-edge-golden` records for Create and Update, tracked in issue #406.
  - At the boundary, an Upsert of a standard table is a `NotSupportedException` "Request 'Upsert' is not supported yet."
    The service and the pipeline answer it in the pipeline's merge stage.
- **Upsert, refusals.** Through the service, the lookup-by-key and the "differs from the key" refusals, and both
  validation failures, happen before the handler runs: the service validates the Target and fills its id first. On the
  pipeline and the boundary they are the handler's (the pipeline's lookup by key excepted, above), and so is the
  "differs from the parameter" refusal on every path. The texts are the same on every path.
- **Upsert, other answers.** `UpsertAsync` with create-only is a 400 "Create-only upsert is not supported for the elastic
  table" with or without a row, and the caller's `Entity` is left as it was. Server values on an Upsert are an
  `InvalidOperationException` "Server values are written on a Create only" on the pipeline and the boundary.
- **Upsert, the replace.** A replace clears every column the Target does not name: the time to live, the payload, the
  notes and the lookup. The owner, the partition and a file are kept. A lookup to an elastic row given by key resolves on
  every SDK path, and its id is written into the caller's own `EntityReference`; the caller's Target and its value
  objects stay the instances it sent.
- **Upsert, the Web API.** The Web API's PATCH is update-only on an elastic table, as documented in
  `docs/elastic-tables.md`:
  - each create case is a 404, and each replace updates only the columns the body names;
  - a quoted pk in a key and a bind by alternate key are each a 400;
  - `?partitionId=` is ignored on a PATCH, so the replace "by id with the `partitionId` parameter" is a 404.
- **Upsert, steps.** An Upsert by key through the service has its `Id` and `partitionid` filled at stage 20. Through the
  pipeline it has them empty at 20 and filled at 40. The webhook gets `InputParameters` `[Target]`. An Upsert issued
  by a step runs its own steps at depth 2.
- **ExecuteCosmosSqlQuery.** The service, the pipeline and the boundary answer every case alike: `Result` is an
  `expando` with `HasMore`, `Result` (the JSON text) and `PagingCookie` only when more rows follow.
  - `SELECT *` and a path into a non-JSON column are refused. A JSON path that is missing or goes through a scalar is
    left out of the row.
  - `EntityLogicalName` in upper case is "not found".
  - The Web API refuses a `Guid` or `DateTime` parameter, a missing `QueryText` or `EntityLogicalName`, and a `PageSize`
    string in its own words (the function's parameter binding), before the handler.
  - The probe user gets the rows without `new_secret`, and a filter on it is a 403 `0x8004F504`.
  - Server values are an `InvalidOperationException` on the pipeline and the boundary.
- **The bulk fan-out, the service and the Web API.**
  - Each target runs as its own single message, and a failing target does not stop the others: the other rows are
    stored. The fault is the first failure's, with `Plugin.BulkApiErrorDetails` listing every failure (`Id`,
    `RequestIndex`, `StatusCode`).
  - A repeated UpdateMultiple id runs once. An UpsertMultiple naming one row twice is refused before any row.
  - UpsertMultiple answers one `UpsertResponse` per target, each with the session token of its own row. Every write
    message carries the token of the last target it wrote (a skipped repeated id writes nothing).
    DeleteMultiple answers no token.
  - On `account`, CreateMultiple succeeds and DeleteMultiple is "not yet implemented".
  - The caller's `Targets` keep a shared lookup or choice as one instance.
  - A lower-case `createmultiple` is answered as CreateMultiple.
  - The Web API refuses an elastic CreateMultiple in a change set (as documented: elastic tables commit in a transaction
    of their own).
- **The bulk fan-out, the pipeline and the boundary.**
  - At depth 1, the pipeline refuses an elastic bulk request with an `InvalidOperationException` "… is not a
    standard-table bulk request: the organization service routes it". It refuses DeleteMultiple with a
    `NotSupportedException`.
  - The boundary answers every bulk request with a `NotSupportedException` "Request '…' is not supported yet."
  - A plug-in's own call gets the documented 400 "CreateMultiple cannot be called from plug-in code." (`steps.txt`, the
    `pb_data` of the `pb_pipe` row, through the service and the pipeline).
- **Shared values across rows** (`steps.txt`). A pre-operation step that changes the shared choice value in place on
  the first row of an elastic CreateMultiple or UpsertMultiple changes it for the second row too (the same object token
  in both rows' dumps). Both rows are stored with the new value, and the caller's `Targets` see it. Each single runs on
  the caller's own SDK objects.
