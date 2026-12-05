# Web API custom API golden dumps (S.2f6c3b)

What `tests/Xrmd.Integration.Tests/WebApiCustomApiProbeTests.cs` saw of the Web API's custom API and activated action
operations (`POST {name}`, `GET {name}(…)`, bound to a record `POST {set}({id})/Microsoft.Dynamics.CRM.{name}` and to a
collection `POST {set}/Microsoft.Dynamics.CRM.{name}`, and their `GET` twins): what a step, a webhook and a queued job see of
the requests the routes send, what a step that changes an input or an output does to the stored rows and the answer, which
outcome each input gets, and what each route answers. They were captured on the code before those routes send their
requests through the organization service's model door (plan S.2f6c3b, Task 1). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once
and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- custom APIs of its own, created through the SDK as the administrator (`CustomApiTestSolution.CreateAsync`), with the main
  operation `Xrmd.TestPlugins.CustomApiEchoPlugin` (it copies each request parameter `X` to the response property `XOut` and
  writes what it saw of its context to `Context`) unless named otherwise:
  - `xt_f6c3b_global` (an action: `Text`, String, required, in; `TextOut` and `Context` out) and `xt_f6c3b_globalget` (the
    same as a function);
  - `xt_f6c3b_bound` and `xt_f6c3b_boundget`, bound to one `account`; `xt_f6c3b_elastic` and `xt_f6c3b_elasticget`, bound
    to one `new_crgelastic` row; `xt_f6c3b_many` and `xt_f6c3b_manyget`, bound to the `account` collection;
  - `xt_f6c3b_all` and `xt_f6c3b_allget`: one request parameter of each of the thirteen types (`Bool`, `Date`, `Dec`, `Ent`,
    `Ents`, `Ref`, `Flt`, `Int`, `Cash`, `Pick`, `Text` required, `Texts`, `Id`) and one response property of each
    (`BoolOut` … `IdOut`), plus `Context`;
  - `xt_f6c3b_entity` (a single Entity response property `EntOut`, no `logicalentityname`), `xt_f6c3b_entityuntyped` (its
    `EntOut` of `account`), `xt_f6c3b_entities` (a single EntityCollection response property `EntsOut`) and `xt_f6c3b_refs`
    (`Ref`, and `RefAcc` of `account`, in; `RefOut` out, and `RefAccOut` of `account`, which `Answers_are_todays` adds);
  - `xt_f6c3b_none` and `xt_f6c3b_noneget` (no main operation, no response property), `xt_f6c3b_tag` (it declares a
    parameter named `tag`), `xt_f6c3b_priv` (an execute privilege, `prvReadContact`) and `xt_f6c3b_deleted` (removed after
    its first call);
- two activated actions of its own, as `ActionWebApiTests` makes them: `new_f6c3bEcho`, the action-echo of the workflow
  fixtures (global: `InText` required, `Customer` optional, `OutText` out; its step creates a `task` whose subject is
  `InText`), and `new_f6c3bRecalc`, the export's Recalculate (bound to `xrmv_order`: `Increment` Decimal in, `Total`
  Decimal out; it adds `Increment` to the order's `xrmv_amount`);
- rows of `account`, of `new_crgelastic` (`kit.EnsureElasticTableAsync`, made if missing, kept) and of `xrmv_order`
  (`TestEntities.EnsureOrderAsync`, an order of `xrmv_amount` 10);
