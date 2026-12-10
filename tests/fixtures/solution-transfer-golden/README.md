# Solution import golden dumps (S.2g2a)

What `tests/Xrmd.Integration.Tests/SolutionImportProbeTests.cs` saw of the solution import: what each import answers and leaves
behind it in an organization on the Microsoft SDK (`import.txt`) and in one on the xrmverse SDK (`import-sdk-free.txt`), and
what the importer hands the core and the metadata store (`core-calls.txt`, `store-calls.txt`). They were captured on the code
before the importer's row writes move onto the model (plan S.2g2a). S.2g2b and S.2g2c keep these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an
existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory and for the probe's
solution sources.

`SolutionExportProbeTests.cs` and `SettingsUpgradeProbeTests.cs` write two more files on the same code: what the solution export
writes (`export.txt`) and what the seven settings upgrades of an organization's start do (`upgrades.txt`). They are described in
their own sections below.

## Arrangement

Every test runs on organization databases of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)` for the Microsoft SDK,
`fx.WithOwnDatabase` with `Sdk:Mode` `none` for the xrmverse SDK), made for the test with the SDK message catalog and the test
publishers (`TestPublishers.EnsureAsync`) and dropped when the test ends. Requests are sent as the fixture's administrator unless a
case names another caller (`, as …`).

The solution files, each built so that the same file has the same bytes on every run (entries in ordinal order, stored without
compression, with a fixed date):

- `s2g2unmanaged` 1.0.0.0, from `tests/fixtures/solutions/S2g2Probe/s2g2unmanaged` (publisher `testpublisherpb`): the tables
  `new_s2g2item` and `new_s2g2other`; on `new_s2g2item` text, choice, choices, money (secured), lookup, image, calculated, rollup
  and formula columns, and the column `new_s2g2amount` of `new_s2g2other` that the rollup reads; the one-to-many relationships and
  the many-to-many `new_s2g2item_account`; the column `account.new_s2g2note` as a root component by id; the global choice
  `new_s2g2choice`; a form, a view whose layout names the web resource, a chart; the role `s2g2 role`; the field security profile
  `s2g2 profile` and its field permission; the web resource `new_/s2g2.js`; a process and an action; the custom API `new_s2g2api`
  with a request parameter and a response property; an environment variable with a value; an entity map with an attribute map;
  the code component `new_s2g2.Control`; the app `new_s2g2app` with its site map. The second table, its column `new_s2g2amount`
  and the relationship between the tables are there for the rollup column, which needs a related table to aggregate. The action's
  process is named `s2g2 action`: it was made outside the solution and then added to it, because its message takes the Default
  publisher's prefix (`new`), which the solution's publisher (`pb`) does not own;
- `s2g2unmanaged` 1.0.0.0 without the field permission: the same file with the profile's permissions removed;
- `s2g2plugin` 1.0.0.0 (managed), from `tests/fixtures/solutions/S2g2Probe/s2g2plugin` with the test's `Xrmd.TestPlugins.dll` and
  `Xrmd.TestWorkflowActivities.dll` added at fixed paths: the table `new_s2g2plugged` (so that the solution has a table of its own), the two assemblies, a plug-in type, a step
  with an image, and a workflow activity type;
- `s2g2managed` 1.0.0.0 and 2.0.0.0 (managed), built by the test (`ManagedTestSolution.Build`): the table `new_s2g2mitem`, the
  global choice `new_s2g2mchoice`, a view, the web resource `new_/s2g2managed.js`, and in 1.0.0.0 the role `s2g2 managed role`;
- `XrmverseFixture` (`SolutionFixtureZip.Build`), then with the `RealExportShapes` overlay (`BuildWithRealShapes`);
- the real exports `xrmCalcTest_1_0_0_4.zip` and `xrmdWfTest_1_0_0_2.zip` of `tests/fixtures/solutions/RealExports`.

`Imports_are_todays` makes two users in SQL with fixed ids and object ids, each with a role of its own
(`WebApiRelationProbeTests.UserAsync`, `RoleAsync`): `s2g2 reader` and `s2g2 importer` (the privileges of each role are in the test
source). The fixture carries the test plug-in assembly under an id of its own, which the first organization already has under the
probe's id after `s2g2plugin`: the fixture is imported once there (refused with 412), and its import with the other real exports
runs in a second organization on the Microsoft SDK.

`Import_calls_are_todays` builds the importer on a scope of the host with `ActivatorUtilities`, handing it a
`MetadataWriteRecorder` over the organization's metadata store and a `CoreCallRecorder` over the scope's `IPipelineCore`; every
other service is the host's. It calls `SolutionImporter.ImportInOwnTransactionAsync` with the administrator's caller. As in
`import.txt`, the fixture is imported once in the first organization (refused), then with the real exports in a second one. After
its first import of `s2g2unmanaged`, `store-calls.txt` holds the rows that import wrote: they are the rows of the same import over
the Web API in `import.txt` (as `s2g2 importer`), but for the user who wrote them and the numbers of the ids the server made.

The queued jobs (`UninstallSolutionAsync`, `ImportSolutionAsync`) are run by an `AsyncOperationWorker` of the test's host
(`RunOnceAsync`, `jobs run: N`). The Mass Calculate Rollup Field jobs an import queues after its commit are waited for
(`MetadataStore.RollupJobNotifications`) before each rows dump and after each recorded import.

Fixed ids are `d0d0d0d0-0000-4000-8000-000052c2{n:D4}`: `Imports_are_todays` 0000 to 0599 and its second organization 0600 to
0799, `Imports_without_the_sdk_are_todays` 1000 to 1499, `Import_calls_are_todays` 1500 to 1799 and its second organization 1800
to 1999; the ids the probe's solution sources carry are 0900 to 0999, shared by the tests (`FileIds` in the test source). A test
that runs past its range fails.

**Cleanup.** Each test writes only in its own organization databases, dropped when the test ends (`await using` of each kit and
host); nothing is written to the shared organization.

### Normalisation

The base URL is `{base}`; dates (ISO and formatted, from 2024 on) `{date}`; etags `W/"{etag}"`; `versionnumber` `{version}`; a
custom table's object type code in a message `OTC={otc}`; in an `importjob` log, the `datetime` times `{time}` and the `start`,
`stop` and `datetimeticks` attributes `{ticks}`. Ids are written by role: the fixed ids by the role the test gives them, the
organization's own rows (`{user}`, `{businessunit}`, `{organization}`, `{useraad}`, `{solution Default}`, `{solution Active}`,
`{publisher …}`, `{privilege …}`, `{message …}`, `{custom control …}`), and the rows a dump writes by what they are when first
seen (`{solution "s2g2unmanaged"}`, `{column new_s2g2item.new_s2g2price}`, `{solutioncomponent 1 {table account} in {solution
"s2g2unmanaged"}}`, a second one of a role `… #2`); the empty id is `{empty}`, every other id `{idN}` in first-seen order. Each
solution file is written by its name, its length and the first 16 hex digits of its SHA-256 (`{file s2g2unmanaged 1.0.0.0: N bytes,
sha256 X}`); a plug-in assembly's content and a long base64 value by their length and digest. The test assemblies
`Xrmd.TestPlugins` and `Xrmd.TestWorkflowActivities` are compiled with the tests, so their bytes change from one build to the next:
their content is written `{content Xrmd.TestPlugins}` and `{content Xrmd.TestWorkflowActivities}` wherever it appears (a layer
payload is measured with it written so), and a solution file that holds one (`s2g2plugin`, `XrmverseFixture` and its overlay) is
written `{file name: built at test time}`.

