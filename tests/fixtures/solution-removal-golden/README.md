# Solution removal golden dumps (S.2g1)

What `tests/Xrmd.Integration.Tests/SolutionRemovalProbeTests.cs` saw of the removal of a solution's components (the uninstall and the
promote of a managed solution through the Admin API, the Web API Delete of a managed `solution` row, the Admin API's cascade delete
of an unmanaged solution), of the registration checks of a plug-in assembly and a plug-in type, and of the solution component the
workflow authoring adds: what each request answers and what each case leaves behind it (the stored definitions of the probe's
tables, columns, relationships and choices, the probe's solutions, their `solutioncomponent` rows and layers, its row components and
the rows of its tables). They were captured on the code before the removal reads and runs on the model and the plug-in type check
goes behind an interface (plan S.2g1). Later tasks keep these files byte-identical. The same write-if-missing rule applies as in the
other golden directories: a missing file is written once and the test fails, and an existing file is never rewritten.
`.gitattributes` turns off line-ending conversion for this directory.

`tests/Xrmd.Integration.Tests/SolutionRemovalAsBefore.cs` holds frozen copies of today's members that read the SDK metadata
(`ComponentIndex`, `ComponentRemover.StoredBy`, `OwnerDeleted`, `DeletionOrder`, the candidate list of `ComputedFirst`,
`DataLossGuard.PhysicalColumns`, the requests `ComponentRemover.MetadataRequest` builds, the guard's `Delete` requests and the
authoring's `AddSolutionComponent` request), each citing the member it copies. It has no test of its own: the later tasks compare the
model forms with it.

## Arrangement

Every test runs on an organization database of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`, through
`WebApiSolutionProbeTests.StartAsync`), made for the test with the test publishers and dropped when the test ends; no shared
component or solution is touched. Requests are sent as the fixture's administrator unless a case names another caller
(`> (as …)`). The probe's solutions are under the publisher `testpublisherpb` (prefix `pb`).

**The probe's components.** `Uninstalls_are_todays` and `Cascades_are_todays` make them as the administrator through the organization
service, each added to the solution being built:

- the global choice `new_s2g1choice`;
- the user-owned tables `new_s2g1other` (primary column `new_name`, the money column `new_s2g1amount`) and `new_s2g1item` (primary
  column `new_name`) with `new_s2g1price` (money, with its `_base`), `new_s2g1total` (a money rollup of `new_s2g1other.new_s2g1amount`
  over `new_s2g1item_new_s2g1other`, with its `_base`, `_date` and `_state`), `new_s2g1calc` (decimal, calculated, reading the rollup),
  `new_s2g1formula` (text, `Upper(new_name)`), `new_s2g1image`, `new_s2g1multi` (a multi-choice of the global choice) and the lookup
  `new_s2g1lookupid` of `new_s2g1other_new_s2g1item`;
- the 1:N relationships `new_s2g1other_new_s2g1item` and `new_s2g1item_new_s2g1other`, the N:N `new_s2g1item_account` with its
  intersect table, and the column `new_s2g1note` of `account`;
- rows with fixed ids: the role `s2g1 role`, the field security profile `s2g1 profile`, the web resource `new_/s2g1.js` and the chart
  `s2g1 chart` naming it, the plug-in assembly of `Xrmd.TestPlugins` with the type `ContextRecorderPlugin`, a step (Update of
  `new_s2g1item`, stage 40) and its image, the custom API `new_s2g1api` (with its message and filter), and the classic workflow
  `s2g1 workflow` (real time, on create of `new_s2g1item`, sets `new_name`), applied through the workflow authoring service.

**The data** (`DataAsync`), per round: one `new_s2g1other` row and one `new_s2g1item` row (price set, a multi-choice value), the
item's lookup naming the other row and the other row's `new_s2g1itemid` naming the item, an `account` with `new_s2g1note` set, and a
link of the N:N between the item and the account.

**The solution files** (`Uninstalls_are_todays`). Built in a second organization database of their own (dropped after): the global
choice in `s2g1base`, exported; the choice relabelled "S2g1 choice (top)" and added to `s2g1top`, exported; the choice relabelled again
and every other component made in `s2g1managed`, exported; then the formula column, `account.new_s2g1note` and the role deleted and
the choice taken out of `s2g1managed`, exported again. Each export is unmanaged; the test writes it as a managed file (`solution.xml`
says `Managed` 1 and the version) with its entries stored without compression, in ordinal order and with a fixed date: `s2g1base`
1.0.0.0, `s2g1top` 1.0.0.0, `s2g1managed` 1.0.0.0 and `s2g1managed` 2.0.0.0. These files are exported rather than built with
`ManagedTestSolution.Build`, which does not write rollup, calculated and formula columns, images, multi-choices, charts, custom APIs or
classic workflows. Their SHA-256 is written to the test output: `s2g1base`, `s2g1top` and 2.0.0.0 have the same bytes on every run;
1.0.0.0 differs between runs only in the id of one root component (the column `account.new_s2g1note`, named by the `MetadataId` the
building organization gave it), which the import does not keep and no golden shows. The authoring test's `s2g1managed` 1.0.0.0 (one
global choice) is built with `ManagedTestSolution.Build`, its publisher rewritten to `testpublisherpb`.

**The callers.** Users made with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`,
`RoleAsync`; the privileges each role holds are in the test source): `s2g1 remover`, `s2g1 reader`, `s2g1 registration reader` and
`s2g1 author`, and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds).

