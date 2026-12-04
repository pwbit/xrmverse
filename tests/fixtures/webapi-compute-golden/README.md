# Web API compute golden dumps (S.2f6c3a)

What `tests/Xrmd.Integration.Tests/WebApiComputeProbeTests.cs` saw of the Web API's rollup function
(`GET CalculateRollupField(…)`), elastic query function (`GET ExecuteCosmosSqlQuery(…)`) and duplicate detection
operations (`POST duplicaterules({id})/Microsoft.Dynamics.CRM.PublishDuplicateRule`, `POST UnpublishDuplicateRule`,
`GET RetrieveDuplicates(…)`, `POST BulkDetectDuplicates`): what a step, a webhook and a queued job see of the six messages
the routes run, what a step that changes an input or an output does to the stored rows and the answer, which outcome each
input gets, and what each route answers. They were captured on the code before those routes send their requests through
the organization service's model door (plan S.2f6c3a, Task 1). Later tasks keep these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and
an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- the probe's own tables, made once if missing and kept (`WebApiComputeProbeTests.EnsureTablesAsync`):
  - `new_f6c3secure`, user-owned, duplicate detection on: `new_name`, `new_budget` (Currency), `new_code` (the column the
    duplicate rules match on), `new_secret` (a secured text column), the lookup `new_accountid` to `account`, the
    hierarchical self lookup `new_treeparentid` (relationship `new_f6c3secure_tree`), and five rollup columns whose
    definitions are the parity export's (`tests/fixtures/rollup/real`) with the names replaced: `new_ordercount` (a COUNT
    of the orders), `new_ordertotal` (a SUM of `new_amount` of the orders of status 2), `new_ordermoney` (the same SUM of
    `new_price`, Currency), `new_treebudget` (a SUM of `new_budget` over the hierarchy, Currency) and `new_securetotal`
    (as `new_ordertotal`, the column secured);
  - `new_f6c3order`, user-owned: `new_name`, `new_amount` (decimal), `new_price` (Currency), `new_status` (choice 1 to 3)
    and the lookup `new_parentid` to `new_f6c3secure` (relationship `new_f6c3order_parent`).

  The probe does not add rollup columns to `account` (as `RollupEdgeProbeTests` does on databases of its own): on the
  shared organization a column added to `account` would show in the other classes' goldens;
- the elastic tables `new_crgelastic` (`kit.EnsureElasticTableAsync`, `ElasticEdgeProbeTests.EnsureTablesAsync`) and
  `new_ed2cosmos` (`ElasticMessageProbeTests.EnsureCosmosTableAsync`), made if missing, kept; the rows of `new_ed2cosmos` a
  test makes are stored in a partition of its own (`f6c3-cosmos-{first id}`), and every query of the probe names it;
- a rollup row: a `new_f6c3secure` row with `new_budget` 20, a child row (`new_treeparentid`) with `new_budget` 50, and
  three orders (`new_amount` 100, 25.5 and 7; `new_status` 2, 2 and 1; `new_price` 40, 2.5 and 1000);
- duplicate rows of `new_f6c3secure` sharing a `new_code`, each with `new_secret`, and duplicate rules of
  `new_f6c3secure` on `new_code` (exact match); a rule is published and its job run with
  `DuplicateDetectionTestKit.PublishAndRunAsync` where a case needs a published rule. Duplicate detection is turned on for
  the organization (`kit.DuplicatesAsync()`, `SetOrganizationAsync(true, false)`) and off again when the kit is disposed.
  A table holds at most five published rules, so the rules of a caller or of a `$batch` case are removed before the next
  ones are published;
