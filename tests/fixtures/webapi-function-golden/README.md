# Web API function golden dumps (S.2f6c4b)

What `tests/Xrmd.Integration.Tests/WebApiFunctionProbeTests.cs` saw of the Web API's functions (`GET WhoAmI`,
`GET RetrieveCurrentOrganization(…)`, `GET systemusers({id})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges` with and
without `()`, `GET RetrieveAppComponents(…)`, `GET InitializeFrom(…)`, `GET LocalTimeFromUtcTime(…)`) and of the time zone
messages through the organization service's SDK member: what a step, a webhook and a queued job see of the organization
row that RetrieveCurrentOrganization reads, what each route answers, and which outcome each input gets. They were captured
on the code before those routes send their requests through the organization service's model door (plan S.2f6c4b,
Task 1). Later tasks keep these files byte-identical. The same write-if-missing rule applies as in the other golden
directories: a missing file is written once and the test fails, and an existing file is never rewritten. `.gitattributes`
turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- the probe's own tables, made once if missing and kept (`WebApiFunctionProbeTests.EnsureTablesAsync`):
  - `new_f6c4bsource`, user-owned: `new_name`, `new_text` (text), `new_whole` (whole number), `new_decimal` (decimal,
    precision 4), `new_float` (float, precision 3), `new_money` (Currency, precision 2), `new_choice` (choice: One, Two),
    `new_choices` (choices: Alpha, Beta, Gamma), `new_flag` (yes/no), `new_when` (date and time, user local), and the
    lookups `new_accountid` to `account`, `new_contactid` to `contact` and `new_teamid` to `team`;
  - `new_f6c4btarget`, user-owned: the same columns, the lookups `new_accountid` and `new_otherid` to `account`, the
    Customer column `new_customerid` (`account` or `contact`) and the lookup `new_sourceid` to `new_f6c4bsource`
    (relationship `new_f6c4bsource_new_f6c4btarget`);
  - the map from `new_f6c4bsource` to `new_f6c4btarget`: each column above to its namesake, `new_contactid` to
    `new_otherid` and `new_teamid` to `new_customerid`, written as the import writes them (as `Caller.Internal`), with the
    fixed ids 9000 to 9099, made once if missing and kept;
- users made in SQL with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`,
  `RoleAsync`), owner teams with members and a role of their own, and the non-member of `WebApiRecordProbeTests` (an Entra
  object id no `systemuser` holds). `Faults_are_todays` sends each `http` case as four callers: the administrator, a
  member with Global read on `organization`, `systemuser`, `appmodule`, `new_f6c4bsource` and `new_f6c4btarget`, a member
  with Basic read on `new_f6c4bsource` only, and the non-member. `Answers_are_todays` names the same first three callers
  (the member with Global read on `organization` only). `Contexts_are_todays` names a member with Global read on
  `organization`, a member with Basic read on `new_f6c4bsource`, a member without a role and the non-member; the two
  members with a role also hold Global create on `pb_pipe2log`;
- app modules (`f6c4b app`, a unique name per test) with components written as the import writes them (as
  `Caller.Internal`), each with a fixed id;
- an account, a contact and a team with fixed ids, which the full source rows point at;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to, and the
  test plug-in `ContextDumpPlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit.

The organization row itself is never written: its name is the fixture's `Test Org`.

Fixed ids are `d0d0d0d0-0000-4000-8000-000f6c4b{n:D4}` (the `f6c4b` range, used by no earlier probe): contexts 0000 to
0499, answers 0500 to 1499, faults 1500 to 2999; 3000 to 6999 and 7000 to 7499 are kept for the tests of Tasks 2 and 4;
the kept maps use 9000 to 9099.

**Cleanup.** Before each test, the class removes by id what a stopped run may have left in the test's fixed-id range: the
rows of `new_f6c4btarget` and `new_f6c4bsource`, the app module components and app modules, the team memberships, the
team role assignments, the accounts and contacts, and the users, teams and roles with their role assignments and role
privileges (`WebApiRelationProbeTests.ForgetPrincipalsAsync`); `Contexts_are_todays` also removes its webhook endpoint.
In a `finally`, each step in a `try`/`finally` of its own, by id: the steps the test registered (by the ids their
registration returned) and the plug-in types it registered, then the step registry is invalidated; the webhook endpoint,
its steps and its secret; the same kinds of rows as before the test, for the ids the test took; the `pb_pipe2log` rows
and the `asyncoperation` rows that were not there before the test (the ids read before, deleted one by one). The class
never calls `PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync`.

### Normalisation

