# Core SDK bridge golden dumps (S.2f5c)

What `tests/Xrmd.Integration.Tests/SdkBridgeProbeTests.cs` saw of the four `CoreSdkBridges` members the core called
besides `JobQueryData`: `Paging` (the top-level `PagingInfo` of RetrieveEntityChanges, RetrieveDuplicates and the two audit
history reads), `EntityChanges` (the RetrieveEntityChanges answer), `NestedResponse` (the answer AddToQueue reads from its
nested `queueitem` Create) and `ReadQuery` (a RetrieveMultiple `Query` that is not a model query definition), and the fault
texts that print a misplaced value. They were captured on the code before a top-level `PagingInfo` crosses the mirror as
its `QueryPaging` twin, before the change page has a model twin, before the nested answer is read at the boundary and
before the core reads model query definitions only (plan S.2f5c, Task 1; items 1 to 5 of the plan's Review Focus and
Decision 6). Later tasks keep these files byte-identical. The same write-if-missing rule applies as in the other golden
directories: a missing file is written once and the test fails, and an existing file is never rewritten.
`.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) as the fixture's
administrator, with:

- the probe table `new_f5ctracked` (user-owned, primary column `new_name`, change tracking on), made once if missing
  (`SdkBridgeProbeTests.EnsureTrackedTableAsync`) and kept. It holds no row but the test's own;
- for the audit reads, `new_f2audited` of [`audit-read-golden`](../audit-read-golden/README.md#arrangement)
  (`AuditReadProbeTests.EnsureTableAsync`), with the organization's auditing switched on for the arrangement and the
  reads, and restored in a `finally`;
- for RetrieveDuplicates, the duplicate detection kit of `CoreScenarioKit.DuplicatesAsync` (a rule on `contact`'s
  `emailaddress1`, published and run);
- for `misplaced.txt`, `new_ed2cosmos` of [`elastic-message-golden`](../elastic-message-golden/README.md#arrangement) and
  the `pb_pipe2log` table of the context dump.

Fixed ids are `d0d0d0d0-0000-4000-8000-000000f5c{n:D3}` (the `f5c` range, used by no earlier probe): paging 1xx, changes
2xx, nested 3xx, query 4xx (none used), misplaced 6xx; 5xx is kept for the tests of Tasks 2 to 4. The steps use
`Xrmd.TestPlugins.BridgeProbePlugin` (configuration by its unsecure string: `page|count={n}`, `page|replace={n}`,
`page|string`, `page|capture|{key}`, `changes|capture|{key}`, `changes|token={text}`, `changes|dropfirst`,
`changes|set={attr}={text}`, `changes|replace`, `changes|nullitem`, `id|{guid}`, `put|{key}` and
`put|{key}|{capture}`; a capture hands the held instance to the process with `AppDomain.SetData`) and
`Xrmd.TestPlugins.ContextDumpPlugin`.

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its
own and each row by id: the `new_f5ctracked` rows of the class's ids (1xx, 2xx and 6xx; the 5xx ids of Tasks 2 to 4 are
left alone) and their entries in the deletion log (`meta.deleted_record`), the contacts, `new_f2audited` rows and audit
rows of the test's ids, the queue items of the test's queues, the test's emails and queues, the service endpoint, and the
plug-in steps and plug-in types the test registered; then the step registry is invalidated. The `pb_pipe2log` and
`asyncoperation` rows a case wrote are found by a whole-table snapshot taken before the case: every row not in the
snapshot is deleted by its id. This holds while nothing else writes those tables during the case (the `xrmd` collection
runs one test at a time and the fixture's async worker is off). The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync` itself.