- users made in SQL with fixed ids and object ids, each with a role of its own: a member with the privileges (Global
  create, read, write, delete, append and append to on `new_f6c3secure`, `new_f6c3order` and `new_crgelastic`; Global
  `prvReadnew_ed2cosmos`, `prvReadDuplicateRule`, `prvWriteDuplicateRule`, `prvReadAccount`, `prvReadAsyncOperation`) and a
  member without the privileges (Basic `prvReadAccount`); and the non-member of `WebApiRecordProbeTests` (an Entra object
  id no `systemuser` holds);
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- the test plug-ins `ContextDumpPlugin` and `BridgeProbePlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`).
  `BridgeProbePlugin` gained two value kinds for this item, additive only: `record:{table},{guid},{column kind},…` (an
  `Entity` with one column per kind: `lookup`, `choices`, `aliased`, `references`, `records`, `entity`, `entities`,
  `referencearray`, `optionarray`, `moneyarray`, `objectarray`, `money`, `option`, `text`, `number`) and
  `expando:{HasMore};{PagingCookie or -};{Result}` (an `expando` `Entity` as ExecuteCosmosSqlQuery answers it);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}` (the `f6c3` range, used by no earlier probe): contexts 0100 to
0299, steps 0300 to 0499, faults 0500 to 0999, answers 1000 to 1199; 2000 to 4499 are kept for the tests of Tasks 2 to 4.

**Cleanup.** Before each test, the class removes by id what a stopped run may have left in the test's fixed-id range: the
orders, the rows of `new_f6c3secure` (the hierarchy cleared first), of `new_crgelastic` and of `new_ed2cosmos`, the duplicate
rules that exist (with their conditions and match codes), and the users and roles with their role assignments and role
privileges; `Contexts_are_todays` also removes its webhook endpoint. In a `finally`, each step in a `try`/`finally` of its
own, by id: the steps the test registered (by the ids their registration returned) and the plug-in types it registered,
then the step registry is invalidated; the webhook endpoint, its steps and its secret; the orders, the rows of
`new_f6c3secure` (the hierarchy cleared first), of `new_crgelastic` and of `new_ed2cosmos` of the test; the duplicate rules
of the test with their conditions and match codes (each one that exists, deleted by id); the users and roles with their
role assignments and role privileges; the `pb_pipe2log` rows and the `asyncoperation` rows that were not there before the
test (the ids read before, deleted one by one). The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

Ids are written by role (`kit.Name`, `GuardKit.Normalize`): `{a:rollup row, member}`, `{a:published rule}`, `{a:job 3}`,
`{a:sdkmessage PublishDuplicateRule}`, `{a:sdkmessagefilter CalculateRollupField of new_f6c3secure}`… by what they are;
`{user}`, `{businessunit}`, `{organization}`, `{empty}` for the kit's own; every other id numbered `{idN}` in first-seen
order (a correlation id, the boundary of a batch answer). A job id an answer names (`asyncoperationid`, `JobId`) is named by
role as it is read. The base URL is `{base}`; an ISO date of 2024 or later `{date}`; an etag `W/"{etag}"`; `versionnumber`
`"{version}"` in JSON and `{version}` in a dump or a queued context; a row version `{rowversion}`; the session token of an
elastic write `0:{version}`; a custom table's object type code in a fault text `OTC={otc}`. The paging cookie of the
elastic query is written as it is: it holds the fixed ids of the first and the last row of an ordered page. The queued jobs
of a case are sorted by their normalised text (`WebApiFileProbeTests.JobsAsync`). Every elastic query of the probe that
returns more than one row has an `ORDER BY`, so no page depends on the order rows are stored in.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets among `OData-Version`,
`Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). Then what the case reads behind it:
`dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, `queued jobs: N`
with each job's message, operation type, state and stored context, `stored:` the `new_f6c3secure` rows read back in SQL
(the name, the code, the budget and each rollup column with its `_base`, `_state` and `_date`), and `rule …:` a rule's
`statecode` and `statuscode` with its match codes (`no table`, or the count and each row's code named `{code N}` in
first-seen order). In `contexts.txt` the steps of one stage have distinct ranks (dumps 1, webhook 3, asynchronous dump 5;
the table-filtered dump 2 and webhook 4; the dump on `Update` 6), so their order is fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees. Sections `registrations`, `rollup`, `elastic query`, `duplicate detection`. |
| `steps.txt` | `Steps_are_todays` | What a step that changes an input or an output does. Sections `inputs at 20`, `outputs at 40`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |
| `answers.txt` | `Answers_are_todays` | What each route answers. Sections `rollup`, `elastic query`, `duplicate detection`. |

### What each case reads

`contexts.txt`: the steps registered for the test are `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook
step at 40 and an asynchronous `ContextDumpPlugin` step at 40 on each of the six messages; a `ContextDumpPlugin` step and
a webhook step at 40 on each message with its primary table (`new_f6c3secure` for CalculateRollupField,
RetrieveDuplicates and BulkDetectDuplicates, `new_ed2cosmos` for ExecuteCosmosSqlQuery, `duplicaterule` for
PublishDuplicateRule and UnpublishDuplicateRule); a `ContextDumpPlugin` step at 40 on `Update` of `new_f6c3secure`.

