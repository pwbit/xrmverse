# Metadata write golden dumps (S.2f6d1)

What `tests/Xrmd.Integration.Tests/WebApiMetadataWriteProbeTests.cs` saw of the thirteen metadata writes of `MetadataOperations`
(`CreateEntity`, `CreateAttribute`, `CreateOneToMany`, `CreateManyToMany`, `CreateCustomerRelationships`, `CreateOptionSet`,
`UpdateEntity`, `UpdateAttribute`, `UpdateOptionSet`, `DeleteEntity`, `DeleteAttribute`, `DeleteRelationship`, `DeleteOptionSet`)
over the Web API routes of `MetadataController` and `$batch`, through the organization service's SDK member and through
`MetadataOperations.ExecuteAsync(OrganizationRequest, …)`: what each path answers, which outcome each input gets, what each case
leaves in the `meta.*` rows, the `solutioncomponent` rows and the layers of the probe's components, and the model objects the
metadata store is handed. They were captured on the code before those writes move onto the model (plan S.2f6d1). Later tasks keep
these files byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written
once and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Every test runs on an organization database of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`): metadata writes
reload the metadata cache of the organization they run on, and object type codes are given in order on a fresh database. No test
imports a solution. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl)`) unless
a case names another caller (`> (as …)` or `=== as … ===`). Each test makes, with fixed ids or fixed names:

- the test publishers (`TestPublishers.EnsureAsync`) and the kept table `new_f6d1base`, user-owned, with the primary column
  `new_name` (`CreateEntity`);
- the standard components: the table `new_f6d1other` (the other side of the relationships) and on `new_f6d1base` the String column
  `new_f6d1text`, the Picklist `new_f6d1pick` (local options 1 and 2), the Image column `new_f6d1image` and the secured String column
  `new_f6d1secret` (`IsSecured` true);
- the components the cases make and remove: the table `new_f6d1made`, the Memo column `new_f6d1memo`, the lookup `new_f6d1lookupid`
  with the one-to-many `new_f6d1other_new_f6d1base`, the many-to-many `new_f6d1base_other` (intersect `new_f6d1base_other`), the
  Customer column `new_f6d1customerid` with the relationships `new_f6d1base_customer_account` and `new_f6d1base_customer_contact`,
  and the global choice `new_f6d1choice` (options `100000000` "One"/"Un" and `100000001` "Two");
- the unmanaged solution `f6d1solution` under the publisher `testpublisherpb` (`TestPublishers.All`), with a fixed id;
- for the managed layer cases, a `Managed` layer (`LayerKind.Managed`) of the probe's own on `new_f6d1base`, the column
  `new_f6d1text` and `new_f6d1choice`, written through the `ComponentLayerStore`, owned by a solution id named `managed layer owner`.
  The layer's XML (`<ImportExportXml><entity|attribute|optionset>…`) holds no flag (a layer that allows everything) or sets one of
  `IsCustomizable`, `IsRenameable`, `CanModifyRequirementLevelSettings`, `CanCreateAttributes` and `CanBeDeleted` to 0; the probe
  runs no import;
- for the DeleteEntity cases, on `new_f6d1made` one view (`savedquery`), one form (`systemform`) and one chart
  (`savedqueryvisualization`), made through the organization service with fixed ids, and a step on `Create` of `new_f6d1made`
  written in SQL as `MetadataMessageTests.Delete_of_a_referenced_component_is_refused` writes one;