The text is normalised as `WebApiComputeProbeTests.Normalize` does it. Ids are written by role (`kit.Name`,
`GuardKit.Normalize`): `{a:member}`, `{a:full source row}`, `{a:app component of type 1}`, `{a:account}`, `{a:base
currency}`, `{a:prvReadAccount}`… by what they are; `{user}`, `{businessunit}`, `{organization}`, `{empty}` for the kit's
own; every other id numbered `{idN}` in first-seen order (a privilege id the probe does not name, a correlation id, the
boundary of a batch answer). The base URL is `{base}`; an ISO date of 2024 or later `{date}`; an etag `W/"{etag}"`;
`versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context. The time zone cases therefore use
dates of 2023, which the normalisation keeps. The queued jobs of a case are sorted by their normalised text
(`WebApiBulkProbeTests.OrderedJobsAsync`).

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets among `OData-Version`,
`Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). In `contexts.txt` each case is then
followed by `dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, and
`queued jobs: N` with each job's message, operation type, state and stored context. The steps of one stage have distinct
ranks (dumps 1, the steps of section `registrations` on the five messages 2, webhook 3, asynchronous dump 5), so their
order is fixed. An SDK outcome is one line: `OK`, the response's type and its results (sorted by key), or the fault as
`exception|code|status|message`.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees behind each route. Sections `registrations`, `RetrieveCurrentOrganization`, `the other routes`. |
| `answers.txt` | `Answers_are_todays` | What each route answers. Sections `WhoAmI`, `RetrieveCurrentOrganization`, `RetrieveUserPrivileges`, `RetrieveAppComponents`, `InitializeFrom`, `LocalTimeFromUtcTime`, `organization service`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |

### What each case reads

`contexts.txt`: the test attempts to register `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at
40 and an asynchronous `ContextDumpPlugin` step at 40 on Retrieve of `organization`, then a `ContextDumpPlugin` step at
40 on each of WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime.

- **registrations**: one line per attempted registration: its outcome.
- **RetrieveCurrentOrganization**: as the administrator, `AccessType` inline as the qualified literal, as an alias, a
  quoted name, a bare name, a number and a number as an alias; then the alias form as a member with the privileges, a
  member without them, a member without a role and the non-member. These cases separate the forms of `AccessType` and
  the caller.
- **the other routes**: each of WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents (an app without a component),
  InitializeFrom (`ValidForCreate`, a row with only a name) and LocalTimeFromUtcTime once, as the administrator.

`answers.txt`:

- **WhoAmI** and **RetrieveCurrentOrganization**: as the administrator, a member with the privileges and a member without
  them (the caller is the input they separate).
- **RetrieveUserPrivileges**: users with a role at each depth the reader produces (Basic, Local, Deep, Global on four
  account privileges), with no role, with a team role only, with an own role and a team role on one privilege, with two
  own roles on one privilege, and the member; the first two again without `()`.
- **RetrieveAppComponents**: an app without a component and an app with a table, a view, a business process flow, a
  chart, a form and a site map component; the id inline, quoted, as an alias, and as a quoted alias.
- **InitializeFrom**: a full source row with each `TargetFieldType` member (`All`, `ValidForCreate`, `ValidForUpdate`,
  `ValidForRead`) and with `SkipParentalRelationshipMapping` true and false; a partial row (some columns set, some null)
  and an empty row (a name only), the empty row also with `SkipParentalRelationshipMapping` true; `EntityMoniker` with a
  full URL and double-quoted, `TargetFieldType` as a quoted name, the parameters inline and in another order, and
  `TargetEntityName` in another casing. The full row's `new_contactid` (a contact) is mapped to `new_otherid` (a lookup to
  `account`), and its `new_teamid` (a team) to the Customer column `new_customerid`, which stands in for a lookup to a
  table without a navigation property (see Findings).
- **LocalTimeFromUtcTime**: the codes 0, 1 and 300 (both sides of the date line); Berlin (110), New York (35) and Sydney
  (255) at the second before and at a daylight-saving change in each direction; `UtcTime` with a positive offset, a
  negative offset, fractions of a second and no zone; the parameters as aliases, in another order and quoted.