What the shared `CoreScenarioKit` clears, as for every test that uses it: its start and its dispose run
`PluginTestHelper.ClearAsync`, which removes every plug-in step, type and assembly, and, once the duplicates kit is used
(`kit.DuplicatesAsync()`, here for RetrieveDuplicates), its dispose also deletes the `asyncoperation` rows with `statecode`
0. Running the class twice in a row in one database gives the same files and leaves none of the class's rows.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{p:row a}`, `{c:row 1}`, `{n:case 2 stored queueitem}`,
`{m:created row}`… by what they are, every other id numbered `{idN}` in first-seen order. A change tracking token
(`{version}!{yyyy-MM-dd HH:mm:ss}`) is `{token}`, its paging cookie (`{to}!{phase}!{last}!{seconds}`) `{cookie}`; in a
`CoreDump.ValueText` the `DataToken` result is `{DataToken}` and a row version `{rowversion}`. A webhook body is the JSON
as received, re-indented with its members in the order received; dates are `{date}`, row versions `{rowversion}`. A
queued job's context is its XML re-indented, with the same rules. A plug-in's object tokens are numbered `@1`, `@2`… in
first-seen order.

The `members` section of `paging.txt` writes each answer with a neutral text (`Answer`): results by name, a change page by
its scalars and items (`updated` with the row, `removed` with the reference), a collection by its paging values and row
ids, the audit details by their kind and audit row. An SDK response and a model response that answer alike give the same
lines; the classes are not written there (the model caller's answer is the subject of Decision 6, below).

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `paging.txt` | `Paging_is_todays` | Review Focus 1 and 2. Section `registrations`: which steps the organization takes. Section `steps`: per case and door the outcome, `CoreDump.ValueText` of `EntityChanges` and the caller's `PageInfo` after the call (its type, five members, whether it is the caller's own instance and whether it is the instance the capturing step held). Section `members`: per message and door page 1's cookie, then page 2's answer and the caller's `PagingInfo` after the call; then the model caller's page 1 and page 2 on the model entry (the answer only). |
| `changes.txt` | `Change_pages_are_todays` | Review Focus 3. Section `members`: the public constructors and properties of `BusinessEntityChanges`, `NewOrUpdatedItem` and `RemovedOrDeletedItem` (reflection). Then per case and door: the outcome, the caller's `EntityChanges` after the call (the four scalars, each item's class, `Type` and row with its attributes in order, or reference), whether it is the instance the step at rank 7 held, the webhook body the receiver got, and the queued job's stored context. |
| `nested.txt` | `Nested_answers_are_todays` | Review Focus 4. Per case: the outcome, the `QueueItemId` by role and the `queueitem` rows of the case's queue (`queueitemid` and `objectid` by role). |
| `query.txt` | `Queries_are_todays` | Review Focus 5. Per case and door the outcome (fault type, code, status, text). |
| `misplaced.txt` | `Misplaced_values_are_todays` | Decision 6. The run-time `ToString()` of a `PagingInfo` and a `BusinessEntityChanges`; per site, value and door the outcome (and the answer of a call that succeeds); then the extra parameter cases: the outcome, the caller's parameter after the call, which instance it is, and the `InputParameters` of the context dump step. |

The doors: **service** is the organization service (`kit.Admin.ExecuteAsync`); **pipeline** is the pipeline's SDK entry
(`CoreScenarios.ViaPipelineAsync`); **core boundary outside the pipeline** is the core's public boundary for a message
answered outside the pipeline (`CoreScenarios.ViaCoreAsync` of a non-pipeline scenario); **public boundary** is
`CoreSdkBoundary.ExecuteCoreAsync` (with the nested delegate named in the case); **model entry** is
`PipelineExecutor.ExecuteModelAsync` for RetrieveEntityChanges and RetrieveDuplicates and
`IPipelineCore.ExecuteNonPipelineAsync` on a model request for the two audit reads.

### What each case changes

`paging.txt`:

- **registrations**: a step with no table filter on RetrieveEntityChanges at stage 20 and at stage 40, synchronous, and
  at stage 40 asynchronous: each is registered. A step on RetrieveDuplicates, RetrieveRecordChangeHistory or
  RetrieveAttributeChangeHistory: 404 `sdkmessage With Id = … Does Not Exist` (none of the three is a message the catalog
  writes), so no step reaches their paging.