- **registrations**: one line per step: its registration's outcome.
- **rollup**: CalculateRollupField of a count, a decimal sum, a Currency sum and a hierarchical Currency sum on one rollup
  row, then of a `new_crgelastic` row (`new_name`).
- **elastic query**: every parameter (`QueryParameters` of each accepted type, `PageSize`, `PartitionId`, `PagingCookie`
  null); an alias quoted and an alias unquoted; only the two required parameters, inline; the first page of `PageSize` 2,
  then the second page with its cookie.
- **duplicate detection**: PublishDuplicateRule (then its job run and the rule read again); RetrieveDuplicates with
  `PagingInfo` and a `BusinessEntity` with its key, and without `PagingInfo` and a `BusinessEntity` without its key;
  BulkDetectDuplicates with a `QueryExpression` and recipients as ids, and with a `FetchExpression` and recipients as
  `activityparty` objects; UnpublishDuplicateRule.

`steps.txt`: per case the step's registration line, the request and the answer, the queued jobs and the stored rows.

- **inputs at 20**: a `BridgeProbePlugin` step at 20 that sets `FieldName` of CalculateRollupField (to another rollup
  column and to a column that is not one); `QueryText`, `PageSize` and `EntityLogicalName` of ExecuteCosmosSqlQuery;
  `PagingInfo` and `MatchingEntityName` of RetrieveDuplicates; `JobName` of BulkDetectDuplicates; `DuplicateRuleId` of
  PublishDuplicateRule.
- **outputs at 40**: a step at 40 that sets `Entity` of CalculateRollupField to a row with each kind of column value
  (`lookup,choices,aliased`; `references,records,entity,entities`;
  `referencearray,optionarray,moneyarray,objectarray`; `money,option,text,number`), to a row of `account`, to a row of a
  table that does not exist, to a string and to null; `Result` of ExecuteCosmosSqlQuery to an `expando` with a cookie,
  `HasMore` true and rows of each JSON kind (an object, a number, a string, null, an array), to an `expando` whose
  `Result` is not JSON, to a string and to null; `DuplicateCollection` of RetrieveDuplicates; `JobId` of
  BulkDetectDuplicates and of PublishDuplicateRule.

`faults.txt`:

