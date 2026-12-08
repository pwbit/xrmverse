# Web API option value golden dumps (S.2f6c5b2)

What `tests/Xrmd.Integration.Tests/WebApiOptionValueProbeTests.cs` saw of two Web API operations (`POST InsertOptionValue` and
`UpdateOptionValue`) and of the same messages through the organization service's SDK member and through
`MetadataOperations.ExecuteAsync(OrganizationRequest, …)`: what each operation answers, which outcome each input gets, what each
case leaves in the option set or column it targets (as the Web API reads it back), the `solutioncomponent` rows and layers of the
probe's components, and the model objects the metadata store is handed. They were captured on the code before those routes send
their requests through the organization service's model door (plan S.2f6c5b2). Later tasks keep these files byte-identical. The
same write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an
existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an organization
of its own or imports a solution. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)` or `=== as … ===`). Each test makes, with fixed ids or a fixed name:

- the probe's own table `new_f6c5b2opt`, user-owned, made once if missing and kept, with the String column `new_f6c5b2text` (kept
  with it). Its `statecode` and `statuscode` columns are the ones every user-owned table carries;
- per test, the global choice `new_f6c5b2choice` (`CreateOptionSet`) and on the table the local Picklist `new_f6c5b2pick`, the
  MultiSelectPicklist `new_f6c5b2multi` and the Boolean `new_f6c5b2flag` (`CreateAttribute`). Each choice starts with the same two
  options: `100000000` labelled "One" (1033) and "Un" (1036), and `100000001` labelled "Two" with the description "Second" and the
  colour `#00FF00`;
