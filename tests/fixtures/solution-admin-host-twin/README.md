# Solution, Admin and Host twin pins (S.2i2a)

What the host's UI endpoints, the solution request readers on the organization service's SDK edge, the tables of a stored relationship
and the SDK assembly of the health report answer today, written once from the code before those paths leave the Microsoft SDK types
for xrmverse's model types, and compared on every later run. These files are **twin pins**: they hold what our own members answer for a
fixed corpus. They are not goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `ui-endpoints.txt` | `SolutionAdminHostTwinTests.Ui_endpoints_are_todays` (`tests/Xrmd.Integration.Tests/`) | on an organization of its own with the web resources `sy_/…` (one of each type 1–12, one without content, one with empty content, and `sy_/Case.js` next to `sy_/CASE.js`), the custom control `sy_Ctl` (`ControlManifest.xml`, `bundle.js`, `strings/Name.1033.resx`) and the solution `syribbon` that kept a `RibbonDiffXml` for `account` and for `sy_none`: for the administrator, the users `sy_basic` and `sy_plain` and no token, each request of `GET /WebResources/…` (each name, other cases, the `%7b123%7d/`, `{x}/` and `x/` prefixes, an unknown name, `If-None-Match`), `GET /Ribbon/…` and `GET /Controls/…`: the status, `Content-Type`, `Cache-Control`, `X-Content-Type-Options`, whether the `ETag` is the expected one (a web resource's: `W/"<ticks of modifiedon read with SQL>"`; a ribbon's: the SHA-256 of the body; a control file's: the SHA-256 of the file) and the body |
| `solution-requests.txt` | `SolutionAdminHostTwinTests.Solution_request_readers_are_todays` (`tests/Xrmd.Integration.Tests/`) | on an organization of its own with the empty unmanaged solution `syexport`, the outcome of each request through `OrganizationService.ExecuteAsync(OrganizationRequest)` as the administrator: `ImportSolution`, `ImportSolutionAsync`, `StageAndUpgrade`, `StageAndUpgradeAsync` and `ExecuteAsync` of `ImportSolution` and of `StageAndUpgrade`, each with every parameter value of the pin (the file is `syexport` as its export wrote it unless the case says otherwise), then for an import whether the `importjob` row of the given id exists, its `solutionname`, and how many `importjob` rows the case added; then `ExportSolution` with each of its parameters, values of other types among them |
| `relationship-tables.txt` | `SolutionAdminHostTwinTests.Relationship_tables_are_todays` (`tests/Xrmd.Integration.Tests/`) | `GitChangeSink.ParentTablesAsync` of an entity relationship for every row of `meta.relationship` of a newly seeded organization (by schema name), for an id with no row, and for rows written in a transaction rolled back: a stored one-to-many and many-to-many with each table name emptied, null or removed, with both names the same or in other cases, and definitions that are not a relationship |
| `sdk-assembly.txt` | `SolutionAdminHostTwinTests.Sdk_assembly_is_todays` (`tests/Xrmd.Integration.Tests/`) | `HealthReport.SdkAssembly`'s name, `HealthReport.SdkVersion`, whether the assembly is under `AppContext.BaseDirectory` and is `typeof(Microsoft.Xrm.Sdk.Entity).Assembly`; then `sdkMode` and `sdkVersion` of `GET /admin/health` and the doctor report's `sdk` check in mode `standard` (the fixture's host) and in mode `none` (a host of its own) |

Every value is printed with its kind (the CLR type name of a value, the JSON kind of a health value, the response's type) and its
invariant text; an exception as its type, error code, HTTP status and text.

## How each test reaches the code

- The three tests that write rows run on an organization on a database of its own (`XrmdFixture.WithOwnDatabase`), so every row is a
  seeded one or one the test writes (prefix `sy`, the publisher `sypublisher`).
- Every member is reached through its public entry point (the host's routes through the test client, `OrganizationService`,
  `HealthReport`, `DoctorReport`) or, for `GitChangeSink.ParentTablesAsync`, through the `InternalsVisibleTo` the integration tests
  already have, with signatures this plan does not change, so the tests compile and read the same before and after the ports.

## Normalisation

An id in a text body is written `{id}`, a `traceId` `{trace}`; a GUID result of a solution request is `{the given import job id}` or
`{id}`. An exported file is written as its entry names with their uncompressed lengths (the compressed length depends on the runtime's
deflate). The SDK's file version, package id and package version are written as the names of their `SdkPackage` constants, the SDK
folder as `{folder}`. In an exception text of the relationship reader, the name of the type a definition is read as is written
`{the relationship type}`. The users are named by their user names. Every list is ordered by an ordinal key in C#, and the two web
resources whose names differ in case only have ids that differ in the last byte, so the same files pass on SQL Server and on PostgreSQL.

`relationship-tables.txt` lists every relationship the seed stores: a change of the seed changes it, and that change is made by hand in
a commit of its own that says why.

## Facts found while pinning

- The store takes two web resource names that differ in case only; any case of the name answers the one written first on both engines.
- Every export option of a type the SDK mirror converts to a model value (`EntityCollection`, `Entity`, `EntityReference`,
  `OptionSetValue`, `Money`, `AttributeAuditDetail`) is refused with a text naming the SDK type. Read through the mirror, the same
  request names the model type (`RecordCollection`, `AttributeAuditEntry` and the others) instead. The import parameters of the pin keep
  their outcome through the mirror: `byte[]`, `bool`, `Guid`, `string`, `SolutionParameters`, `LayerDesiredOrder` and
  `ExportComponentsParams` pass through as the same instance, and an `EntityCollection` becomes a `RecordCollection` that the model
  reader refuses or accepts as the SDK reader does.
- The asynchronous import forms write no `importjob` row until their job runs; a synchronous import or upgrade of a file that is not a
  solution writes one failed `importjob` row, under another id than the given one.
- A relationship read with empty, null or missing table names lists the other table only; one with the same name on both sides lists it
  once; names in other cases are kept apart. The reader's exceptions are those of `System.Text.Json` for the type it reads.
- In the tests, `typeof(Microsoft.Xrm.Sdk.Entity).Assembly` and
  `AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("Microsoft.Xrm.Sdk"))` give the same assembly, from the application
  folder.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).