- **http**: for each route the valid request and the inputs that differ by one. CalculateRollupField: inline, an unknown
  parameter, a parameter given twice, no `FieldName`, no `Target`, an alias without a value, a `Target` that is not a
  record reference, of an unknown entity set, with a malformed key, that does not exist, a `FieldName` without quotes, a
  `Target` in double quotes, a `Target` as a full URL, an
  unknown column, a column that is not a rollup column, a secured rollup column, a `Target` of `new_crgelastic`, POST.
  ExecuteCosmosSqlQuery: an unknown parameter, a parameter given twice, no `QueryText`, no `EntityLogicalName`, an alias
  given twice in the query string, an alias without a value, an inline string without quotes or with an unescaped quote,
  an alias with an unescaped quote,
  `PartitionId` null, `PageSize` not a number, 0, -1, 100000 and past Int64, a `PagingCookie` that is not a cookie,
  `QueryText` that does not parse and empty, an unknown table, a table that is not elastic, and `QueryParameters` valid,
  not JSON, without `Values`, with more `Keys` than `Values`, with a key that is not a string, with a value without a
  `Type`, of an unsupported type, with a value not of its type, with a key given twice, with keys that differ in case, with
  a key without `@`, without the key the query uses. PublishDuplicateRule: a rule that is published, that does not exist,
  an entity set that is not `duplicaterules`, an unknown entity set, a malformed key, no key, a body with a parameter, a
  body that is not JSON, unbound. UnpublishDuplicateRule: a rule that is not published, that does not exist, no
  `DuplicateRuleId`, no body, `DuplicateRuleId` null, not a GUID, a number, an unknown parameter, bound.
  RetrieveDuplicates: inline, an unknown parameter, a parameter given twice, no `BusinessEntity`, no
  `MatchingEntityName`, `PagingInfo` null, `BusinessEntity` null, an alias without a value, a `BusinessEntity` without
  `@odata.type`, of an unknown table, that is not JSON, whose key does not exist, with an unknown column, a
  `MatchingEntityName` without quotes, unknown, without duplicate detection, without a published rule, a `PagingInfo` that
  is not JSON, with `Count` 0, with `PageNumber` 0, with an unknown property. BulkDetectDuplicates: an unknown parameter,
  no `Query`, `Query` null, a `QueryExpression` with `ColumnSet`, a `Query` without `@odata.type`, of an unknown type, a
  `QueryExpression` of an unknown table and of a table without duplicate detection, a `FetchExpression` that is not
  FetchXML, a `FetchExpression` without `Query`, `SendEmailNotification` true, a `RecurrencePattern`, `JobName` a number, no `JobName`, a `TemplateId` that is
  not a GUID, `ToRecipients` of strings that are not GUIDs and not an array, a `RecurrenceStartTime` that is not a date, a
  body that is not JSON, an empty body. Each case as the administrator, a member with the privileges, a member without the
  privileges and the non-member (`=== as … ===`), on a rollup row, a `new_crgelastic` row and rules made again for each
  caller, then the queued jobs, the rollup row and the rules after the caller's cases.
- **batch**: each route alone in a change set, each POST route (PublishDuplicateRule, UnpublishDuplicateRule,
  BulkDetectDuplicates) in a change set followed by a POST with an invalid value, and each route as a batch request
  outside a change set: the batch answer, and the rule a duplicate rule route acts on; then the queued jobs and the rollup
  row.
- **organization service**: through the organization service's SDK member, the six messages under the migration lock
  (`=== under the migration lock ===`), then the same and CalculateRollupField of a `new_crgelastic` row in an open change
  set (`=== in a change set ===`); each outcome on one line, then the rollup row, the rules and the queued jobs (the change
  set is not committed).

`answers.txt`, as the administrator and as the member with the privileges:

- **rollup**: CalculateRollupField of `new_ordercount`, `new_ordertotal`, `new_ordermoney`, `new_treebudget` and
  `new_securetotal`, then the row read back.
- **elastic query**: each column type, the first page (`PageSize` 2) and the last page with its cookie, an empty result,
  a `VALUE` projection and `COUNT`.
- **duplicate detection**: PublishDuplicateRule (the rule before and after its job ran), RetrieveDuplicates with a next
  page (`PagingInfo` `Count` 2 of three matches), the last page and a `BusinessEntity` without its key,
  BulkDetectDuplicates, UnpublishDuplicateRule (the rule after it).

## Findings

- **The requests as the routes build them.** CalculateRollupField is a `CalculateRollupFieldRequest` whose
  `request.Parameters` holds `Target` (`EntityReference`), then `FieldName` (`String`), in that order whatever the order
  of the initializer (both null until set). The five others are plain `OrganizationRequest`s filled in the order of the
  URL or the body, a parameter given as `null` left out: ExecuteCosmosSqlQuery `QueryText`, `EntityLogicalName`,
  `PagingCookie`, `PartitionId` (`String`), `PageSize` (`Int64`), `QueryParameters` (`ParameterCollection` in `Keys`
  order, values `String`, `Int32`, `Int64`, `Double`, `Decimal`, `Boolean`); PublishDuplicateRule and
  UnpublishDuplicateRule `DuplicateRuleId` (`Guid`); RetrieveDuplicates `BusinessEntity` (`Entity`, its key also as a
  column when given), `MatchingEntityName` (`String`), `PagingInfo` (`PagingInfo`); BulkDetectDuplicates `Query`
  (`QueryExpression` or `FetchExpression`), `JobName`, `RecurrencePattern` (`String`), `SendEmailNotification`
  (`Boolean`), `TemplateId` (`Guid`), `ToRecipients`, `CCRecipients` (`Guid[]`; `activityparty` objects are read and
  discarded), `RecurrenceStartTime` (`DateTime`, UTC).