**The second organization** of `Registrations_are_todays`: a host on an organization database of its own with `Sdk:Mode` `none`
(`fx.WithOwnDatabase`), disposed when the section ends. Its registration reader is written in SQL, as the helpers write one.

Fixed ids are `d0d0d0d0-0000-4000-8000-000052c1{n:D4}` (the `52c1` range, used by no earlier probe): `Uninstalls_are_todays` 0000
to 0999, `Cascades_are_todays` 1000 to 1999, `Registrations_are_todays` 2000 to 2999, `Authoring_is_todays` 3000 to 3499 (3500 to
3999 are left to later tasks). A test that runs past its range fails.

**Cleanup.** Each test writes only in its own organization databases, dropped when the test ends (`await using` of the kits, the
second host disposed); nothing is written to the shared organization.

### Normalisation

The text is normalised as `WebApiComputeProbeTests.Normalize` does it: dates `{date}`, ids by role (`kit.Name`) as `{a:role}`: the
fixed ids by the role the test gives them, the ids the rows show by what they are when first seen (`{a:table new_s2g1item}`,
`{a:column new_s2g1item.new_s2g1price}`, `{a:relationship …}`, `{a:choice new_s2g1choice}`, `{a:solution s2g1managed}`, a second one of
a role `… #2`); every other id is numbered `{idN}` in first-seen order. Before that, two steps of this probe:

- each test assembly sent in base64 is written by its name (`{content Xrmd.TestPlugins}`, `{content Xrmd.TestWorkflowActivities}`,
  `{content Xrmd.TestPlugins.EarlyBound}`), also in its JSON-escaped form;
- in each answer of the Admin API that lists `deleted`, `kept` and `restored`, each run of components of one type in `deleted` and
  `kept` is written in ordinal order of its JSON text, and `restored` in ordinal order. Within a type the removal lists components in
  the order of their `MetadataId`, which an organization gives at random (see Findings): the create messages and the import do not
  keep a `MetadataId` the request or the file gives, so the probe cannot fix them, in `cascade.txt` either. The order of the types,
  and every other byte of the answer, is as answered.

Each case is written as `--- label`, then the request (`> (as caller)`, `> METHOD path`, the content type, the body), then the answer
(`< status`, the headers the route sets, the body). A rows dump (`  rows:`) lists, each block in ordinal order:

- `definitions`: the stored definition JSON of each probe table, column (`new_s2g1…`, and `new_name` of the probe's tables),
  relationship and choice (`meta.entity`, `meta.attribute`, `meta.relationship`, `meta.optionset`), written `(as in the last rows)`
  when unchanged since the last dump, and the number of columns of each probe table;
- `solutions`: the probe's solutions (version, managed, publisher);
- `row components`: the probe's row components (name, `ismanaged`), the custom API found by its unique name under another id
  (`custom api new_s2g1api (another id)`), and the API's `sdkmessage` and `sdkmessagefilter` rows;
- `solutioncomponent`: the rows of the probe's solutions, each component named by role;
- `layers`: the `meta.component_layer` rows of the probe's solutions and components (solution, type, order, whether a payload);
- `data`: the rows of `new_s2g1item` and `new_s2g1other`, the row count of the intersect table and the probe's `account` rows (a table
  or column that no longer exists is written so).

The registration rows list the probe's `pluginassembly` rows (name, version, culture, public key token, content length) and
`plugintype` rows (type name, name, `isworkflowactivity`, assembly). The authoring rows list the probe solutions' `solutioncomponent`
rows of type 29 and the `workflow` rows of the probe's ids (name, `statecode`, `type`, `ismanaged`).

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `uninstall.txt` | `Uninstalls_are_todays` | The uninstall of `s2g1managed` over `s2g1base`, then the promote of its holding 2.0.0.0. |
| `cascade.txt` | `Cascades_are_todays` | The cascade delete of `s2g1unmanaged`, with the kept cases. |
| `registration.txt` | `Registrations_are_todays` | Sections `an organization on the Microsoft SDK` and `an organization on the xrmverse SDK`. |
| `authoring.txt` | `Authoring_is_todays` | Sections `an existing definition` and `a new definition`. |