- the unmanaged solution `f6c5b2solution` under the publisher `testpublisherpb` (`TestPublishers.All`);
- for the managed layer cases, a `Managed` layer (`LayerKind.Managed`) of the probe's own on the global choice or the Picklist,
  written through the `ComponentLayerStore` (`IsCustomizable` 1 or 0 in the layer's XML), owned by a solution id named
  `managed layer owner`; the probe runs no import;
- users made in SQL with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`, `RoleAsync`):
  `f6c5b2 customizer`, `f6c5b2 choices` and `f6c5b2 reader` (the privileges each role holds are in the test source), and the
  non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds). `Faults_are_todays` sends each `http` case as
  the five callers; `Answers_are_todays` names the administrator and the three members;
- for the migration lock, an organization service of the administrator holding a `MigrationLock` instance of its own with a run
  set (`WebApiFileProbeTests.LockedService`), so the shared organization is never locked; for the change set,
  `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit; for the caller's session of
  `MetadataOperations`, a connection and transaction of the test's own, committed or rolled back by the test;
- for `store-calls.txt`, a `MetadataOperations` built on the shared organization's metadata store wrapped in `StoreCallRecorder`
  (a `DispatchProxy` that writes each `UpdateOptionSetAsync` and `UpdateAttributeAsync` call, then hands it on unchanged).

The kept `statuscode` of the probe's table is a target of the update cases only. Its definition is read in SQL before the cases and
written back after them (then the metadata cache is reloaded and the `Default` row the cases leave for it is removed), because an
update through the service cannot remove a description and gives an option without one an empty description. The organization row
is never written.

Fixed ids are `d0d0d0d0-0000-4000-8000-00f6c5b2{n:D4}` (the `f6c5b2` range, used by no earlier probe): `Answers_are_todays` 0000
to 0299, `Rows_are_todays` 0300 to 0599, `Store_calls_are_todays` 0600 to 0999, `Faults_are_todays` 1000 to 2999. A test that runs
past its range fails.

**Cleanup.** Before each test, the class removes what a stopped run may have left in the test's fixed-id range and by the probe's
names, and in a `finally` what the test took, each step in a `try`/`finally` of its own: the `solutioncomponent` rows of the probe's
solution and of the probe's components outside `Default` (in SQL), the solution (in SQL, by id), the layers of the probe's components
(in SQL), the Picklist, the MultiSelectPicklist and the Boolean (`DeleteAttribute`, by name, when they exist), the global choice
(`DeleteOptionSet`, by name, when it exists), then the users and roles with their role assignments and role privileges
(`WebApiRelationProbeTests.ForgetPrincipalsAsync`). The table `new_f6c5b2opt` and `new_f6c5b2text` are kept.

### Normalisation

The text is normalised as `WebApiFileProbeTests.Normalize` does it. Ids are written by role (`kit.Name`): `{a:table}`,
`{a:choice}`, `{a:column new_f6c5b2pick}`, `{a:f6c5b2solution}`, `{a:Default}`, `{a:Active}`… by what they are; every other id
numbered `{idN}` in first-seen order. The base URL is `{base}`.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`, the
content type, the body), then the answer (`< status`, the headers the route sets among `OData-Version`, `Content-Type`, `Location`,
`OData-EntityId` and `Preference-Applied`, then the body). An SDK or `MetadataOperations` outcome is one line: `OK`, the response's
type, its `ResponseName` and its results (sorted by key), or the fault as `exception|code|status|message`. A read-back line
(`read choice:`, `read column …:`) is the Web API's answer to `GlobalOptionSetDefinitions(Name='…')` or to
`EntityDefinitions(LogicalName='new_f6c5b2opt')/Attributes(LogicalName='…')/<cast>?$expand=OptionSet`. A rows dump (`  rows:`) lists
the `solutioncomponent` rows of the probe's components outside `Default`, one line `Default:` with the probe's components `Default`
holds (component and type), then the layers of the probe's components. A store call is a header line (`UpdateOptionSetAsync` or
`UpdateAttributeAsync`, the target, `replaceLabels`) and the model object handed, as indented `MetadataJson` JSON.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `answers.txt` | `Answers_are_todays` | What each operation answers. Sections `http` (per caller), `organization service` and `after the cases`. |
| `rows.txt` | `Rows_are_todays` | What each write leaves. Section `before the cases`, one section per target, then `after the cases`. |
| `store-calls.txt` | `Store_calls_are_todays` | The model objects the metadata store is handed, one section per target. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`, `other option value names`. |

### What each case reads

`answers.txt`:

- **http**, as the administrator and as each member: `InsertOptionValue` on the global choice, with `IEEE754Compatible=true`, with
  an instance annotation, with a `Label` carrying `@odata.type`, with every parameter, with the parameters in another order, on the
  Picklist and on the MultiSelectPicklist; `UpdateOptionValue` on the global choice, with `IEEE754Compatible=true`, with an instance
  annotation, with every parameter, with the colour cleared, on the Picklist, the MultiSelectPicklist and the kept `statuscode`.
- **organization service**, `=== ExecuteAsync(OrganizationRequest) ===`: the typed `InsertOptionValueRequest` and
  `UpdateOptionValueRequest`, the requests the schema tools build, plain requests, the names in other casings, then the messages as
  each member, each followed by the rows. `=== MetadataOperations.ExecuteAsync(OrganizationRequest, …) ===`: the messages with no
  session, a caller's session rolled back and one committed (each followed by the read-back and the rows), `Caller.Internal`, then
  as each member. `=== a managed layer of the probe's own ===`: the global choice and the Picklist under a layer with
  `IsCustomizable` 1 and then 0, through the SDK member, `MetadataOperations`, `Caller.Internal` and the Web API, each followed by
  the rows.
- **after the cases**: every component as the Web API reads it back.

`rows.txt`, as the administrator, on the global choice, the Picklist, the MultiSelectPicklist and (update only) the kept `statuscode`,
each case followed by the target read back and the rows: `InsertOptionValue` without `Value`, with `Value` 100000050, without `Value`
after the highest, with a value already used, with a `Description`, with a colour in upper case, in lower case and empty, with
`SolutionUniqueName`; `UpdateOptionValue` of the label with `MergeLabels` true (the second language kept), false (the second language
dropped), true with a second language added and without `MergeLabels`, of the description, of the colour, with the colour cleared
(`Color` null) and with `SolutionUniqueName`; then the colour set and cleared with `""` through the SDK member.

`store-calls.txt`: the cases of `rows.txt` through the SDK member of the recorded `MetadataOperations`, as the administrator with no
session: per case the outcome, then the store calls it made.

`faults.txt`:

- **http**, as each of the five callers (`=== as … ===`): for each operation the valid request and the inputs that differ from it by
  one: an unknown parameter; each parameter missing, null, of another JSON type, with an annotation (`Name@odata.type`), in another
  casing and given twice; then `Label` and `Description` bodies (no localized label, an empty label, lowercase keys, `{}`, an
  unknown language, two languages, `UserLocalizedLabel` only…), `ParentValues`, `ExternalValue`, `IsHidden`, colours, the targets
  (both a choice and a column, neither, a String, a Boolean, `statecode` and `statuscode` column, an unknown table, column, choice and
  value, a system table's choice as the members), an empty object, no body, a body that is not JSON and the name in another casing.
- **batch**: each operation alone in a `$batch` change set and as a batch request outside a change set.
- **organization service**: through the SDK member, the two messages under the migration lock and in an open change set (not
  committed); `=== the parameters ===`: each parameter missing, null, in another casing and of another CLR type, an unknown
  parameter, the typed requests as each other caller; `=== MetadataOperations ===`: the two messages in a session without a
  transaction.
- **other option value names**: `DeleteOptionValue`, `OrderOption`, `InsertStatusValue` and `UpdateStateValue` over the Web API and
  through the SDK member.

## Findings

- **The requests as the route builds them.** Each action reads the body in the body's order, instance annotations skipped:
  `OptionSetName`, `EntityLogicalName`, `AttributeLogicalName`, `SolutionUniqueName` and `ExternalValue` (`String`), `Value`
  (`Int32`), `Label` and `Description` (`Microsoft.Xrm.Sdk.Label`), `IsHidden` and `MergeLabels` (`Boolean`), `ParentValues`
  (`Int32[]`), `Color` (`String`). On `InsertOptionValue`, `Value` and `Color` null are left unset; on `UpdateOptionValue`, `Color`
  null is read as `""` and `Value` null answers 400 "must not be null".
- **The answers.** The SDK member and `MetadataOperations` answer `InsertOptionValueResponse` named `InsertOptionValue` with the
  result `NewOptionValue` (`Int32`) and `UpdateOptionValueResponse` named `UpdateOptionValue` with no result, for each casing of the
  name the cases send. The Web API answers 200 with `{ NewOptionValue }` for `InsertOptionValue` and 204 for `UpdateOptionValue`.
- **What the store is handed.** On a global choice, `UpdateOptionSetAsync` with an `OptionSetMetadata` carrying `Name` and the one
  option written (no `IsGlobal`, no `OptionSetType`); on a column, `UpdateAttributeAsync` with the column's metadata type
  (`PicklistAttributeMetadata`, `MultiSelectPicklistAttributeMetadata`, `StatusAttributeMetadata`), its `LogicalName`,
  `AttributeType`, `AttributeTypeName` and an `OptionSet` with `IsGlobal` false and the one option. The option carries `Value`,
  `Label` with its `UserLocalizedLabel`, `Description` when given, `Color` when given, `ExternalValue` `""` and `IsHidden` false; an
  update also carries an empty `Description` when none is given, and a status option its `State`. `replaceLabels` is false on
  `InsertOptionValue` and true on `UpdateOptionValue`.
- **Values.** An option added without `Value` takes the highest value plus one, never below 100000000.
- **Rows and layers.** No case adds a row outside `Default` unless it names `SolutionUniqueName`, which adds the target to
  `f6c5b2solution`; an update of the kept `statuscode` with `SolutionUniqueName` also adds a `Default` row for it. The writes leave
  `Active` layers on the probe's components only where a `Managed` layer of the probe's own lies under them; a write as
  `Caller.Internal` leaves none.
- **A caller's session.** Through `MetadataOperations` in a caller's session, the option is there when the test commits and absent
  when it rolls back.
- **No audit row.** The two messages write no `audit` row.
- **Cases that cannot be built as described.** A managed component through an import: the probe runs no import, so its managed
  layer is a `Managed` layer row of its own written through the `ComponentLayerStore` (see the arrangement).
- **Class time**: about 13 s of test time on SQL Server when the class runs alone (`Faults_are_todays` 9 s, `Answers_are_todays`
  1.4 s, `Rows_are_todays` 1.3 s, `Store_calls_are_todays` 0.9 s); about 10 s on PostgreSQL. No case uses an own database.

## Divergences

The outcome on today's code:

- **A body parameter given twice.** Every parameter given twice answers 400 "Invalid request body: An item with the same key has
  already been added. Key: … (Parameter 'key')" (`faults.txt`, section `http`).
- **Annotations.** An instance annotation is skipped; a property annotation (`Name@odata.type`) answers 400 "The parameter
  '…@odata.type' in the request payload is not a valid parameter for the operation …" (`answers.txt`, `faults.txt`).
- **A parameter name in another casing.** Over the Web API it answers 400 "The parameter '…' in the request payload is not a valid
  parameter for the operation …"; through the SDK member it is not read (an unknown parameter is ignored, and `mergelabels` in lower
  case leaves `MergeLabels` false) (`faults.txt`).
- **The SDK member's parameters.** A `Value` of another CLR type (`Int64`, `String`) on `InsertOptionValue` is ignored and the
  value is chosen as when it is missing; a `SolutionUniqueName` of another CLR type is ignored (`faults.txt`).
- **Labels.** `InsertOptionValue` accepts a `Label` with no localized label and adds an option with an empty label; lowercase
  `localizedlabels`, `{}` and a body with `UserLocalizedLabel` only are read as an empty label (`UpdateOptionValue` refuses such a
  `Label` with 400 "… has no localized label …" and accepts it as a `Description`); a localized label of an unknown language
  (9999) is accepted (`faults.txt`).
- **The targets.** `OptionSetName` and a column given together: the global choice is written. `OptionSetName` `""` with a column:
  the column is written (`faults.txt`).
- **`MergeLabels`.** `UpdateOptionValue` without `MergeLabels` replaces the labels as `MergeLabels` false does (`rows.txt`).
- **Descriptions.** A description cannot be removed; an update of an option that has none gives it an empty description
  (`{"LocalizedLabels":[]}`) (`rows.txt`, `store-calls.txt`).
- **`ExternalValue` and `IsHidden`.** `ExternalValue` `""` is refused; `IsHidden` given as the string `"false"` is refused
  (`faults.txt`).
- **A malformed colour.** Through the SDK member and `MetadataOperations` it answers `XrmdValidationException` (400) (`faults.txt`).
- **Values.** A value already used answers 412 "The value … is already used by an option of the option set."; an unknown value on
  `UpdateOptionValue` answers 404 with no session and 400 in a caller's session (`answers.txt`; the 404 also in `faults.txt`).
- **`$batch`.** In a change set either operation answers 400 "The … message cannot run in a change set: it commits in a
  transaction of its own."; outside a change set it runs (`faults.txt`, section `batch`). Under the migration lock the SDK member
  answers 503; in an open change set, 400 (`faults.txt`).
- **Other option value names.** `DeleteOptionValue`, `OrderOption`, `InsertStatusValue` and `UpdateStateValue` answer 404 "Resource
  not found for the segment '…'" over the Web API and `NotSupportedException` "Request '…' is not supported yet." through the SDK
  member (`faults.txt`).