- users made in SQL with fixed ids and object ids, each with a role of its own: a member with the privileges (Global
  create, read, write, append and append to on `account`, `new_crgelastic` and `xrmv_order`; Global
  `prvCreateActivity`, `prvReadActivity`, `prvReadAsyncOperation` and `prvReadContact`) and a member without the privileges (Basic
  `prvReadAccount`); and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- the test plug-ins `ContextDumpPlugin` and `BridgeProbePlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`).
  `BridgeProbePlugin` gained value kinds for this item, additive only: `int`, `decimal`, `double`, `datetime`
  (ISO 8601, read as UTC), `money`, `option`, `reference:{table},{guid}`, `records:{table},{guid},{column kind},…` (an
  `EntityCollection` of one row whose `EntityName` is the table) and `strings:{a},{b}` (a `string[]`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit;
  for the model door, `TestServices.NewOrganizationService` as the administrator.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}`: contexts 5000 to 5299, steps 5300 to 5499, faults 5500 to 5999,
answers 6000 to 6199, the routes' door names 6200 to 6249; the door tests 7000 to 8999. The value of the `Guid`
parameters is `d0d0d0d0-0000-4000-8000-0000f6c3b0b0`, outside these ranges (`{a:a Guid value}`).

**Cleanup.** Before each test, the class removes by id what a stopped run may have left: the APIs named `xt_f6c3b…` and
`xt_CloneAsPatch` (their request parameters and response properties first), the actions, rows, users and roles in the
test's fixed-id range, and the tasks the action-echo created (subject starting with `f6c3b`); `Contexts_are_todays` also
removes its webhook endpoint. In a `finally`, each step in a `try`/`finally` of its own, by id: the steps of the test (by
the ids their registration returned) and the plug-in types it registered, then the step registry is invalidated; the webhook endpoint,
its steps and its secret; the tasks; each API (its request parameters and response properties first, each by id), then the
custom API registry is invalidated; each action (deactivated, then deleted, then its leftover `sdkmessage` and
`sdkmessagefilter` by the message's id), then the workflow registry is invalidated; the rows; the users and roles with
their role assignments and role privileges; the `pb_pipe2log` rows and the `asyncoperation` rows that were not there before
the test (the ids read before, deleted one by one). The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

Ids are written by role (`kit.Name`, `GuardKit.Normalize`): `{a:account}`, `{a:other account}`, `{a:customapi
xt_f6c3b_all}`, `{a:sdkmessage xt_f6c3b_all}`, `{a:sdkmessagefilter xt_f6c3b_bound of account}`… by what they are; `{user}`,
`{businessunit}`, `{organization}`, `{empty}` for the kit's own; every other id numbered `{idN}` in first-seen order (a
correlation id, an operation id, the boundary of a batch answer). The base URL is `{base}`; an ISO date of 2024 or later
`{date}`; an etag `W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context; a row
version `{rowversion}`; a custom table's object type code in a fault text `OTC={otc}`; the list of the organization's
publisher prefixes in a fault text `{prefixes}` (other tests add publishers to the shared organization). The queued jobs of
a case are sorted by their normalised text (`WebApiFileProbeTests.JobsAsync`).

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets among `OData-Version`,
`Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). Then what the case reads behind it:
`dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, `queued jobs: N`
with each job's message, operation type, state and stored context, `stored order …:` the order's `xrmv_amount` read back
in SQL, and `tasks:` the subjects of the tasks the action-echo created. In `contexts.txt` the test asks for distinct ranks within a
stage (dumps 1, webhook 3, asynchronous dump 5; the table-filtered dump 2 and webhook 4), so the order of the dumps is
fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees. Sections `registrations`, `global`, `entity-bound`, `collection-bound`, `every type`, `activated actions`. |
| `steps.txt` | `Steps_are_todays` | What a step that changes an input or an output does. Sections `inputs at 20`, `outputs at 40`, `the caller's request after the call`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`, `names`. |
| `answers.txt` | `Answers_are_todays` | What each route answers, as the administrator and as the member with the privileges. |

### What each case reads

`contexts.txt`: the test asks to register `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at 40 and
an asynchronous `ContextDumpPlugin` step at 40 on the message of each of the ten APIs `xt_f6c3b_global` to
`xt_f6c3b_allget` and of the two actions, and a `ContextDumpPlugin` step and a webhook step at 40 on each bound message with
its table (`account`, `new_crgelastic`, `xrmv_order`); section `registrations` gives the outcome of each request.

- **registrations**: one line per requested step: the outcome of its registration.
- **global**: the action, the action with the namespace, the function with an inline value, with an alias and with the
  namespace.
- **entity-bound**: the action and the function bound to an `account` and to a `new_crgelastic` row.
- **collection-bound**: the action and the function bound to the `account` collection.
- **every type**: a value of each type and `?tag=`; only the required parameter; the required parameter given `null`;
  undeclared parameters (a string and an object); the function with inline values (quoted strings, bare numbers, a bare
  GUID and a bare date) and the records and arrays as aliases.
- **activated actions**: the action-echo, the action-echo with `Customer`, Recalculate bound to an order (then the tasks
  and the order read back).

`steps.txt`: per case the outcome of the step's registration, the request and the answer, the queued jobs and the rows read back.