### What each case reads

`uninstall.txt`. Arranged: `s2g1base` 1.0.0.0, `s2g1managed` 1.0.0.0 and `s2g1top` 1.0.0.0 imported (`s2g1top` layers the global
choice above `s2g1managed`), the data, then an unmanaged change of the label of `account.name` (a column `s2g1managed` layers); the
rows. Then, each followed by the rows:

- `POST /admin/solutions/s2g1managed/uninstall` with `{"dryRun":true}`, as each caller;
- `DELETE /api/data/v9.2/solutions(id)` of the managed solution row, as each caller (with data in place: separates the Web API
  Delete's own refusal from the Admin API's);
- the uninstall with `{}` (no `dropData`), as each caller;
- the uninstall with `dropData` and an `expectedDataLoss` that names the item table only, as each caller (separates a loss the
  caller did not confirm: 409);
- the uninstall with `{"dropData":true}`, as each other caller, then as the administrator: what is deleted, what is restored from the
  layer below, what is kept (the global choice under the layer of `s2g1top`, `account.name` under its unmanaged change), the data that
  goes.

Then `s2g1top` uninstalled as the administrator (its answer written), `s2g1managed` 1.0.0.0 imported again with new data, an unmanaged
change of the label of the global choice, and 2.0.0.0 imported as a holding solution (the rows), and
`POST /admin/solutions/s2g1managed/promote` with `{"dryRun":true}`, with `{}` and with `{"dropData":true}` as each caller (the
administrator last): the role, the formula column and `account.new_s2g1note` the 2.0.0.0 no longer holds, and the global choice it no
longer holds, kept under its unmanaged change. The third reason of the uninstall and the promote, a layer below with no content to
restore, is not built: every layer the probe's imports write has a payload.

`cascade.txt`. Arranged: `s2g1unmanaged` with every probe component, the web resource and `account.new_s2g1note` added to
`s2g1other` too, `account.createdon` (a system column of a table that remains), the intersect table of `new_s2g1account_contact` (an
N:N in no probe solution), the built-in System Administrator profile (its `solutioncomponent` row written in SQL as an import writes
one: `AddSolutionComponent` does not take it), then the data; the rows. Then `DELETE /admin/solutions/s2g1unmanaged?cascade=true` as
each other caller, then as the administrator, and the rows. The other inputs of the route (`cascade` missing, `false` or not a
Boolean, an unknown solution, `Default`, `Active`, a managed solution, a caller who is not an administrator) are pinned by
`AdminSolutionCascadeTests` and not repeated here.

`registration.txt`, each case through the Web API as the administrator and as `s2g1 registration reader`, then the rows:

- **an organization on the Microsoft SDK**: Create of a `pluginassembly` of `Xrmd.TestPlugins` without a name (the identity columns
  filled), of an unreadable content (`AQ==`), of `Xrmd.TestWorkflowActivities` and of `Xrmd.TestPlugins.EarlyBound`; Create of a
  `plugintype` naming a plug-in, a class that is no plug-in, a missing type, a custom workflow activity (without and with
  `isworkflowactivity`), a plug-in with `isworkflowactivity` and an early-bound plug-in; Update of the plug-in type to a missing type,
  to a class that is no plug-in, to a custom workflow activity of the other assembly (without and with `isworkflowactivity`), to the
  early-bound plug-in of its assembly, back to a plug-in, `isworkflowactivity` true on a plug-in, and its name only (an Update that touches none of `typename`, `pluginassemblyid` and `isworkflowactivity`);
- **an organization on the xrmverse SDK**: the same Creates, the assemblies written in SQL before the type Creates (they cannot be
  created there), then an Update of the name only of a plug-in type written in SQL.

`authoring.txt`, each case `POST /authoring/workflows/apply?dryRun=false&solution=…` (`text/yaml`):

- **an existing definition** (applied first as the administrator without a solution): to `s2g1unmanaged` as `s2g1 author`, to the
  managed `s2g1managed`, to an unknown solution, to `s2g1unmanaged` and to it again;
- **a new definition**, each with an id of its own: to `s2g1unmanaged` as `s2g1 author`, to the managed `s2g1managed`, to an unknown
  solution, and to `s2g1unmanaged` as the administrator (whether a refused apply leaves the new `workflow` row shows in the rows).