- **steps** (Review Focus 1): RetrieveEntityChanges of the probe table (rows a, b, c) with the caller's
  `PagingInfo { Count = 50, PageNumber = 1 }`; a stage 20 step at rank 1 changes `PageInfo`, a step at rank 2 captures what
  is held after it.
  - **the step leaves PageInfo as it is**: three rows; the caller's own instance, which is also the one the step held.
  - **the step sets Count to 1 in place**: one row and `MoreRecords` true; the caller's own instance, `Count` 1.
  - **the step replaces PageInfo with a new PagingInfo { Count = 2, PageNumber = 1 }**: two rows and `MoreRecords` true;
    the caller's `PageInfo` is now the step's instance, not its own.
  - **the step replaces PageInfo with the string "no paging"**: three rows (the default page); the caller's `PageInfo` is
    the string.

  The answer of the in-place case (one row) and of the replacement case (two rows) separate a core that reads the values
  the step left from one that reads the caller's own values (fifty rows a page: three rows); the string case separates a
  core that reads any other value as no paging from one that fails on it.
- **members** (Review Focus 2): page 1 with `Count` 1 gives the cookie; page 2 is a `PagingInfo` with every member set
  (`PageNumber` 2 with page 1's cookie, `Count` 1, `ReturnTotalRecordCount` and `ReturnRecordCountLessThanMarv` true).
  - **RetrieveEntityChanges** (rows a, b, c): row b, `MoreRecords` true, a new cookie.
  - **RetrieveDuplicates** (contacts a, b, c with the same `emailaddress1`; the finder orders by id, and the three ids
    differ in their last byte only, so both engines order them alike): contact b, `MoreRecords` true, `PagingCookie`
    null, `TotalRecordCount` 0.
  - **RetrieveRecordChangeHistory** and **RetrieveAttributeChangeHistory** of `new_text` (the row created with `t0`, then
    updated to `t1` and `t2`: audit rows 1 to 3): audit 2 (`t0` to `t1`), `MoreRecords` true, `PagingCookie`
    `<cookie page="2" />`, `TotalRecordCount` 3.

  Every door and the model entry give the same answer, and each SDK caller's `PagingInfo` after the call is its own
  instance with the five members as sent. Page 2 against page 1 separates a core that reads `PageNumber` and the cookie
  from one that does not; the total (3 for the audit reads) separates one that reads `ReturnTotalRecordCount`.

`changes.txt` (Review Focus 3): rows 0 to 2 created; a sync without a token gives a token; row 1 updated, row 2 deleted,
row 3 created; then RetrieveEntityChanges with that token and `PagingInfo { Count = 50, PageNumber = 1 }`, whose page is
row 1 and row 3 updated, then row 2 removed. Stage 40 steps at ranks 1 to 3 change the page, a step at rank 7 captures the
page it holds, and a webhook step or an asynchronous step at rank 8 may follow.

- **the steps leave the page as it is**: the three items; the caller's page is the instance the step held.
- **in place**: `DataToken` `f5c-token`, the first item removed, `new_name` `f5c-set` on every updated row: the caller's
  page holds row 3 (with `f5c-set`) and row 2, and the token; the same instance.
- **a replacement page with no item**: the caller's page is the step's `BusinessEntityChanges { DataToken = "replaced" }`
  with `Changes` null; the same instance as the step held.
- **an item with a null entity appended**: the fourth item is a `NewOrUpdatedItem` whose `NewOrUpdatedEntity` is null.
- **a webhook step after no change**, **after the in-place changes**, **after an item with a null entity**: the caller's
  page as in the cases above, and one body each, whose `OutputParameters` hold the page as the steps left it (the token,
  the items, the null entity).
- **an asynchronous step at 40 (queued, not run) after the in-place changes**: one job queued (`operationtype` 1, state 0);
  its stored context holds the page as the steps left it.

The in-place and replacement cases separate an answer that is the page the steps hold from a copy made before them; the
webhook and job cases separate a body written from that page from one written from the core's answer.

`nested.txt` (Review Focus 4): AddToQueue of the case's email to the case's queue.

- **organization service**: `QueueItemId` is the stored queue item.
- **organization service**, **pipeline**, **public boundary, nested delegate runs the pipeline**, each **with a step at 40
  on the queueitem Create that sets id** (`OutputParameters["id"]` to the fixed id `{n:id the step sets}`): `QueueItemId`
  is the step's id; one queue item is stored, with its own id.
- **public boundary, nested delegate answers a CreateResponse with a fixed id and writes nothing**: `QueueItemId` is the
  delegate's id; no queue item is stored.
- **public boundary without a nested delegate**: `QueueItemId` is the stored queue item.

The step cases separate a core that reads the nested answer as the steps left it from one that reads the answer the core
built before them; the delegate case separates one that reads the delegate's answer from one that reads a stored row.

`query.txt` (Review Focus 5): RetrieveMultiple through the pipeline and the organization service with `Query` absent, null
and a string: 400 `Required parameter 'Query' of request 'RetrieveMultiple' is missing or not a QueryBase.` on both.

`misplaced.txt` (Decision 6), each with a `PagingInfo { Count = 3, PageNumber = 1 }` and a
`BusinessEntityChanges { DataToken = "f5c" }`, through the organization service and the pipeline (the core boundary
outside the pipeline for the audit read):

- **Create with SuppressDuplicateDetection = value**: 400 `… must be a Boolean, got 'Microsoft.Xrm.Sdk.Query.PagingInfo'.`
  (and `'Microsoft.Xrm.Sdk.BusinessEntityChanges'`): the text prints the value's `ToString()`.
- **Create with Target = value**: 400 `… is missing or not a Entity.` (a fixed name).
- **AddUserToRecordTeam with Record = value**: 400 `… is missing or not a EntityReference.` (a fixed name).
- **RetrieveMultiple with Query = value**: the 400 of `query.txt`.
- **RetrieveEntityChanges with PageInfo = value**: an answer for both values, with no fault. The table is empty, so the
  line does not show which page size is used, and does not separate a `PagingInfo` that is read from one that is not.
- **RetrieveRecordChangeHistory with PagingInfo = value**: an empty answer for the `PagingInfo`, 400 `… must be a
  PagingInfo.` for the page.
- **ExecuteCosmosSqlQuery with QueryParameters { @p = value }**: 400 `… has an unsupported type
  'Microsoft.Xrm.Sdk.Query.PagingInfo'.` (and `'Microsoft.Xrm.Sdk.BusinessEntityChanges'`).
- **Create with new_name = value** (an attribute value): 400 `… expects a value of type String, got PagingInfo.` (and
  `BusinessEntityChanges`).
- **extra parameters**: a Create of the probe table with a parameter a Create does not read, with a stage 20 step at rank 1
  and the context dump at rank 2.
  - **Extra sent by the caller, replaced by a step at 20 (`put|Extra`)**: through the organization service the caller's
    `Extra` stays its own instance (`Count` 3), and the step's `PagingInfo { Count = 7 }` is what the dump sees; through the
    pipeline the caller's `Extra` is the step's instance after the call.
  - **PageInfo sent by the caller, captured by a step at 20**: through the organization service the step finds no
    `PageInfo` (500, the plug-in's `KeyNotFoundException`), as the service's Create carries the parameters a Create reads;
    through the pipeline the step holds the caller's own instance and the dump shows it.

## Step 1 (checked before the probes)

- **Each case gives the outcome its line says** on today's code, as the files show.
- **The member each case reached, on the code before S.2f5c (the code the goldens were captured on).** The
  `CoreOperations.MessageRequest` seam showed, for RetrieveEntityChanges through the organization service and the pipeline,
  RetrieveDuplicates through the organization service and RetrieveRecordChangeHistory through the core boundary outside the
  pipeline (the organization service answers the audit reads itself, outside the seam), that the core got the caller's own
  `Microsoft.Xrm.Sdk.Query.PagingInfo` (the same instance), which the three readers read through the bridge member `Paging`;
  a model caller's `QueryPaging` was read as it was. Every RetrieveEntityChanges answer was built by the bridge member
  `EntityChanges` (`ChangeTracker.ToResponse`). Every AddToQueue with a nested delegate read the queue item's id through the
  bridge member `NestedResponse` (the step cases show the answer read after the step); without a delegate the core wrote the
  row itself. The cases of `query.txt` reached the 400 branch of the bridge member `ReadQuery`; its SDK branch was reached
  only by an in-process model caller (Decision 6, below). Those four members are removed since S.2f5c.
- **Steps**: see `registrations` in `paging.txt`. RetrieveDuplicates and the audit reads take no step (today's refusal,
  recorded once there).
- **Public signatures** (reflection, `changes.txt` section `members`): `BusinessEntityChanges` has a public parameterless
  constructor and public setters on `Changes`, `DataToken`, `GlobalMetadataVersion`, `MoreRecords`, `PagingCookie` and
  `RecordCountLessThanMarv`; `NewOrUpdatedItem` has constructors `()` and `(ChangeType, Entity)` and public setters on
  `NewOrUpdatedEntity` and `Type`; `RemovedOrDeletedItem` has constructors `()` and `(ChangeType, EntityReference)` and
  public setters on `RemovedItem` and `Type`. At run time `PagingInfo.ToString()` is `Microsoft.Xrm.Sdk.Query.PagingInfo`
  and `BusinessEntityChanges.ToString()` is `Microsoft.Xrm.Sdk.BusinessEntityChanges` (`misplaced.txt`).
- **The fault sites of Decision 6** (`git grep -nE "got '\{|GetType\(\)\.(Full)?Name|SdkTypeNames\.(Text|FullName|Of)\(" --
  src/Xrmd.Core src/Xrmd.Security src/Xrmd.Audit 'src/Xrmd.Pipeline/*.cs'`), the sites that read a model request's
  parameter, each with the case of `misplaced.txt` that reaches it:
  - `src/Xrmd.Core/CoreOperations.Messages.cs` `DetectDuplicates`: `SuppressDuplicateDetection` of a Create; prints the
    value itself (its `ToString()`), so a top-level value whose model type changes would print another text: **Create with
    SuppressDuplicateDetection = value**.
  - `src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs` (the `Target` of a Create, a fixed name through `SdkTypeNames.Of`):
    **Create with Target = value**.
  - `src/Xrmd.Security/AccessTeamRules.cs` `RecordTeamParameters` (a fixed name through `SdkTypeNames.Of`): **AddUserToRecordTeam
    with Record = value**.
  - `src/Xrmd.Core/Elastic/ElasticCosmosQuery.cs` (through `SdkTypeNames.FullName`): a value inside `QueryParameters`, a
    `ParameterCollection` held as a value: **ExecuteCosmosSqlQuery with QueryParameters { @p = value }**.
  - `src/Xrmd.Core/CoreOperations.Messages.cs` (`Query type '…' is not supported`, on a model query definition): not
    reachable by either value, as the RetrieveMultiple reader sends any value that is not a model definition to the 400 of
    **RetrieveMultiple with Query = value**. `src/Xrmd.Core/CoreOperations.cs` (the same text in the SDK query reader): reached
    only by a `QueryBase` subclass no reader knows, which cannot be declared (below).

  Not kept, as they read no model request's parameter: `src/Xrmd.Audit/ChangeData.cs` (an audit change),
  `src/Xrmd.Core/InitializeFrom.cs` (a mapping's enum member), `src/Xrmd.Core/MetadataOperations.cs` (the SDK request of a
  metadata write), `src/Xrmd.Pipeline/CustomApis/CustomApiValidator.cs` (the SDK request and outputs of a custom API),
  `src/Xrmd.Pipeline/Sdk/PluginRunner.cs`, `src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs` (the webhook log line) and
  `src/Xrmd.Pipeline/Webhooks/WebhookSender.cs` (exceptions), `src/Xrmd.Security/AccessTeamRules.cs` `InvalidTemplateMask`
  and `src/Xrmd.Security/CurrencyRules.cs` (attribute values, whose rule does not change; the attribute case of
  `misplaced.txt`, **Create with new_name = value**, pins the type text of an attribute value). Also pinned, as readers of the
  same parameters: the audit reads' `must be a PagingInfo` (a fixed name) and RetrieveEntityChanges, which reads any other
  value as no paging.
- **Cases that cannot be built**: a `QueryBase` subclass the test declares (Review Focus 5). The compiler refuses one:
  `QueryBase` has an abstract `Accept` whose parameter type the SDK does not make public, so no assembly outside the SDK can
  derive from it. No other case was left out.
- **Repeats dropped**, each already pinned: AddToQueue through the pipeline without a step (`core-response-golden/AddToQueue.txt`,
  section (a): `QueueItemId: Guid:{a:queueitem}`) and through the core's public boundary with a delegate that runs the pipeline
  without a step (section (b): `QueueItemId: Guid:{b:queueitem}`). No other case repeats a line of
  `core-response-golden/RetrieveEntityChanges.txt` (one row, `Count` 50, no step), `AddToQueue.txt`, `audit-read-golden/`
  (page 2 there has no `ReturnRecordCountLessThanMarv`, the misplaced paging values there are a string, an
  `AuditDetailCollection` and an `AttributeAuditDetail`) or `duplicate-edge-golden/` (page 1 of `Count` 1 there).

## The model-caller outcomes of Decision 6 (before S.2f5c)

These are xrmverse's in-process API, not a golden line: the task that changes each asserts the new outcome. Each was
observed on the code before S.2f5c with a model request built in a scratch test that is not committed (Decision 6: not a golden).

1. **A model caller's `QueryPaging` at a step.** A model RetrieveEntityChanges with `PageInfo` a
   `Xrmd.Model.Query.QueryPaging { Count = 50, PageNumber = 1 }` on the model entry, with a stage 20 `page|capture` step: the
   step's `InputParameters["PageInfo"]` holds the model `Xrmd.Model.Query.QueryPaging` itself (the same instance).
2. **A model caller's RetrieveEntityChanges answer.** On the model entry, with and without a step: `EntityChanges` is a
   `Microsoft.Xrm.Sdk.BusinessEntityChanges`.
3. **A model RetrieveMultiple holding an SDK `QueryExpression`** (of the probe table, one row): through
   `IPipelineCore.ExecuteCoreAsync` directly, answered (one row; the core got the `QueryExpression` and read it through
   the bridge member `ReadQuery`); on the model entry without a step, answered the same way; on the model entry with a stage 20
   step on RetrieveMultiple of the probe table, answered (one row; the step held a `QueryExpression`, and the core got a
   `RecordQuery`, the step's view read back in).

**No public door produces any of the three.** The organization service, SOAP and a plug-in's own service cross an SDK
request through a mirror, which kept a top-level `PagingInfo` as its own twin before S.2f5c (since S.2f5c it
crosses as its `QueryPaging` twin, and the caller keeps its own instance) and twins `QueryExpression`, `QueryByAttribute` and `FetchExpression` into model definitions; the Web API,
MCP and the CLI build SDK requests for these messages; the Web API and TDS queries reach the core as a model query
definition (`OrganizationService.QueryRequest`); the model XML readers read a `QueryPaging` only inside a query; the
organization service's model run is private to it; an SDK answer is the typed SDK response, whose `EntityChanges` an SDK
caller keeps; and no `QueryBase` subclass outside the SDK can exist.

S.2f5c changes each outcome: `Paging_reaches_the_core_as_a_model_value`, `Change_page_is_one_instance` and
`Queries_are_model_definitions` assert the new ones.

## Divergences

Pinned as they are, per caller. The first three outcomes are not yet verified against Dataverse; they are tracked in issue
#422.

- RetrieveDuplicates answers `TotalRecordCount` 0 with `ReturnTotalRecordCount` true (every door and the model entry).
- An organization service Create carries the parameters a Create reads: a parameter the caller adds (`Extra`, `PageInfo`)
  does not reach a step, and a step's change to such a parameter does not reach the caller's request. Through the pipeline
  the step holds the caller's own instance, and its replacement reaches the caller's request.
- AddToQueue answers the `QueueItemId` a post-operation step on the nested `queueitem` Create sets, through every door that
  runs that step.
- The paging order of duplicates across engines is the listed `Order of duplicates across engines` row; the ids of
  `paging.txt` sort alike on both engines.