A Web API case is written as `--- label`, the request (`> METHOD path`, the content type, the body), then the answer (`< status`,
the headers the route sets, the body). A rows dump (`  rows:`) writes what changed since the last dump, each block in ordinal order:

- `meta.entity`, `meta.attribute`, `meta.relationship`, `meta.optionset`: the definitions written or changed (by `version_stamp`)
  with their kept XML (`unmodelled_xml`, `associated_menu_xml`); a JSON string longer than 1024 characters in a definition (a kept
  formula or XAML) is written by its length and digest;
- `meta.customcontrol_file`: each file of a code component, its length and digests;
- the rows of the data tables an import writes (publisher, solution, importjob, asyncoperation, role, fieldsecurityprofile,
  fieldpermission, webresource, savedquery, savedqueryvisualization, systemform, sitemap, appmodule, sdkmessage,
  sdkmessagefilter, workflow, processtrigger, customapi and its parameters and properties, environment variable definitions and
  values, entitymap, attributemap, customcontrol, pluginassembly, plugintype, sdkmessageprocessingstep and its images, then the
  links: roleprivileges, appmodulecomponent, appmoduleroles, solutioncomponent): every column but `versionnumber`,
  `executiontimespan` and `hostid`, the rows the organization held before the cases left out (but the publishers and solutions);
  a row that is gone is written `gone`;