- **inputs at 20**: a `BridgeProbePlugin` step at 20 that sets `Text` of `xt_f6c3b_global`, `Ref` and `Ent` of
  `xt_f6c3b_all`, `InText` of the action-echo and `Increment` of Recalculate.
- **outputs at 40**: a step at 40 that sets `EntOut` of `xt_f6c3b_entity` to a row of `account`, to a row of `account` with
  a column `account` does not have, to a row of a table that does not exist holding a lookup, a choice collection, an
  aliased value and typed arrays, to a string and to null; `EntsOut` of `xt_f6c3b_entities` to a collection of `account`,
  to a collection of a table that does not exist, to a single row and to null; each response property of `xt_f6c3b_all`
  to a value of its type, `RefOut` and `EntOut` to a table that does not exist, and `IntOut` to a string and to an
  `Int64`; `OutText` of the action-echo and `Total` of Recalculate.
- **the caller's request after the call**: the input steps at 20 again, the request sent through the organization
  service's SDK member, and the caller's request written before and after the call.

`faults.txt`:

- **http**: for each route the valid request and the inputs that differ by one: each operation form; an API with an
  execute privilege; the two actions, Recalculate without `Increment`, an undeclared parameter of the action-echo; for
  `xt_f6c3b_all` a value of the wrong JSON kind for each type, GUIDs in braces and without hyphens, dates without a zone,
  date-only and invalid, an Entity of an unknown table, without `@odata.type`, with an unknown column, EntityCollections
  that are objects or hold null, references in each accepted and refused form, an IEEE754 string for Decimal and Money
  without and with `IEEE754Compatible=true`; an Entity of another table and without `@odata.type` against a typed
  parameter; the required parameter null and left out; an undeclared parameter; two parameters that differ in case; a body
  that is not JSON and an empty body; the function forms (a parameter given twice, parameters that differ in case, a pair
  without a value, an alias the query lacks, an alias given twice in the query, an unquoted string, bare and quoted GUIDs,
  a bare date without a zone, null for an optional and for the required parameter, no parameter list, an empty one, a
  `Target` in the list); a `Target` in the body; `tag` in the body, in the query, twice, and for an API that declares
  `tag`; the wrong HTTP method; an action with a parameter list; the APIs without response properties; unknown names,
  other casings, a global API bound, bound APIs called globally, on another set, without the namespace, on the key-less
  set, on a row that does not exist, with a malformed key, on an unknown set, a navigation property in place of the
  operation. Each case as the administrator, a member with the privileges, a member without the privileges and the
  non-member (`=== as … ===`), on rows made again for each caller, then the queued jobs, the order and the tasks after the
  caller's cases.
- **batch**: each operation form, the action-echo, Recalculate and an unknown name alone in a change set and as a batch
  request outside a change set; the action-echo and Recalculate in a change set followed by a POST that fails: the batch
  answer, the order and the tasks after each.
- **organization service**: through the organization service's SDK member, each API and action under the migration lock
  (`=== under the migration lock ===`), then the same and `xt_f6c3b_elastic` of a `new_crgelastic` row in an open change set
  (`=== in a change set ===`); each outcome on one line, then the order, the tasks and the queued jobs (the change set is
  not committed).
- **names**: a catalog name in another casing (an API and an action), a name no entry has, `WhoAmI`, the names
  `CloneAsPatch`, `CloneAsSolution`, `LocalTimeFromUtcTime`, `UtcTimeFromLocalTime` and `xt_CloneAsPatch` (first the
  outcome of creating a custom API of that name), and an API removed after one call: through the SDK member, the model door
  and (where the name can be a route segment) the Web API.

`answers.txt`, as the administrator and as the member with the privileges: the 204 of an action without response
properties; the single Entity property (typed, of `account`, unset); the single EntityCollection property (set, unset);
the `{name}Response` of `xt_f6c3b_all` with a value of each type and with each property unset, through the action and the
function; references with and without `@odata.type`; the outputs of the activated actions, with the rows read back.

## Findings