- users made in SQL with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`, `RoleAsync`):
  `f6d1 customizer`, `f6d1 relations` and `f6d1 reader` (the privileges each role holds are in the test source), and the non-member
  of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- for the migration lock, an organization service of the administrator holding a `MigrationLock` instance of its own with a run
  set (`WebApiFileProbeTests.LockedService`); for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and
  disposed without a commit; for the caller's session of `MetadataOperations`, a connection and transaction of the test's own,
  committed or rolled back by the test;
- for `store-calls.txt`, a `MetadataOperations` built on the organization's metadata store wrapped in `MetadataWriteRecorder` (a
  `DispatchProxy` of the test's own that writes each call of a write member of `IMetadataStore`, then hands it on unchanged; the
  `StoreCallRecorder` of the option value probe and its golden are not touched).

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6d1{n:D4}` (the `f6d1` range, used by no earlier probe): `Answers_are_todays` 0000 to
0499, `Rows_are_todays` 0500 to 0999, `Store_calls_are_todays` 1000 to 1499, `Faults_are_todays` 1500 to 3499; the view, form and
chart 9990 to 9992 and the step 9999. A test that runs past its range fails.

**Cleanup.** The database is the test's own and goes with the kit. Within a test, the world is put back between sections and
between callers (`World.ResetAsync`): the probe's managed layers and the `Active` rows of the probe's components removed (in SQL),
the step removed (in SQL, by id), then as the administrator, by name and when they exist, the Customer column, the many-to-many and
the one-to-many, the lookup, the Memo column, `new_f6d1made` and the global choice, and the standard components made again where
missing. The SDK cases (`SdkCases`) run in sequence and end in the state they start from when every case succeeds.

### Normalisation