- `meta.component_layer`: each new or changed layer with its order and its payload's length and digest, and the first layer of each
  component type in full.

In `core-calls.txt` each import is `--- label`, the file and the options, then each call the importer made to the core
(`ExecuteCoreAsync`, `ExecuteNonPipelineAsync`, `RetrieveImageAsync`) in order: the request name, its Target (table, id, keys, each
attribute with its CLR type and value), its other parameters, then `caller …, nested …, server values …`, and a fault the core
raised; then the answer (`< OK: import job, solution, warnings N` or `< fault: …`). `store-calls.txt` is the same for the writes of
the metadata store (`MetadataWriteRecorder`: each member and its arguments). Both files are normalised together, so an id has the
same role in each.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `import.txt` | `Imports_are_todays` | Sections `s2g2unmanaged` (as `s2g2 reader`, as `s2g2 importer`, as the administrator, then without the field permission), `s2g2plugin` (the same three callers, then `XrmverseFixture`, refused), `s2g2managed` (1.0.0.0; `StageAndUpgrade` 2.0.0.0; `UninstallSolutionAsync` and its job; 1.0.0.0 again; 2.0.0.0 as a holding solution; `DeleteAndPromote`; an unmanaged change of a column label; 2.0.0.0 with `OverwriteUnmanagedCustomizations`), `ImportSolutionAsync` (`s2g2unmanaged`, its job run), then the second organization: `XrmverseFixture`, the `RealExportShapes` overlay, `xrmCalcTest`, `xrmdWfTest` with `PublishWorkflows`. Each case followed by its rows. |
| `import-sdk-free.txt` | `Imports_without_the_sdk_are_todays` | `s2g2unmanaged`, `XrmverseFixture`, `xrmCalcTest`, `s2g2plugin`, each followed by its rows. |
| `core-calls.txt` | `Import_calls_are_todays` | The core calls of `s2g2unmanaged`, again, then without the field permission; `s2g2plugin`; `XrmverseFixture`, refused; `s2g2managed` 1.0.0.0, 2.0.0.0 as a holding solution, then (arranged: `DeleteAndPromote` and the unmanaged change) 2.0.0.0 with `OverwriteUnmanagedCustomizations`; then the second organization: `XrmverseFixture`, the overlay, `xrmCalcTest`, `xrmdWfTest` with `PublishWorkflows`. |
| `store-calls.txt` | `Import_calls_are_todays` | The metadata store writes of the same imports, and after the first one the rows it wrote. |

`Imports_of_openproject365_are_todays` writes a fifth file for an export that is not public; it is skipped where the export is
missing, and its file is not part of the public repository.

## What the files show