- **The requests as the routes build them.** Each route sends a plain `OrganizationRequest` named by the catalog entry's
  unique name (an activated action as the custom API it stands for), whose `request.Parameters` holds the parameters in the
  order of the body or of the parameter list (aliases resolved), then `tag` when the query gives it, then `Target` last for
  a bound call. The value types: Boolean `Boolean`, DateTime `DateTime` (UTC), Decimal `Decimal`, Entity `Entity` (its key
  also as its `Id`), EntityCollection `EntityCollection` (its `EntityName` the table of its records when they are all of one
  table, else null: null for the body's account and contact, `account` for the alias's one account), EntityReference `EntityReference`, Float `Double`, Integer `Int32`, Money `Money`, Picklist `OptionSetValue`,
  String `String`, StringArray `String[]`, Guid `Guid`. A model value made from each of them with `SdkRecords.ValueToModel`
  and turned back with `SdkRecords.ValueToSdk` is written the same (`CoreDump.RequestText`).
- **The request type a step does not see.** A global, an entity-bound and a collection-bound API, the action-echo and
  Recalculate run through the pipeline's model entry with a model request and through the SDK member gave the same dumps
  at 10, 20 and 40, webhook body, queued context and validator faults.
- **The model answers.** Through the pipeline's model entry the response holds `Boolean`, `DateTime`, `Decimal`, `Double`,
  `Int32`, `Guid`, `String` and `String[]` as they are, and `MoneyValue`, `ChoiceValue`, `Record`, `RecordCollection` and
  `RecordReference` for the SDK record and value types. An output a step at 40 sets, and an input a step at 20 sets, shows
  in the model answer as it does in the SDK member's.
- **Names.** A custom API name must start with an existing publisher's prefix and `_`, and an activated action's message
  is `{prefix}_{name}`. `CloneAsPatch`, `CloneAsSolution`, `LocalTimeFromUtcTime` and `UtcTimeFromLocalTime`, which the SDK
  member handles itself, have no `_`, so no catalog entry can have one of them as its name: creating a custom API of that
  name is refused for its prefix, while `xt_CloneAsPatch` is created (`faults.txt`, section `names`).
- **The routes in a `$batch`.** In a change set, an action runs and a function is refused with 400 ("A GET request is not
  allowed in a change set."); outside a change set each runs. An action in a change set followed by a POST that fails is
  rolled back with it.
- **`NotSupportedException`.** The model door's ("does not take … yet") and the pipeline's ("not supported yet") are both
  answered 500 with the generic text by the Web API's error middleware.
- **Class time**: about 10.6 s of test time on SQL Server in a Step 3 run (`Contexts_are_todays` 3.3 s,
  `Faults_are_todays` 3.1 s, `Steps_are_todays` 2.4 s, `Answers_are_todays` 1.8 s); about 8.3 s on PostgreSQL. No case
  uses an own database.

## Divergences

The outcome on today's code (each caller's outcome is in `faults.txt`):

- **Unset response properties.** The answer of `xt_f6c3b_all` without a step holds the .NET default of each value type
  that the main operation did not set: `BoolOut` false, `DateOut` `0001-01-01T00:00:00Z`, `DecOut`, `FltOut` and `IntOut`
  0, `IdOut` the empty GUID; the record and choice properties are null (`answers.txt`, `steps.txt`).
- **A response property of another type.** A step at 40 that sets a response property to a value of another type (a string
  for an Entity, an Entity for an EntityCollection, a string or an `Int64` for an Integer) gets 500 with code `0x80040224`
  (`steps.txt`, section `outputs at 40`).
- **A row of a table that does not exist in an Entity output.** It is written with the `crmbaseentity` context, and its
  column values that are not primitives by their .NET type's text (`"Microsoft.Xrm.Sdk.EntityReference"`,
  `"Microsoft.Xrm.Sdk.AliasedValue"`, a collection or an array by its type name); a column the table does not have is
  written as it is (`steps.txt`, section `outputs at 40`).
- **A function alias given twice in the query.** The values are joined with a comma before the quotes are removed: `Text`
  becomes `a','b` (`faults.txt`, section `http`).
- **Another casing of a catalog name.** The Web API answers 404; through the organization service's SDK member the API or
  the action runs (`faults.txt`, section `names`).
- **The migration lock.** Under the migration lock every API and action through the SDK member is refused with 503,
  functions included (`faults.txt`, section `organization service`).
- **A step at 20 changes the caller's request.** After a call through the SDK member, the caller's `OrganizationRequest`
  holds the inputs a step at 20 set (`steps.txt`, section `the caller's request after the call`).