- **organization service**: LocalTimeFromUtcTime and UtcTimeFromLocalTime through the SDK member for the same codes and
  instants, each with a `DateTime` of kind `Utc`, `Unspecified` and `Local` (a `Local` value holds the same instant or the
  same wall clock whatever the host's zone, so the line does not depend on it).

`faults.txt`:

- **http**: for each route the valid request and the inputs that differ from it by one. WhoAmI: with `()`, the name in
  another casing, with the namespace, with a query, POST. RetrieveCurrentOrganization: `AccessType` missing, no parameter
  list, an unknown parameter, `AccessType` given twice, the parameter in another casing, an unknown member, a member in
  another casing, the numbers 3 and -1, another enumeration, an alias the query lacks, an empty alias, the name in another
  casing. RetrieveUserPrivileges: without `()`, a user that does not exist (with and without `()`), a key that is not a
  GUID, a key in braces, no key, bound to another set, to an unknown set, the name in another casing, without the
  namespace, with a parameter, unbound. RetrieveAppComponents: an app that does not exist, `AppModuleId` missing, no
  parameter list, not a GUID, the empty GUID, in braces, double-quoted, an alias the query lacks, given twice, an unknown
  parameter, the parameter in another casing, the name in another casing. InitializeFrom: each parameter missing, no
  parameter, an unknown parameter, the parameter in another casing, `TargetEntityName`, `EntityMoniker` (a row that does
  not exist, then the row), `TargetFieldType` and `SkipParentalRelationshipMapping` (true, then false) given twice, an
  alias the query lacks; `EntityMoniker` of an unknown set, with a key that is not a GUID, without `@odata.id`, a string, of a row that
  does not exist; `TargetEntityName` unquoted, double-quoted, an unknown table, a table without a map, from the target to
  the source; `TargetFieldType` a number, a bare name, an unknown member, a member in another casing, of another
  enumeration; `SkipParentalRelationshipMapping` `TRUE`, `False`, `1`, empty; the name in another casing.
  LocalTimeFromUtcTime: an unknown code, a negative code, each parameter missing, no parameter, `TimeZoneCode` without a
  value, an unknown parameter, `TimeZoneCode` given twice, `UtcTime` given twice, the parameter in another casing, `TimeZoneCode` not an
  integer, `UtcTime` a date without time, not a date, an alias the query lacks, the name in another casing; and
  `UtcTimeFromLocalTime(…)`. Each case as the four callers (`=== as … ===`).
- **batch**: each route alone in a `$batch` change set and as a batch request outside a change set (RetrieveUserPrivileges
  with and without `()`).
- **organization service**: through the organization service's SDK member, WhoAmI, the organization row read by
  `RetrieveAsync`, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime under the
  migration lock (`=== under the migration lock ===`) and in an open change set (`=== in a change set ===`, not
  committed); then LocalTimeFromUtcTime and UtcTimeFromLocalTime (`=== the time zone messages ===`) valid, with an
  unknown code, each parameter missing, no parameter, each parameter null, `TimeZoneCode` a `long` and a string, the time
  a `DateTimeOffset`, a string and a `long`, an unknown parameter, and the name in lower case; then the queued jobs.

## Findings

- **The requests as the routes build them.** WhoAmI is a `WhoAmIRequest` with no parameter. RetrieveCurrentOrganization
  reads the organization row with the SDK member `RetrieveAsync` (`Target` an `EntityReference` to `organization`,
  `ColumnSet` with `name`). RetrieveUserPrivileges is a `RetrieveUserPrivilegesRequest` with `UserId` (`Guid`), and
  RetrieveAppComponents a `RetrieveAppComponentsRequest` with `AppModuleId` (`Guid`). InitializeFrom is an
  `InitializeFromRequest` holding `EntityMoniker` (`EntityReference`), `TargetEntityName` (`String`), `TargetFieldType`
  (the SDK `TargetFieldType`), then `SkipParentalRelationshipMapping` (`Boolean`) only when the URL gives it, in that order
  whatever the order of the URL. LocalTimeFromUtcTime is an `OrganizationRequest` named `LocalTimeFromUtcTime` holding
  `TimeZoneCode` (`Int32`) then `UtcTime` (`DateTime`, kind `Utc`, an offset applied). Read into the model, each holds the
  same names in the same order: `RecordReference` and `ColumnSelection` for the SDK reference and column set, the `Guid`,
  `String`, `Boolean`, `Int32` and `DateTime` values unchanged, and the SDK `TargetFieldType` value as it is.
- **The organization row through the model door.** The organization row read as a model `Retrieve` and through
  `RetrieveAsync` gave the same answers, faults and contexts (the dumps at 10, 20 and 40, the webhook body and the queued
  context) for each caller, with and without steps, under the migration lock and in a change set: the same checks and the
  same run as the SDK edge. The caller's model request still holds a `RecordReference` and a `ColumnSelection` after the
  call.
- **InitializeFrom's `TargetFieldType`.** The request `InitializeFrom.Parameters` builds is the same for the SDK
  `TargetFieldType` and the Core `InitializeFrom.TargetFieldType`, and the model request with either and the SDK request
  gave the same answers and faults, for each member with `SkipParentalRelationshipMapping` absent, true and false.
- **The model answers.** WhoAmI `UserId`, `BusinessUnitId`, `OrganizationId` (`Guid`); RetrieveUserPrivileges
  `RolePrivileges` (`PrivilegeGrant[]`); RetrieveAppComponents `AppComponents` (`RecordCollection`); InitializeFrom
  `Entity` (`Record`, its values `String`, `Int32`, `Decimal`, `Double`, `MoneyValue`, `ChoiceValue`, `ChoiceValues`,
  `Boolean`, `DateTime` of kind `Utc` and `RecordReference` with its name); LocalTimeFromUtcTime `LocalTime` (`DateTime`,
  kind `Unspecified`) and UtcTimeFromLocalTime `UtcTime` (`DateTime`, kind `Utc`).
- **The texts of the model values.** `PrivilegeScope` and the SDK's `PrivilegeDepth` give the same text for 0 to 4
  (`Basic`, `Local`, `Deep`, `Global`, `RecordFilter`) and for a value neither names (`9`); a privilege name that is null,
  empty or set is kept and written as it is. The model row's JSON and the SDK row's JSON are the same for a string (empty
  included), `Int32`, `Int64`, `Decimal` (trailing zeros included), `Double`, `Boolean`, `Guid`, `DateTime` of each kind,
  a choice, choices (none included), money, bytes and a reference.
- **The time zone messages read into the model.** Each parameter keeps its CLR type and each `DateTime` its kind (`Int32`,
  `Int64`, `String`, null, `DateTimeOffset`, a string time and a `long` time included).
- **The routes in a `$batch`.** In a change set, each route is refused with 400 ("A GET request is not allowed in a change
  set."); outside a change set each route runs.
- **The organization service.** Under the migration lock and in an open change set, WhoAmI, the organization row read,
  RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime run.
- **Cases that cannot be built as described.** An organization name with punctuation: the organization row is never
  written by the probe, so its name is the one the fixture seeds (`Test Org`). A lookup on the target to a table without a
  navigation property: no such table exists, because every lookup gets a navigation property; the branch that leaves out
  a mapped reference it cannot write is reached instead through the map from `new_teamid` (a team) to the Customer column
  `new_customerid` (`answers.txt`, section `InitializeFrom`).
- **Class time**: about 13 s of test time on SQL Server when the class runs alone (`Contexts_are_todays` 8 s,
  `Faults_are_todays` 4 s, `Answers_are_todays` 1 to 2 s); about 9 s on PostgreSQL. No case uses an own database.

## Divergences

The outcome on today's code:

- **WhoAmI with `()` and POST.** `GET WhoAmI()` and `POST WhoAmI` answer 404 ("Resource not found for the segment
  'WhoAmI'."), while `GET WhoAmI` with a query runs (`faults.txt`, section `http`).
- **UtcTimeFromLocalTime.** The Web API has no route for it: `GET UtcTimeFromLocalTime(…)` answers 404; the message runs
  through the SDK member (`faults.txt`, sections `http` and `organization service`).
- **Names in another casing.** Every route in lower case runs as the canonical name (`faults.txt`, section `http`), while
  LocalTimeFromUtcTime and UtcTimeFromLocalTime in lower case through the SDK member fail with `NotSupportedException`
  ("Request '…' is not supported yet.") rather than a fault (`faults.txt`, section `organization service`).
- **A parameter given twice.** InitializeFrom's `EntityMoniker`, `TargetEntityName`, `TargetFieldType` and
  `SkipParentalRelationshipMapping` given twice run with the last value, while `AccessType`, `AppModuleId`,
  `TimeZoneCode` and `UtcTime` given twice answer 400 (`faults.txt`, section `http`).
- **Keys in braces.** `AppModuleId` in braces runs, while a `systemusers` key in braces answers 400 (`faults.txt`, section
  `http`).
- **The empty GUID.** `AppModuleId` the empty GUID answers 400 "Invalid AppModuleId '…': a GUID is expected."
  (`faults.txt`, section `http`).
- **The forms of the enumerations.** `AccessType` runs as the qualified literal, a quoted name, a bare name and a number
  (`contexts.txt`); `TargetFieldType` runs as the qualified literal and a quoted name, and a bare name or a number answers
  400 (`answers.txt`, `faults.txt`, section `http`).
- **An empty parameter list.** RetrieveCurrentOrganization, RetrieveAppComponents, InitializeFrom and
  LocalTimeFromUtcTime with an empty parameter list answer 404, while one required parameter missing among others answers
  400 (`faults.txt`, section `http`).
- **LocalTimeFromUtcTime's answer.** `LocalTime` is written with a `Z` suffix although it is a local time; fractions of a
  second are dropped; a `UtcTime` without a zone is read as UTC and one with an offset is converted to UTC
  (`answers.txt`).
- **The time zone messages through the SDK member.** An unknown parameter is ignored; a `TimeZoneCode` of another integer
  type or a string, and a time that is a `DateTimeOffset`, a string or a `long`, answer 400 "Required parameter … is
  missing or invalid." (`faults.txt`, section `organization service`).
- **InitializeFrom's lookups.** A map from a lookup to `contact` into a lookup to `account` writes the contact reference
  as `new_otherid@odata.bind` to `contacts(…)`; a map from a lookup to `team` into a Customer column writes nothing for it
  (`answers.txt`, section `InitializeFrom`).