The text is normalised as `WebApiFileProbeTests.Normalize` does it. Ids are written by role (`kit.Name`): `{a:table new_f6d1base}`,
`{a:managed layer owner}`, `{a:migration run}`, `{a:given table MetadataId}`, the callers (`{a:f6d1 customizer}`,
`{a:non-member object id}`…) by what they are; every other id numbered `{idN}` in first-seen order. Solution rows print the
solution's unique name (`Default`, `f6d1solution`), not its id. The base URL is `{base}`. The object type codes given to custom tables
(`"ObjectTypeCode"` of 10000 and above) are numbered `{otcN}` in first-seen order.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`, the
`MSCRM.SolutionUniqueName` header when sent, the content type, the body), then the answer (`< status`, the headers the route sets
among `OData-Version`, `Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). An SDK or
`MetadataOperations` outcome is one line: `OK`, the response's type, its `ResponseName` and its results in the order the response
holds them (a `Guid[]` item by item), or the fault as `exception|code|status|message`. In `answers.txt`, and in `faults.txt` for the
administrator's pass of `SdkCases` (section `organization service`), an SDK case is followed by
`input:`, the request's parameters sorted by name (a definition as `MetadataSerializer` JSON, a model object as `MetadataJson` JSON, a
collection item by item), and `input after:` (`unchanged` when the call left them as they were). A rows dump (`  rows:`) lists each
`meta.entity`, `meta.attribute`, `meta.relationship` and `meta.optionset` row of the probe's components by key (in `rows.txt` with
its stored definition when new or changed since the last dump, `unchanged` otherwise, `removed` when gone), the `solutioncomponent`
rows of the probe's components and of `f6d1solution`, the layers of the probe's components and of the managed layer owner, and the
views, forms and charts of `new_f6d1made`. A store call is the member's name, its plain arguments, and each model object handed as
`MetadataJson` JSON.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `answers.txt` | `Answers_are_todays` | What each path answers. Sections `http` (per caller), `organization service`, `metadata operations`, `after the cases`. |
| `rows.txt` | `Rows_are_todays` | What each success leaves. Sections `before the cases`, `http`, `organization service`, `a table with a view, a form and a chart`, `a table on the other side of a one-to-many`, `a managed layer of the probe's own`, `after the cases`. |
| `store-calls.txt` | `Store_calls_are_todays` | The outcome of each SDK case and the calls the metadata store is handed. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service` (per caller, the migration lock, a change set), `metadata operations`. |

### What each case reads

`answers.txt`:

- **http**, as the administrator and as `f6d1 customizer` (with `MSCRM.SolutionUniqueName: f6d1solution`): one success of each route
  (`POST EntityDefinitions`, `POST …/Attributes`, `POST RelationshipDefinitions` one-to-many and many-to-many,
  `POST CreateCustomerRelationships`, `POST GlobalOptionSetDefinitions`, `PUT EntityDefinitions(…)` and `…/Attributes(…)` with the
  definition read back and with a `DisplayName` only, the four `DELETE`s), then the components left.
- **organization service**: the thirteen typed requests through `kit.Admin.ExecuteAsync`, the same as plain `OrganizationRequest`s,
  the names in other casings, and the thirteen as `f6d1 customizer` with `SolutionUniqueName`; each answer with the parameters before
  and after the call.
- **metadata operations**: the thirteen through `MetadataOperations.ExecuteAsync(OrganizationRequest, …)` with no session; in a
  caller's session rolled back and then committed (with the updates of components created in that session, and `IsPrimaryImage` set
  on an image column created in it); as `Caller.Internal`; then on components under a managed layer of the probe's own (no flag false,
  then `IsCustomizable` 0) as the administrator, as `Caller.Internal` and inside `LayerOperationScope`.
- **after the cases**: the probe's components.

`rows.txt`, as the administrator, each case followed by the rows: every route over the Web API without the header, with
`MSCRM.SolutionUniqueName: f6d1solution` and with `f6d1nosuch`; the thirteen through the SDK member with `SolutionUniqueName`
`f6d1solution`; `DeleteEntity` of `new_f6d1made` with its view, form and chart, refused while the step is registered and then run;
`DeleteEntity` of `new_f6d1other` while the one-to-many exists; updates of components under a managed layer as the administrator and as
`Caller.Internal`.

`store-calls.txt`: the cases of `SdkCases` through the SDK member of the recorded `MetadataOperations`, as the administrator with no
session: per case the outcome, then the store calls it made.

`faults.txt`:

- **http**, as each of the five callers (`=== as … ===`): the successes of `answers.txt` and per route the inputs that differ from them
  by one: the component that already exists, an invalid name and a name without a publisher prefix, a table without its primary
  name column, `OwnershipType` `TeamOwned`, an empty object, a body that is not JSON and no body; a Customer lookup and an
  `EntityMetadata` posted as a column; a relationship without its lookup or without `@odata.type`, a many-to-many with an unknown
  table; a Customer request with one relationship or without `Lookup`; `PUT GlobalOptionSetDefinitions(Name=…)`; per `PUT` a single
  property, a property the store does not apply, a body that names another table or column, the primary name column and `IsSecured`
  off and on; unknown tables, columns, relationships and choices, a system table and column, and paths in another casing.
- **batch**: each of fourteen routes alone in a `$batch` change set and as a batch request outside a change set.
- **organization service**: the cases of `SdkCases` through the SDK member as each of the five callers (the world put back between
  callers; for the administrator each case with its `input:` and `input after:`); the thirteen under the migration lock and in an
  open change set (not committed).
- **metadata operations**: the thirteen in a session without a transaction; the components under a managed layer of the probe's own,
  each flag 0 in turn, as the administrator and as `f6d1 customizer`, each managed case beside the same change with a property the
  store does not apply, then `POST …/Attributes` and `DELETE …/Attributes(…)` over the Web API.

`SdkCases` (the SDK requests of `store-calls.txt` and `faults.txt`): per message the success, the component that already exists, an
invalid name and a name without a publisher prefix, server-owned values (`MetadataId`, `IsManaged`, `IsCustomEntity`,
`IsCustomAttribute`, `Keys`) and labels with a `UserLocalizedLabel`, each metadata parameter as another SDK subtype, as a model object,
as a string, null and missing; `OwnershipType` `TeamOwned` and `BusinessOwned | TeamOwned`; `PrimaryAttribute` and `Lookup` of the
wrong type; `OneToManyRelationships` as arrays of one, two with one null and three, as `RelationshipMetadataBase[]`, a `List<>` and a
model array; a `BooleanOptionSetMetadata` and state and status options; per update a definition read back, a single property
changed, a property the store does not apply, options unchanged, relabelled, added and with a colour only, `MaxLength` grown and
shrunk, `RequiredLevel`, `IsAuditEnabled` with `CanBeChanged`, a column's type changed, `IsPrimaryImage`, the primary name column
with a label change and a `MaxLength` change, `IsSecured` off and on; per delete a system table and column, the primary name column, one relationship of the Customer column,
unknown names and missing parameters; `SolutionUniqueName` unknown and `f6d1solution`; names in other casings.

**Values that differ from the stored ones.** Every update that changes a label (in `Lifecycle`, the Web API cases, `SdkCases` and
`rows.txt`) sends the component's label, or that label followed by " (changed)" when it is already stored, read from the store when
the case is built; a `MaxLength` change sends the stored `MaxLength` grown by 100 (`new_f6d1text`) or 50 (`new_name`). Each update
therefore asks for a change of the stored definition whichever case or caller ran before it.

## Findings

- **The SDK member's order.** On today's code `MetadataOperations.ExecuteAsync(OrganizationRequest, …)` checks its arguments, hands
  the model messages to the model entry and the read messages to the reads, refuses any other name that is not one of the thirteen
  with `NotSupportedException`, refuses a session without a transaction with `InvalidOperationException` ("Metadata writes need a
  transaction: the session has none.", `faults.txt`), then runs the write in the caller's session or in a session of its own. No
  fixture pins the model entry refusing one of the thirteen names.
- **Model counterparts.** Every statement of the write has its model counterpart on today's code, but the two of the request rules
  that the plan adds.
- **The parameters as the organization service hands them.** `new SdkMirror().In(request)` leaves each metadata parameter as the same
  instance: an SDK definition, a `OneToManyRelationshipMetadata[]`, a `RelationshipMetadataBase[]`, a `List<>`, a model definition or
  array, a `Label`, an enum, a string or null.
- **The inputs read into the model.** Each SDK input of the cases reads into the model (`SdkMetadataBridge.ToModel`), and its
  `MetadataJson` text equals the SDK's `MetadataSerializer` text for tables (with `Keys`, `IsManaged` and audit settings), String,
  Memo, Lookup, Image, State and Status columns and both relationship kinds. For a Picklist with options, an `OptionSetMetadata` and a
  `BooleanOptionSetMetadata`, an option made with the SDK constructor `new OptionMetadata(label, value)` reads in with
  `"ExternalValue":""` (the model option's default), which the SDK text does not carry.
- **Enum and type names in fault texts.** The writes interpolate one enum, the table's ownership (`'TeamOwned, BusinessOwned'`,
  `faults.txt`), and CLR type names only in the parameter text ("Required parameter '…' of request '…' is missing or not a …") and in
  "PrimaryAttribute must be a StringAttributeMetadata." and "Lookup must be a LookupAttributeMetadata.". Every model enum with a
  `WireType` prints as its SDK twin (`ModelEnumTextTests.Enums_print_alike`).
- **`$batch`.** In a change set each of the fourteen routes answers 400 "The request '… …' cannot run in a change set: only record
  writes, $ref and actions can."; outside a change set each runs (`faults.txt`, section `batch`).
- **A plug-in step.** A step registered on `new_f6d1made` (written in SQL) makes `DeleteEntity` answer 400 "The component cannot be
  deleted because it is referenced by step 'f6d1 step'." (`rows.txt`).
- **The answers.** The SDK member and `MetadataOperations` answer the response type of each message named as the message, with
  `EntityId` and `AttributeId` (`CreateEntity`), `AttributeId` (`CreateAttribute`), `RelationshipId` and `AttributeId`
  (`CreateOneToMany`), `ManyToManyRelationshipId`, `AttributeId` and `RelationshipIds` (`CreateCustomerRelationships`, two ids),
  `OptionSetId`, and no result for the updates and deletes. The Web API answers 204 with `OData-EntityId` for the `POST` routes but
  `CreateCustomerRelationships`, which answers 200 with `{ AttributeId, RelationshipIds }`, and 204 for `PUT` and `DELETE`.
- **The request's parameters** are left as the caller built them by every write (`input after: unchanged`, `answers.txt`).
- **Rows.** `MSCRM.SolutionUniqueName` and `SolutionUniqueName` add the component to `f6d1solution`; without them only `Default`
  rows are written. Writes on components under a managed layer of the probe's own leave `Active` layers for the administrator and
  none for `Caller.Internal` (`rows.txt`).
- **A caller's session.** Through `MetadataOperations` in a caller's session the components are there when the test commits and
  absent when it rolls back (`answers.txt`).
- **Cases that cannot be built as described.** A managed component through an import: the probe runs no import, so its managed layer
  is a `Managed` layer row of its own written through the `ComponentLayerStore` (see the arrangement). A Web API update of a global
  choice: there is no `PUT GlobalOptionSetDefinitions(…)` route, so `UpdateOptionSet` is reached through the SDK member and
  `MetadataOperations` only.
- **Store calls of the Web API creates.** `store-calls.txt` records `MetadataOperations`' SDK member only; the Web API creates
  (`POST EntityDefinitions` and `POST …/Attributes`, through `CreateTrackedAsync`) are pinned by `answers.txt` and `rows.txt`, not by
  store calls.

## Divergences

The outcome on today's code:

- **Parameter texts.** A metadata parameter of another type, a model object, a string, null or missing answers 400 "Required
  parameter '…' of request '…' is missing or not a <CLR type>." (`faults.txt`, `store-calls.txt`).
- **Ownership.** `OwnershipType` `TeamOwned` or `BusinessOwned | TeamOwned` answers 400 "… has the ownership '…', which xrmverse does
  not support (only user and organization …)" (`store-calls.txt`).
- **Unmodelled and unapplied properties.** `Keys` on `CreateEntity` and `IsAuditEnabled` with `CanBeChanged` false on a create answer
  400; an update that changes a property the store does not apply (`IsQuickCreateEnabled`, `TableType` `Elastic`,
  `IsValidForAdvancedFind`, `IsCustomizable` of a choice) answers 400 naming it; `TableType` in another casing (`STANDARD`) is
  accepted; `MaxLength` can only grow (`XrmdValidationException`) (`store-calls.txt`).
- **Global choices.** A `BooleanOptionSetMetadata` global choice is refused (`XrmdValidationException`) on create and update; there is
  no Web API route to update a global choice (`PUT GlobalOptionSetDefinitions(Name=…)` answers 404 with no body) (`faults.txt`).
- **Customer columns.** `CreateAttribute` of a lookup typed `Customer` answers 400 (a Customer column is made with
  `CreateCustomerRelationships` only); `DeleteRelationship` of one of its two relationships is refused (`XrmdValidationException`);
  `CreateCustomerRelationships` for an existing column answers 412 naming the relationship (`store-calls.txt`).
- **Names.** A message name in another casing (`createentity`, `DELETEENTITY`) runs through the SDK member (`answers.txt`,
  `store-calls.txt`).
- **A caller's session.** An update of a component created in the same uncommitted session answers 400 "… was created in this
  transaction and cannot be updated before it commits; send the final definition in the create request." (`answers.txt`).
- **Change sets and the migration lock.** Through the SDK member in an open change set each write answers 400 "The … message cannot
  run in a change set: it commits in a transaction of its own."; under the migration lock, 503 (`faults.txt`).
- **Managed layers.** The administrator's update or delete of a component whose managed layer sets the flag to 0 answers 400 naming
  the managed solution and the flag; a delete of a managed component answers 400 "… is managed (solution '…'): it cannot be deleted
  directly; uninstall …"; `Caller.Internal` and `LayerOperationScope` run (`answers.txt`, `faults.txt`).
- **An unknown solution.** `SolutionUniqueName` or `MSCRM.SolutionUniqueName` naming no solution answers 404 "The solution with
  unique name '…' does not exist." (`rows.txt`, `store-calls.txt`).