- An import is answered on the Microsoft SDK with `204` (`ImportSolution`), `200` and the solution id (`StageAndUpgrade`), `200`
  with the job and import job keys (`ImportSolutionAsync`); `s2g2 reader` gets `403` (the server's text).
- On the xrmverse SDK, `XrmverseFixture` and `s2g2plugin` are refused with `400` (`0x80090900`): they carry a plug-in assembly built
  on the Microsoft SDK. `s2g2unmanaged` and `xrmCalcTest` import.
- The import job log keeps one `result` per component, with the warnings of what xrmverse does not apply (a root column given by
  id that is not in the file, the system columns xrmverse does not generate or that differ from its own, a relationship
  description, a calculated money column's `_base` whose precision differs, what the file gives `account` as a shell).
- An entity map is written as `entitymap` and `attributemap` rows, and its XML is also kept in the solution's
  `xrmverse_unsupportedxml`.
- A re-import of a role rewrites its `roleprivileges` rows and its `appmoduleroles` rows (the old rows are `gone`, new ones are
  written).
- A re-import whose profile no longer gives a field permission deletes it (`Delete` of a `fieldpermission` reference); a re-import
  updates every other row it wrote (`Update`). A refused import still writes its failed import job (`Create` of `importjob`), then
  the fault.
- Every core call of the importer runs with no nested delegate and no server values (`nested none, server values none`); each
  call's caller is recorded. The importer's core calls are `Create`, `Update` and `Delete`; it reads the images of processes, of
  registrations it updates, and of a custom API's rows and messages before it writes them again.
- The queued `ImportSolutionAsync` runs two jobs: the import, then the Mass Calculate Rollup Field job of the imported rollup
  column, due at once.

## The importer as the probes see it

- The importer's entries are `ImportInOwnTransactionAsync` (the `ImportSolution` route and the SDK member), `StageAndUpgradeAsync`,
  `EnqueueAsync` (`ImportSolutionAsync`) and `ImportQueuedAsync` (the queued job). The probes reach each of them over the Web API,
  and the first one directly.
- A recorded importer is the host's: `SolutionImporter` is registered as a plain scoped service and does not test the type of its
  store or core, so the importer `Import_calls_are_todays` builds with the two recorders differs from the host's only in what it
  records; its answers (success and number of warnings) are the ones the Web API cases get for the same files.
- `IMetadataStore` takes no SDK type: the metadata store's SDK write overloads the importer calls are extension methods
  (`SdkMetadataView`) over its model members, so `store-calls.txt` records the model members they reach.

## Running time

Measured on SQL Server: `Imports_are_todays` 0:34, `Imports_without_the_sdk_are_todays` 0:16,
`Import_calls_are_todays` 0:32, the class 1:22 where the private export is missing (2:44 with it). The same files pass on
PostgreSQL (`XRMD_TEST_PROVIDER=postgres`).

## The export (`export.txt`)

`SolutionExportProbeTests.Exports_are_todays` runs on two organization databases of its own on the Microsoft SDK
(`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`), made as in the import probes and dropped when the test ends. Every request is
sent as the fixture's administrator. Fixed ids are 2000 to 2499 in the first organization and 2500 to 2999 in the second.

In the first organization, in order:

- `s2g2unmanaged` 1.0.0.0 (the file of the import probes) imported, then exported;
- `s2g2built`, an unmanaged solution of `testpublisherpb` made through the Web API with the header `MSCRM.SolutionUniqueName`, so
  that the export reads what the organization stores, not a kept file: the global choice `new_s2g2bchoice`; the tables
  `new_s2g2bitem` and `new_s2g2bother` (owned by a user); a money column, a secured money column, a rollup column and a calculated
  column (their XAML is the probe's `Formulas` files with the table names changed), a formula column (`Upper(new_name)`), a primary
  image column, a choices column bound to the global choice; the one-to-many relationships both ways and the many-to-many with
  `account`; a column of `account`; the role `s2g2 built role` with two privileges (`AddPrivilegesRole`); the field security
  profile `s2g2 built profile` with a field permission; the web resource `new_/s2g2built.js`; a view whose layout names it; a chart
  naming it; a site map and the app `new_s2g2bapp`; a classic workflow and an action (the probe's `Workflows` XAML with the table
  name changed); the custom API `new_s2g2bapi` with a request parameter and a response property; an environment variable
  definition with a value. The app module components, the entity map and the custom control are asked for too: the server answers
  each with `400` (the server's text). Each request is written with its answer. The export of `s2g2built` is answered `400`
  (the app module made through the Web API has no descriptor, the server's text); the app module is then taken out of the solution
  (`RemoveSolutionComponent`) and the solution exported again;
- `XrmverseFixture` (`SolutionFixtureZip.Build`), then with the `RealExportShapes` overlay (`BuildWithRealShapes`, the same
  solution: its export is named `the export of XrmverseFixture after XrmverseFixture with the RealExportShapes overlay`),
  `xrmCalcTest_1_0_0_4.zip` and `xrmdWfTest_1_0_0_2.zip` (with `PublishWorkflows`), each imported, then exported (the unique name
  is the one of the file's `solution.xml`);
- the export refusals the `webapi-solution-golden` files do not hold, each on a solution of its own (`s2g2refusal1` to
  `s2g2refusal9`, made through the Web API and given the one component with `AddSolutionComponent`), the component broken in SQL
  before the export and mended after it: a view with no entity (`returnedtypecode` null), a form with no entity (`objecttypecode`
  null, the fixture's form), a chart with no entity (`primaryentitytypecode` null), a web resource with no type, a web resource
  whose content is not base64, a plug-in assembly not stored in the database (`sourcetype` 1, the fixture's assembly), a step with
  no message (`sdkmessageid` null) and one with no plug-in type (`plugintypeid` null, the fixture's step on Create), a process with
  no XAML (`s2g2 process`). Each refusal's answer is written.

In the second organization, each file the first one exported (`s2g2unmanaged`, `s2g2built`, `XrmverseFixture`, its export after
the overlay, `xrmCalcTest`, `xrmdWfTest` with `PublishWorkflows`) is imported, then the solution exported again, and the two exports are compared entry by
entry.

**Normalisation.** As in the import files (ids by role, `{idN}`, dates, base URL). An exported file is written by its entries in
ordinal order: `solution.xml`, `customizations.xml` and `[Content_Types].xml` in full, every other entry by its path, its length
and the first 16 hex digits of its SHA-256; an entry that is one of the test assemblies built with the tests by its name
(`{content Xrmd.TestPlugins}`). The file itself is written `{file the export of …}` without length or digest, because a zip
carries the time it was written in its entries; an imported file as in the import files. In the comparison, an entry is `same
bytes`, `same after the normalisation` (each export's text normalised with its own numbering of ids), or `differs` (`the same
lines in another order` when only the order differs) with the first 16 hex digits of the SHA-256 of each normalised text and the
second export's lines between the lines the two exports share at the start and at the end, in full (`+`; a line longer than 400
characters as its first 200, its length and its digest): with the first export's text above, the second export is written whole.

**What the file shows.** The exports of `s2g2unmanaged`, `XrmverseFixture` (also after the overlay), `xrmCalcTest` and `xrmdWfTest` come back with the same
bytes in every entry from the second organization. The two exports of `s2g2built` differ in `solution.xml` and
`customizations.xml`: after the import, `account` is a root component of the solution as a table where the first export had the
column as a root component, so the second export writes the table with all its columns and its relationships, and names the
many-to-many with `s2g2unmanaged`'s table as a missing dependency; the view's and the workflows' elements are written as the import
stored them. Each refusal is a `400` naming the component.

**Already pinned elsewhere.** `SolutionExportTests` pins the export's own rules on `XrmverseFixture` (round trips, the behaviours
0, 1 and 2, shells, missing dependencies, a view of a table not in the metadata, kept XML that cannot be used, the options and
parameters refused, the system solutions, the export from a plug-in, the step on a message without a known Dataverse id, the kept
activity and queue settings); `webapi-solution-golden` pins the parameter and answer faults of `ExportSolution`; the
`*_round_trip*` tests of `CustomApiSolutionTests`, `EnvironmentVariableImportTests`, `WorkflowSolutionTests` and
`AppModuleImportTests` and `RealExportImportTests` pin their component kinds' round trips. The probe repeats none of their
assertions; its file holds the bytes of each export.

`Exports_of_openproject365_are_todays` does the same for an export that is not public (`OpenProject365_1_0_1_1.zip`: imported,
exported, the export imported into a second organization and exported again, compared) and writes `export-openproject365.txt`;
it is skipped where the export is missing, and its file is not part of the public repository. Fixed ids are 3000 to 3249 and
3250 to 3499.

Measured on SQL Server: `Exports_are_todays` 0:44, `Exports_of_openproject365_are_todays` 1:15 (0:26 and 0:46 on PostgreSQL).
The same files pass on both providers.

## The settings upgrades (`upgrades.txt`)

`SettingsUpgradeProbeTests.Upgrades_are_todays` runs the seven settings upgrades of `Xrmd.Solution` in the order
`OrganizationDatabase` runs them at an organization's start: `AuditSettingsUpgrade`, `AccessTeamSettingsUpgrade`,
`ChangeTrackingSettingsUpgrade`, `DuplicateDetectionSettingsUpgrade`, `CurrencyColumnsUpgrade`, `ActivitySettingsUpgrade`,
`QueueSettingsUpgrade`. The file starts with each upgrade handed a metadata store that is not the server's (a
`MetadataWriteRecorder`): its exception. Then each upgrade has a section of its own, on an organization database of its own on the
Microsoft SDK, dropped when the test ends; fixed ids are 3500 + 200 × the upgrade's place (3500 to 4899).

Each database gets the probe's tables, made as the administrator: `new_s2g2user` (owned by a user), `new_s2g2org` (owned by the
organization) and the many-to-many `new_s2g2user_account` with `account`; the change tracking upgrade adds `new_s2g2tracked` (a
tracked table whose index is missing), the currency upgrade `new_s2g2money` and `new_s2g2nav`. The legacy state each upgrade handles is then arranged in SQL, on both providers: a setting removed from a stored
definition (`meta.entity` or `meta.attribute`), a kept element written in `unmodelled_xml`, and for the currency upgrade a money
table without its currency pair (with two rows) and a currency relationship with the legacy navigation property; the queue upgrade
adds a user and an owner team without a queue. The arrangement of each upgrade is in the test source.

A section holds, in order: the stored definitions and kept XML of the arranged tables and columns (`the legacy state`) and the rows
before the run; what `SettingsUpgradesAsBefore` (the upgrade's SDK reads, copied from the code before the move) gives for them;
runs with a kept value that is not a flag (`""` and `maybe` for the audit upgrade, `maybe` for the others; none for the currency
upgrade; the kept values `1`, `0`, `true` and `""` are in the arrangements): the exception, with the log lines written before it, and nothing written; the value replaced by a flag; `the run`: its
log lines (level and text), the definitions and kept XML after, the rows written; `a second run, on the same store` and `a run on
the store loaded again`: nothing written, the store's version stamp unchanged. The access team section ends with its limit: tables
owned by a user (`new_s2g2limit01`… made for the case) and `AutoCreateAccessTeams` written in SQL on the stored definitions until
100 tables have it, and `contact` keeping `1`: the warning, nothing applied. Each section also checks that the store's SDK view
and its model lists hold the same tables, columns and relationships in the same order.

**Not built.** The currency upgrade's refusal of an organization with no base currency, which needs the organization row written,
which the probes do not write. Its code is unchanged by S.2g2a.

**Already pinned elsewhere.** `AuditEnablementTests`, `SolutionExportTests.Upgrade_moves_kept_audit_settings_into_the_metadata`,
`AccessTeamMetadataTests`, `ChangeTrackingMetadataTests`, `DuplicateRuleMetadataTests`, `CurrencyColumnsTests`,
`ActivityMetadataTests`, `ActivitySeedUpgradeTests`, `QueueMetadataTests` and `DefaultQueueTests` pin each upgrade's rules; the
probe writes the definitions, kept XML, log lines and rows of the same cases on one arrangement per upgrade.

Measured: 1:32 on SQL Server, 0:53 on PostgreSQL. The same file passes on both providers.