- **The request type a step does not see.** CalculateRollupField and ExecuteCosmosSqlQuery run through the pipeline's
  model entry with a model request and through the SDK member gave the same dumps at 10, 20 and 40, webhook body and
  queued context; PublishDuplicateRule and BulkDetectDuplicates gave the same queued job, and RetrieveDuplicates and
  UnpublishDuplicateRule the same outcome; only the response type differs.
- **The model answers.** CalculateRollupField `Entity` (`Record`: the rollup value, `_date` as `DateTime`, `_state` as
  `Int32`, and `_base` for Currency); ExecuteCosmosSqlQuery `Result` (`Record` `expando`: `HasMore` `Boolean`, `Result` and
  `PagingCookie` `String`); PublishDuplicateRule and BulkDetectDuplicates `JobId` (`Guid`); RetrieveDuplicates
  `DuplicateCollection` (`RecordCollection`); UnpublishDuplicateRule none. An output a step at 40 sets shows in the model
  answer as set (a string stays a string).
- **The routes in a `$batch`.** In a change set, `GET` is refused with 400 ("A GET request is not allowed in a change
  set.") and each POST route with 400 ("… cannot run in a change set: only record writes, $ref and actions can."); outside
  a change set each runs.
- **Arrangement limits.** The secured column of the duplicate rows is the text column `new_secret`. A table holds at most
  five published duplicate rules.
- **Class time**: about 14 s of test time on SQL Server when the class runs alone (`Faults_are_todays` 11 s,
  `Steps_are_todays` 1.4 s, `Contexts_are_todays` 1.3 s, `Answers_are_todays` 0.8 s); about 10.5 s on PostgreSQL. No case
  uses an own database.

## Divergences

The outcome on today's code (each caller's outcome is in `faults.txt`):

- **`QueryParameters` with a key given twice.** ExecuteCosmosSqlQuery answers 500 with the generic text ("An unexpected
  error occurred.") (`faults.txt`, section `http`) (#440).
- **`QueryParameters` keys.** Two keys that differ only in case are both kept, and a key without `@` is accepted
  (`faults.txt`, section `http`) (#441).
- **`@odata.count` of RetrieveDuplicates.** The answer holds `"@odata.count":0` whatever the number of matches it lists
  (`contexts.txt`, `answers.txt`) (#440).
- **The migration lock.** Under the migration lock, ExecuteCosmosSqlQuery is refused with 503 like CalculateRollupField and
  the three duplicate detection messages that write, while RetrieveDuplicates runs (`faults.txt`, section `organization
  service`).
- **The fallback text of a rollup answer.** A column value a step at 40 puts in the answered row is written by its .NET
  type's text when it is not a primitive, a choice, a choice collection or a Currency value: a lookup as
  `"Microsoft.Xrm.Sdk.EntityReference"`, an aliased value as `"Microsoft.Xrm.Sdk.AliasedValue"`, a collection or an array
  by its type name (`steps.txt`, section `outputs at 40`).
- **An `expando` result that is not a JSON array, and a result that is not an `expando`.** ExecuteCosmosSqlQuery answers
  500 with the generic text; a row that is not a JSON object is written as an empty `expando` (`steps.txt`).
- **Republishing and unpublishing.** PublishDuplicateRule of a published rule is accepted and queues a job;
  UnpublishDuplicateRule of a rule that is not published answers 204 (`faults.txt`).
- **Paging of RetrieveDuplicates.** A `PagingInfo` with `Count` 0 or `PageNumber` 0 is accepted (`faults.txt`).
- **`SELECT VALUE`.** ExecuteCosmosSqlQuery refuses `SELECT VALUE` (and so `COUNT`) with 400 ("… SELECT VALUE is not
  supported by xrmverse.") (`answers.txt`).