After each case the workflow `solutioncomponent` rows and the probe's `workflow` rows.

Already pinned elsewhere and not repeated: the Admin API cascade's inputs (`AdminSolutionCascadeTests`); the queued
`UninstallSolutionAsync`, `StageAndUpgrade` and promote messages of the Web API (`webapi-solution-golden`); the registration rules of
steps, images and assembly names (`RegistrationValidationTests`); the custom API's own delete rules (`CustomApiSolutionTests`).
Every other case named here is in a golden file.

## Findings

- **The store's two lists agree.** On the seeded metadata (86 tables, 577 one-to-many relationships, 1 many-to-many, 22 global
  choices) and with the probe's components made (89, 596, 2 and 23), each SDK view of the metadata store and its model list
  (`GetAllEntities`/`GetAllTables`, `GetOneToManyRelationships`/`GetOneToManyDefinitions`,
  `GetManyToManyRelationships`/`GetManyToManyDefinitions`, `GetAllOptionSets`/`GetAllChoiceSets`) hold the same ids in the same order;
  the columns of each table too; `GetEntity`/`GetTable` and `GetRelationship`/`GetRelationshipDefinition` answer the same for every
  name. No table, column or relationship has a null logical name, schema name, referencing or referenced table or column, intersect
  table or table of an N:N; no lookup has null targets.
- **The requests the removal builds.** `DeleteEntity` (`LogicalName`), `DeleteAttribute` (`LogicalName`, `EntityLogicalName`, in that
  order), `DeleteRelationship` (`Name`), `DeleteOptionSet` (`Name`), `Delete` (`Target`, an entity reference) and
  `AddSolutionComponent` (`ComponentId`, `ComponentType`, `SolutionUniqueName`, `AddRequiredComponents`, in that order, the type an
  `Int32` 29 and `AddRequiredComponents` `false`). None carries a cascade mark.
- **The type check.** Through the loader: a concrete plug-in type of `Xrmd.TestPlugins` (direct or derived) and the early-bound
  plug-in are plug-in types; a custom workflow activity of `Xrmd.TestWorkflowActivities` (direct or derived) is an activity type, an
  abstract base and a class that is neither are neither; a type of another assembly, a missing type, an empty name, a content of one
  byte or empty answer false to both, without an exception.
- **The answer orders.** The removal lists, in `deleted`: the step images, the steps, the workflows, the custom APIs, the plug-in types,
  the assemblies, the charts, the web resources, the field security profiles, the roles, then the calculated, formula and rollup
  columns, the relationships, the other columns (with every system column of a deleted table) and the tables. The data losses list the
  intersect table, then the tables, then the columns. Within a type the order follows the `MetadataId`s.
- **The kept reasons.** The uninstall keeps the global choice with "the layer of solution s2g1top is above" and `account.name` with
  "unmanaged customizations are above"; the promote keeps the global choice with "unmanaged customizations are above". Components the
  removal deletes are not kept by an unmanaged change when no other layer remains below them.
- **Class time**: about 82 to 90 s of test time on SQL Server when the class runs alone (`Uninstalls_are_todays` about 30 s,
  `Registrations_are_todays` 26 to 32 s, `Authoring_is_todays` 12 to 15 s, `Cascades_are_todays` 14 s; an own organization database
  starts in about 7 to 11 s); about 42 s on PostgreSQL.

## Divergences

The outcome on today's code:

- **Ids across an export and an import.** The export writes no `MetadataId` of a table, column or relationship and the import gives
  new ones, so the ids of the probe's metadata differ between the organization that built a file and the one that imported it (a
  global choice's id is derived from its name and is the same); the custom API gets a new id on import too (`uninstall.txt`: the row
  `custom api new_s2g1api (another id)`).
- **An apply of the authoring to an unknown solution** answers 400 with the authoring's own body (`errors`: "The solution '…' does
  not exist, so its version cannot be the workflow's introduced version."), before any solution component is added
  (`authoring.txt`).
- **A Web API Delete of a managed solution row whose uninstall would drop data** answers 400 "The managed solution '…' was not
  uninstalled: it would drop data: …" (`uninstall.txt`).
- **An organization on the xrmverse SDK** answers the administrator's Creates of a `pluginassembly` or `plugintype` with 400
  `0x80090900` (`registration.txt`).
- **The authoring and a managed solution.** An existing definition applied to the managed `s2g1managed` answers 400 "The solution
  's2g1managed' is managed: its components change only by importing, upgrading or uninstalling it, not through AddSolutionComponent.";
  a new definition applied to it answers 200, and the new workflow gets a `solutioncomponent` row of `s2g1managed` (`authoring.txt`).
